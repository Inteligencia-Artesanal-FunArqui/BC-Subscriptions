using OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Pipeline.Middleware;
using OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Tokens.JWT.Services;
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using OsitoPolar.Subscriptions.Service.Application.Internal.CommandServices;
using OsitoPolar.Subscriptions.Service.Domain.Model.ValueObjects;
using OsitoPolar.Subscriptions.Service.Domain.Repositories;
using OsitoPolar.Subscriptions.Service.Domain.Services;
using OsitoPolar.Subscriptions.Service.Infrastructure.External.Http;
using OsitoPolar.Subscriptions.Service.Interfaces.ACL;
using OsitoPolar.Subscriptions.Service.Shared.Domain.Repositories;
using Swashbuckle.AspNetCore.Annotations;
using Stripe.Checkout;
using MassTransit;
using OsitoPolar.Shared.Events.Events;

namespace OsitoPolar.Subscriptions.Service.Interfaces.REST;

/// <summary>
/// Payment processing endpoints using Stripe.
/// Handles checkout sessions, payment verification, and plan upgrades.
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Produces(MediaTypeNames.Application.Json)]
[SwaggerTag("Payment Processing Endpoints")]
public class PaymentsController : ControllerBase
{
    private readonly IPaymentProvider _paymentProvider;
    private readonly PaymentCompletionService _payments;
    private readonly ILogger<PaymentsController> _logger;

    public PaymentsController(
        IPaymentProvider paymentProvider,
        PaymentCompletionService payments,
        ILogger<PaymentsController> logger)
    {
        _paymentProvider = paymentProvider;
        _payments = payments;
        _logger = logger;
    }

    /// <summary>
    /// Create Stripe Checkout Session for subscription payment
    /// </summary>
    [HttpPost("create-checkout-session")]
    [SwaggerOperation(
        Summary = "Create Stripe Checkout Session",
        Description = "Creates a Stripe Checkout Session for plan subscription",
        OperationId = "CreateCheckoutSession")]
    [SwaggerResponse(StatusCodes.Status200OK, "Checkout session created")]
    [SwaggerResponse(StatusCodes.Status400BadRequest, "Invalid request")]
    public async Task<IActionResult> CreateCheckoutSession([FromBody] CheckoutSessionRequest request)
    {
        var denied = HttpContext.EnsureSelfOrPrivileged(request.UserId);
        if (denied != null) return denied;
        var userId = HttpContext.GetCaller()!.IsPrivileged() && request.UserId > 0 ? request.UserId : HttpContext.GetCaller()!.Id;

        try
        {
            var result = await _payments.CreatePlanCheckoutAsync(
                new PlanCheckoutRequest(request.PlanId, request.Amount, request.SuccessUrl, request.CancelUrl),
                new CallerInfo(userId, HttpContext.GetCaller()!.IsPrivileged()));
            return StatusCode(result.Status, result.Body);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Payments] Error creating checkout session");
            return BadRequest(new { message = "Failed to create checkout session" });
        }
    }

    /// <summary>
    /// Verify Stripe Checkout Session status
    /// </summary>
    [HttpGet("verify/{sessionId}")]
    [SwaggerOperation(
        Summary = "Verify Checkout Session",
        Description = "Verifies the status of a Stripe Checkout Session after payment",
        OperationId = "VerifyCheckoutSession")]
    [SwaggerResponse(StatusCodes.Status200OK, "Session verified")]
    [SwaggerResponse(StatusCodes.Status404NotFound, "Session not found")]
    public async Task<IActionResult> VerifyCheckoutSession(string sessionId)
    {
        try
        {
            var service = new SessionService();
            var session = await service.GetAsync(sessionId);

            return Ok(new
            {
                success = true,
                paymentStatus = session.PaymentStatus,
                customerEmail = session.CustomerEmail ?? session.CustomerDetails?.Email,
                amountTotal = session.AmountTotal / 100m,
                currency = session.Currency?.ToUpper(),
                metadata = session.Metadata
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Payments] Error verifying session {SessionId}", sessionId);
            return NotFound(new { success = false, message = "The request could not be completed." });
        }
    }

    /// <summary>
    /// Complete plan upgrade after successful Stripe payment
    /// </summary>
    [HttpPost("complete-upgrade")]
    [SwaggerOperation(
        Summary = "Complete Plan Upgrade",
        Description = "Verifies Stripe payment and updates user's subscription plan",
        OperationId = "CompletePlanUpgrade")]
    [SwaggerResponse(StatusCodes.Status200OK, "Plan upgraded successfully")]
    [SwaggerResponse(StatusCodes.Status400BadRequest, "Upgrade failed")]
    public async Task<IActionResult> CompletePlanUpgrade([FromBody] CompleteUpgradeRequest request)
    {
        try
        {
            var result = await _payments.CompleteUpgradeAsync(request.SessionId, Caller());
            return StatusCode(result.Status, result.Body);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Payments] Error completing upgrade");
            return BadRequest(new { success = false, message = "Failed to complete upgrade" });
        }
    }

    /// <summary>
    /// Complete equipment rental after successful Stripe payment
    /// </summary>
    [HttpPost("complete-rental")]
    [SwaggerOperation(
        Summary = "Complete Equipment Rental",
        Description = "Verifies Stripe payment and assigns equipment to owner",
        OperationId = "CompleteEquipmentRental")]
    [SwaggerResponse(StatusCodes.Status200OK, "Rental completed successfully")]
    [SwaggerResponse(StatusCodes.Status400BadRequest, "Rental completion failed")]
    public async Task<IActionResult> CompleteEquipmentRental([FromBody] CompleteRentalRequest request)
    {
        try
        {
            var result = await _payments.CompleteRentalAsync(request.SessionId, Caller());
            return StatusCode(result.Status, result.Body);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Payments] Error completing rental");
            return BadRequest(new { success = false, message = "Failed to complete rental" });
        }
    }

    private CallerInfo Caller()
    {
        var caller = HttpContext.GetCaller()!;
        return new CallerInfo(caller.Id, caller.IsPrivileged());
    }

    /// <summary>
    /// Get payment status from Stripe
    /// </summary>
    [HttpGet("{provider}/{transactionId}")]
    [SwaggerOperation(
        Summary = "Get Payment Status",
        Description = "Check the status of a payment by provider and transaction ID",
        OperationId = "GetPaymentStatus")]
    [SwaggerResponse(StatusCodes.Status200OK, "Payment status retrieved")]
    [SwaggerResponse(StatusCodes.Status404NotFound, "Payment not found")]
    public async Task<IActionResult> GetPaymentStatus(string provider, string transactionId)
    {
        if (!provider.Equals("stripe", StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new { message = "Only Stripe provider is currently supported" });
        }

        var status = await _paymentProvider.GetPaymentStatusAsync(transactionId);

        return Ok(new
        {
            transactionId,
            provider,
            status = status.ToString()
        });
    }

    /// <summary>
    /// Test Stripe payment processing
    /// </summary>
    [RequireRoles(Roles.Admin)]
    [HttpPost("stripe/test")]
    [SwaggerOperation(
        Summary = "Test Stripe Payment",
        Description = "Create a test payment using Stripe provider",
        OperationId = "TestStripePayment")]
    [SwaggerResponse(StatusCodes.Status200OK, "Payment processed")]
    [SwaggerResponse(StatusCodes.Status400BadRequest, "Payment failed")]
    public async Task<IActionResult> TestStripePayment([FromBody] TestPaymentRequest request)
    {
        var paymentRequest = new PaymentRequest
        {
            Amount = request.Amount,
            Currency = request.Currency,
            Description = request.Description,
            CustomerEmail = request.CustomerEmail,
            CustomerName = request.CustomerName,
            PaymentToken = request.PaymentToken,
            Metadata = new Dictionary<string, string>
            {
                { "test", "true" },
                { "orderId", Guid.NewGuid().ToString() }
            }
        };

        var result = await _paymentProvider.CreatePaymentAsync(paymentRequest);

        if (result.Success)
        {
            return Ok(new
            {
                success = true,
                message = "Payment successful!",
                transactionId = result.TransactionId,
                amount = result.Amount,
                currency = result.Currency,
                status = result.Status.ToString(),
                provider = "Stripe"
            });
        }

        return BadRequest(new
        {
            success = false,
            message = result.ErrorMessage,
            status = result.Status.ToString(),
            provider = "Stripe"
        });
    }
}

// Request DTOs
public record CheckoutSessionRequest
{
    public int UserId { get; init; }
    public int PlanId { get; init; }
    public decimal Amount { get; init; } = 0;
    public string SuccessUrl { get; init; } = string.Empty;
    public string CancelUrl { get; init; } = string.Empty;
}

public record CompleteUpgradeRequest
{
    public string SessionId { get; init; } = string.Empty;
}

public record CompleteRentalRequest
{
    public string SessionId { get; init; } = string.Empty;
}

public record TestPaymentRequest
{
    public decimal Amount { get; init; } = 50.00m;
    public string Currency { get; init; } = "USD";
    public string Description { get; init; } = "Test payment";
    public string CustomerEmail { get; init; } = "test@example.com";
    public string CustomerName { get; init; } = "Test Customer";
    public string PaymentToken { get; init; } = "pm_card_visa";
}
