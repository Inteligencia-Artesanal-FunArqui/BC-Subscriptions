namespace OsitoPolar.Subscriptions.Service.Infrastructure.External.Stripe;

/// <summary>Minimal view of a Stripe Checkout session (keeps controllers/services testable).</summary>
public record CheckoutSessionInfo(
    string Id,
    string PaymentStatus,
    string Status,
    string? PaymentIntentId,
    string? CustomerEmail,
    string? Url,
    IDictionary<string, string> Metadata);

/// <summary>What we ask Stripe to create. Amount is in major units (USD).</summary>
public record CheckoutSessionSpec(
    string ProductName,
    string Description,
    decimal Amount,
    string SuccessUrl,
    string CancelUrl,
    IDictionary<string, string> Metadata);

public interface IStripeCheckoutGateway
{
    Task<CheckoutSessionInfo?> GetSessionAsync(string sessionId);
    Task<CheckoutSessionInfo> CreateSessionAsync(CheckoutSessionSpec spec, string idempotencyKey);
}
