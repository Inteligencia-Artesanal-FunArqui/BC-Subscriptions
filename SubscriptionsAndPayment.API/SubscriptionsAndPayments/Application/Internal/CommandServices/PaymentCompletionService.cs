using Microsoft.EntityFrameworkCore;
using MassTransit;
using OsitoPolar.Shared.Events.Events;
using OsitoPolar.Subscriptions.Service.Domain.Model.Aggregates;
using OsitoPolar.Subscriptions.Service.Domain.Repositories;
using OsitoPolar.Subscriptions.Service.Infrastructure.External.Http;
using OsitoPolar.Subscriptions.Service.Infrastructure.External.Stripe;
using OsitoPolar.Subscriptions.Service.Shared.Domain.Repositories;

namespace OsitoPolar.Subscriptions.Service.Application.Internal.CommandServices;

public record CallerInfo(int UserId, bool Privileged);
public record CompletionResult(int Status, object Body);
public record PlanCheckoutRequest(int PlanId, decimal Amount, string? SuccessUrl, string? CancelUrl);
public record ServiceCheckoutRequest(int WorkOrderId, string? SuccessUrl, string? CancelUrl);

/// <summary>
/// Payment flows: checkout creation (server-side amounts, redirect allow-list, Stripe idempotency keys)
/// and completion that is idempotent per Stripe session (row + EventPublished guard, no double publish).
/// </summary>
public class PaymentCompletionService(
    IStripeCheckoutGateway stripe,
    IPaymentRepository payments,
    ISubscriptionRepository plans,
    IServicePaymentRepository servicePayments,
    IRentalPaymentRepository rentals,
    IProfilesHttpFacade profiles,
    INotificationsHttpFacade notifications,
    IWorkOrdersHttpFacade workOrders,
    IServiceRequestsHttpFacade serviceRequests,
    RedirectUrlPolicy redirects,
    IUnitOfWork uow,
    IPublishEndpoint bus,
    ILogger<PaymentCompletionService> logger)
{
    public const decimal PlatformFeePercentage = 15.0m;

    private static CompletionResult Fail(int status, string message) =>
        new(status, new { success = false, message });

    // ---------------- checkout creation ----------------

    public async Task<CompletionResult> CreatePlanCheckoutAsync(PlanCheckoutRequest req, CallerInfo caller)
    {
        var plan = await plans.FindByIdAsync(req.PlanId);
        if (plan == null) return Fail(404, $"Plan {req.PlanId} not found");

        // Price comes from the plan; a differing client amount is rejected.
        var amount = plan.Price.Amount;
        if (req.Amount > 0 && req.Amount != amount) return Fail(400, "Amount does not match the plan price");

        var urls = ResolveUrls(req.SuccessUrl, req.CancelUrl);
        if (urls == null) return Fail(400, "Redirect URL is not allowed");

        var session = await stripe.CreateSessionAsync(
            new CheckoutSessionSpec($"Subscription Plan #{plan.Id}", "Monthly subscription plan", amount,
                urls.Value.success, urls.Value.cancel,
                new Dictionary<string, string> { ["userId"] = caller.UserId.ToString(), ["planId"] = plan.Id.ToString() }),
            $"plan-checkout:{caller.UserId}:{plan.Id}");

        return new(200, new { sessionId = session.Id, checkoutUrl = session.Url, url = session.Url, paymentId = session.PaymentIntentId });
    }

    public async Task<CompletionResult> CreateServiceCheckoutAsync(ServiceCheckoutRequest req, CallerInfo caller)
    {
        var ownerId = await profiles.FetchOwnerIdByUserId(caller.UserId);
        if (ownerId == 0) return new(403, new { message = "Only owners can pay for services" });

        var urls = ResolveUrls(req.SuccessUrl, req.CancelUrl);
        if (urls == null) return new(400, new { message = "Redirect URL is not allowed" });

        var existing = await servicePayments.FindByWorkOrderIdAsync(req.WorkOrderId);
        if (existing != null && existing.Status == "Completed")
            return new(409, new { message = "This work order is already paid" });

        var workOrder = await workOrders.GetWorkOrderData(req.WorkOrderId);
        if (workOrder == null) return new(404, new { message = "Work order not found" });
        if (workOrder.Status != "Resolved") return new(400, new { message = "Work order must be resolved before payment" });
        if (!workOrder.Cost.HasValue || workOrder.Cost.Value <= 0) return new(400, new { message = "Work order must have a valid cost" });
        if (!workOrder.ServiceRequestId.HasValue) return new(404, new { message = "Service request not found for work order" });

        var request = await serviceRequests.GetServiceRequestData(workOrder.ServiceRequestId.Value);
        if (request == null) return new(404, new { message = "Service request not found" });
        if (request.ClientId != ownerId) return new(403, new { message = "You can only pay for your own service requests" });

        var providerName = await profiles.FetchProviderCompanyName(request.CompanyId);
        if (string.IsNullOrEmpty(providerName)) return new(404, new { message = "Provider not found" });

        var payment = existing;
        if (payment == null)
        {
            payment = new ServicePayment(workOrder.Id, request.Id, ownerId, request.CompanyId, workOrder.Cost.Value,
                PlatformFeePercentage, $"Service payment for Work Order #{workOrder.WorkOrderNumber}");
            await servicePayments.AddAsync(payment);
            try { await uow.CompleteAsync(); }
            catch (DbUpdateException)
            {
                // another click won the race: reuse its row
                payment = await servicePayments.FindByWorkOrderIdAsync(req.WorkOrderId)
                          ?? throw new InvalidOperationException("Service payment race could not be resolved");
            }
        }

        // reuse the still-open Stripe session instead of creating one per click
        CheckoutSessionInfo? session = null;
        if (!string.IsNullOrEmpty(payment.StripeSessionId))
        {
            var prev = await stripe.GetSessionAsync(payment.StripeSessionId);
            if (prev is { Status: "open" }) session = prev;
        }

        if (session == null)
        {
            session = await stripe.CreateSessionAsync(
                new CheckoutSessionSpec($"Service Payment: {workOrder.Title}",
                    $"Work Order #{workOrder.WorkOrderNumber} - {providerName}", payment.TotalAmount,
                    urls.Value.success, urls.Value.cancel,
                    new Dictionary<string, string>
                    {
                        ["paymentType"] = "service",
                        ["servicePaymentId"] = payment.Id.ToString(),
                        ["workOrderId"] = workOrder.Id.ToString(),
                        ["serviceRequestId"] = request.Id.ToString(),
                        ["ownerId"] = ownerId.ToString(),
                        ["providerId"] = request.CompanyId.ToString(),
                    }),
                $"svc-checkout:{payment.Id}:{caller.UserId}:{payment.StripeSessionId ?? "0"}");
            payment.AttachCheckoutSession(session.Id);
            servicePayments.Update(payment);
            await uow.CompleteAsync();
        }

        return new(200, new
        {
            checkoutUrl = session.Url,
            sessionId = session.Id,
            totalAmount = payment.TotalAmount,
            platformFee = payment.PlatformFee,
            providerAmount = payment.ProviderAmount,
            platformFeePercentage = PlatformFeePercentage,
            workOrder = new { id = workOrder.Id, workOrderNumber = workOrder.WorkOrderNumber, title = workOrder.Title, providerName }
        });
    }

    private (string success, string cancel)? ResolveUrls(string? success, string? cancel)
    {
        var fallback = redirects.DefaultOrigin;
        success = string.IsNullOrWhiteSpace(success) && fallback != null ? $"{fallback}/payments/success" : success;
        cancel = string.IsNullOrWhiteSpace(cancel) && fallback != null ? $"{fallback}/payments/cancel" : cancel;
        return redirects.IsAllowed(success) && redirects.IsAllowed(cancel) ? (success!, cancel!) : null;
    }

    // ---------------- completion (idempotent) ----------------

    public async Task<CompletionResult> CompleteUpgradeAsync(string sessionId, CallerInfo caller)
    {
        var (session, error) = await LoadPaidSession(sessionId);
        if (error != null) return error;

        if (!session!.Metadata.TryGetValue("userId", out var userIdStr) || !session.Metadata.TryGetValue("planId", out var planIdStr)
            || !int.TryParse(userIdStr, out var userId) || !int.TryParse(planIdStr, out var planId))
            return Fail(400, "Missing userId or planId in payment metadata");

        if (!caller.Privileged && caller.UserId != userId) return new(403, new { success = false, message = "Forbidden" });

        var plan = await plans.FindByIdAsync(planId);
        if (plan == null) return Fail(400, $"Plan {planId} not found");

        var payment = await payments.FindByStripeSessionIdAsync(session.Id);
        if (payment == null)
        {
            payment = new Payment(userId, planId, plan.Price.Amount, session.Id, session.CustomerEmail, $"Subscription to {plan.PlanName}");
            await payments.AddAsync(payment);
            try { await uow.CompleteAsync(); }
            catch (DbUpdateException)
            {
                // concurrent completion of the same session: the unique index kept a single row
                payment = await payments.FindByStripeSessionIdAsync(session.Id)
                          ?? throw new InvalidOperationException("Payment race could not be resolved");
            }
        }

        var ownerId = await profiles.FetchOwnerIdByUserId(userId);
        var providerId = ownerId > 0 ? 0 : await profiles.FetchProviderIdByUserId(userId);
        if (ownerId <= 0 && providerId <= 0) return Fail(400, $"No Owner or Provider profile found for user {userId}");

        if (!payment.EventPublished)
        {
            var ok = ownerId > 0
                ? await profiles.UpdateOwnerPlan(ownerId, planId, plan.MaxEquipment ?? 0)
                : await profiles.UpdateProviderPlan(providerId, planId, plan.MaxClients ?? 0);
            if (!ok) return Fail(502, "Could not update the profile plan, retry later");

            await bus.Publish(new PaymentProcessedEvent
            {
                PaymentId = payment.Id, UserId = userId, Amount = plan.Price.Amount, SubscriptionId = planId,
                PaymentMethod = "Card", Status = "Succeeded"
            });
            payment.MarkEventPublished();
            await uow.CompleteAsync();
        }

        return new(200, ownerId > 0
            ? new { success = true, message = "Plan upgraded successfully", userType = "Owner", planId, planName = plan.PlanName, maxUnits = plan.MaxEquipment, maxClients = (int?)null, transactionId = session.PaymentIntentId }
            : new { success = true, message = "Plan upgraded successfully", userType = "Provider", planId, planName = plan.PlanName, maxUnits = (int?)null, maxClients = plan.MaxClients, transactionId = session.PaymentIntentId });
    }

    public async Task<CompletionResult> CompleteRentalAsync(string sessionId, CallerInfo caller)
    {
        var (session, error) = await LoadPaidSession(sessionId);
        if (error != null) return error;

        var m = session!.Metadata;
        if (!TryInt(m, "equipmentId", out var equipmentId) || !TryInt(m, "ownerId", out var ownerId)
            || !TryInt(m, "providerId", out var providerId) || !TryInt(m, "months", out var months)
            || !m.TryGetValue("monthlyFee", out var feeStr)
            || !decimal.TryParse(feeStr, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var monthlyFee))
            return Fail(400, "Missing required metadata in payment session");

        if (!caller.Privileged)
        {
            var callerOwner = await profiles.FetchOwnerIdByUserId(caller.UserId);
            if (callerOwner != ownerId) return new(403, new { success = false, message = "Forbidden" });
        }

        var rental = await rentals.FindByStripeSessionIdAsync(session.Id);
        if (rental == null)
        {
            rental = new RentalPayment(session.Id, equipmentId, ownerId, providerId, months, monthlyFee, PlatformFeePercentage, DateTimeOffset.UtcNow);
            await rentals.AddAsync(rental);
            try { await uow.CompleteAsync(); }
            catch (DbUpdateException)
            {
                rental = await rentals.FindByStripeSessionIdAsync(session.Id)
                         ?? throw new InvalidOperationException("Rental race could not be resolved");
            }
        }

        if (!rental.EventPublished)
        {
            // Provider credit happens only through this event (consumer is deduped by StripeSessionId).
            await bus.Publish(new EquipmentRentalCompletedEvent
            {
                EquipmentId = rental.EquipmentId, EquipmentName = $"Equipment #{rental.EquipmentId}", EquipmentType = "Unknown",
                OwnerId = rental.OwnerId, ProviderId = rental.ProviderId, RentalDurationMonths = rental.Months,
                MonthlyFee = rental.MonthlyFee, TotalAmount = rental.TotalAmount, PlatformFee = rental.PlatformFee,
                ProviderAmount = rental.ProviderAmount, RentalStartDate = rental.StartDate, RentalEndDate = rental.EndDate,
                StripeSessionId = rental.StripeSessionId
            });
            rental.MarkEventPublished();
            await uow.CompleteAsync();
        }

        return new(200, new
        {
            success = true,
            message = $"Equipment rented successfully for {rental.Months} month(s)",
            rental = new
            {
                equipmentId = rental.EquipmentId, renterId = rental.OwnerId, providerId = rental.ProviderId,
                rentalStartDate = rental.StartDate, rentalEndDate = rental.EndDate, durationMonths = rental.Months,
                monthlyFee = rental.MonthlyFee, totalAmount = rental.TotalAmount, platformFee = rental.PlatformFee,
                providerReceived = rental.ProviderAmount, platformFeePercentage = PlatformFeePercentage,
                transactionId = session.PaymentIntentId, completedAt = DateTime.UtcNow
            }
        });
    }

    public async Task<CompletionResult> CompleteServicePaymentAsync(string sessionId, CallerInfo caller)
    {
        var (session, error) = await LoadPaidSession(sessionId);
        if (error != null) return error;

        if (!session!.Metadata.TryGetValue("paymentType", out var type) || type != "service")
            return Fail(400, "Invalid payment type");
        if (!TryInt(session.Metadata, "servicePaymentId", out var servicePaymentId))
            return Fail(400, "Missing servicePaymentId in payment metadata");

        var payment = await servicePayments.FindByIdAsync(servicePaymentId);
        if (payment == null) return Fail(404, "Service payment not found");

        if (!caller.Privileged)
        {
            var callerOwner = await profiles.FetchOwnerIdByUserId(caller.UserId);
            if (callerOwner != payment.OwnerId) return new(403, new { success = false, message = "Forbidden" });
        }

        var firstCompletion = payment.Status != "Completed";
        if (firstCompletion)
        {
            payment.MarkAsCompleted(session.PaymentIntentId ?? session.Id, session.Id);
            payment.AttachCheckoutSession(session.Id);
            servicePayments.Update(payment);
            await uow.CompleteAsync();
        }

        if (!payment.EventPublished)
        {
            // Amounts come from our row, never from metadata. Balance credit is event-driven only.
            await bus.Publish(new ServicePaymentCompletedEvent
            {
                ServicePaymentId = payment.Id, WorkOrderId = payment.WorkOrderId, OwnerId = payment.OwnerId,
                ProviderId = payment.ProviderId, TotalAmount = payment.TotalAmount, PlatformFee = payment.PlatformFee,
                ProviderAmount = payment.ProviderAmount, StripeSessionId = session.Id
            });
            payment.MarkEventPublished();
            servicePayments.Update(payment);
            await uow.CompleteAsync();

            await NotifyProviderAsync(payment);
        }

        return new(200, new
        {
            success = true, message = "Payment completed successfully", servicePaymentId = payment.Id,
            workOrderId = payment.WorkOrderId, providerId = payment.ProviderId, providerAmount = payment.ProviderAmount,
            transactionId = session.PaymentIntentId
        });
    }

    private async Task NotifyProviderAsync(ServicePayment payment)
    {
        try
        {
            var wo = await workOrders.GetWorkOrderData(payment.WorkOrderId);
            var providerUserId = await profiles.GetProviderUserIdByProviderId(payment.ProviderId);
            if (wo != null && providerUserId > 0)
                await notifications.CreateInAppNotification(providerUserId, "Payment Received",
                    $"Payment of ${payment.ProviderAmount:F2} received for service: {wo.Title}");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Provider notification failed for service payment {Id}", payment.Id);
        }
    }

    private async Task<(CheckoutSessionInfo? session, CompletionResult? error)> LoadPaidSession(string sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId)) return (null, Fail(400, "sessionId is required"));
        var session = await stripe.GetSessionAsync(sessionId);
        if (session == null) return (null, Fail(404, "Checkout session not found"));
        if (session.PaymentStatus != "paid") return (null, Fail(400, $"Payment not completed. Status: {session.PaymentStatus}"));
        return (session, null);
    }

    private static bool TryInt(IDictionary<string, string> m, string key, out int value)
    {
        value = 0;
        return m.TryGetValue(key, out var s) && int.TryParse(s, out value);
    }
}
