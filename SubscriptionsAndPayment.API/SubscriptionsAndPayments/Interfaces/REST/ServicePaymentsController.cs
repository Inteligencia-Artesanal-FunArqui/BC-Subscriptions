using OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Pipeline.Middleware;
using OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Tokens.JWT.Services;
using System.Net.Mime;
using Microsoft.AspNetCore.Mvc;
using Swashbuckle.AspNetCore.Annotations;
using OsitoPolar.Subscriptions.Service.Application.Internal.CommandServices;
using OsitoPolar.Subscriptions.Service.Domain.Repositories;
using OsitoPolar.Subscriptions.Service.Infrastructure.External.Http;
using OsitoPolar.Subscriptions.Service.Shared.Domain.Repositories;
using Stripe;
using Stripe.Checkout;
using MassTransit;
using OsitoPolar.Shared.Events.Events;

namespace OsitoPolar.Subscriptions.Service.Interfaces.REST;

/// <summary>
/// Controller for service payments (Owner pays Provider after service completion)
/// </summary>
[ApiController]
[Route("api/v1/service-payments")]
[Produces(MediaTypeNames.Application.Json)]
[SwaggerTag("Service Payments (Owner → Provider)")]
public class ServicePaymentsController : ControllerBase
{
    private readonly PaymentCompletionService _payments;
    private readonly IServicePaymentRepository _servicePaymentRepository;
    private readonly ILogger<ServicePaymentsController> _logger;

    public ServicePaymentsController(
        PaymentCompletionService payments,
        IServicePaymentRepository servicePaymentRepository,
        ILogger<ServicePaymentsController> logger)
    {
        _payments = payments;
        _servicePaymentRepository = servicePaymentRepository;
        _logger = logger;
    }

    /// <summary>
    /// Create payment intent for completed service (Owner pays)
    /// </summary>
    [HttpPost("create-checkout")]
    [SwaggerOperation(
        Summary = "Create Service Payment Checkout",
        Description = "Owner creates payment for completed service. Returns Stripe checkout URL.",
        OperationId = "CreateServicePaymentCheckout")]
    [SwaggerResponse(StatusCodes.Status200OK, "Checkout session created")]
    [SwaggerResponse(StatusCodes.Status400BadRequest, "Invalid request or work order not resolved")]
    [SwaggerResponse(StatusCodes.Status403Forbidden, "Only owners can pay for services")]
    [SwaggerResponse(StatusCodes.Status404NotFound, "Work order not found")]
    public async Task<IActionResult> CreateServicePaymentCheckout([FromBody] CreateServicePaymentResource resource)
    {
        var denied = HttpContext.EnsureSelfOrPrivileged(resource.UserId);
        if (denied != null) return denied;
        var caller = HttpContext.GetCaller()!;
        var userId = caller.IsPrivileged() && resource.UserId > 0 ? resource.UserId : caller.Id;

        try
        {
            var result = await _payments.CreateServiceCheckoutAsync(
                new ServiceCheckoutRequest(resource.WorkOrderId, resource.SuccessUrl, resource.CancelUrl),
                new CallerInfo(userId, caller.IsPrivileged()));
            return StatusCode(result.Status, result.Body);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error creating service payment checkout");
            return BadRequest(new { message = "Failed to create checkout" });
        }
    }

    /// <summary>
    /// Complete service payment after successful Stripe payment
    /// </summary>
    [HttpPost("complete")]
    [SwaggerOperation(
        Summary = "Complete Service Payment",
        Description = "Completes service payment after Stripe checkout success",
        OperationId = "CompleteServicePayment")]
    [SwaggerResponse(StatusCodes.Status200OK, "Payment completed")]
    [SwaggerResponse(StatusCodes.Status400BadRequest, "Payment completion failed")]
    public async Task<IActionResult> CompleteServicePayment([FromBody] CompleteServicePaymentRequest request)
    {
        try
        {
            var caller = HttpContext.GetCaller()!;
            var result = await _payments.CompleteServicePaymentAsync(request.SessionId, new CallerInfo(caller.Id, caller.IsPrivileged()));
            return StatusCode(result.Status, result.Body);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error completing service payment");
            return BadRequest(new { success = false, message = "Failed to complete service payment" });
        }
    }

    /// <summary>
    /// Get service payment by work order ID
    /// </summary>
    [HttpGet("by-work-order/{workOrderId:int}")]
    [SwaggerOperation(
        Summary = "Get Service Payment by Work Order",
        Description = "Returns the service payment for a specific work order",
        OperationId = "GetServicePaymentByWorkOrder")]
    [SwaggerResponse(StatusCodes.Status200OK, "Payment found")]
    [SwaggerResponse(StatusCodes.Status404NotFound, "Payment not found")]
    public async Task<IActionResult> GetServicePaymentByWorkOrder(int workOrderId)
    {
        try
        {
            var payment = await _servicePaymentRepository.FindByWorkOrderIdAsync(workOrderId);
            if (payment == null)
                return NotFound(new { message = "Payment not found for this work order" });

            return Ok(new
            {
                paymentId = payment.Id,
                workOrderId = payment.WorkOrderId,
                serviceRequestId = payment.ServiceRequestId,
                ownerId = payment.OwnerId,
                providerId = payment.ProviderId,
                totalAmount = payment.TotalAmount,
                platformFee = payment.PlatformFee,
                providerAmount = payment.ProviderAmount,
                status = payment.Status,
                description = payment.Description,
                createdAt = payment.CreatedAt,
                completedAt = payment.CompletedAt,
                stripePaymentIntentId = payment.StripePaymentIntentId
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error retrieving service payment");
            return BadRequest(new { message = "The request could not be completed." });
        }
    }
}

/// <summary>
/// Resource for creating service payment
/// </summary>
public record CreateServicePaymentResource
{
    public int UserId { get; init; }
    public int WorkOrderId { get; init; }
    public string? SuccessUrl { get; init; }
    public string? CancelUrl { get; init; }
}

/// <summary>
/// Request for completing service payment
/// </summary>
public record CompleteServicePaymentRequest
{
    public string SessionId { get; init; } = string.Empty;
}
