using Stripe;
using Stripe.Checkout;

namespace OsitoPolar.Subscriptions.Service.Infrastructure.External.Stripe;

public class StripeCheckoutGateway : IStripeCheckoutGateway
{
    public async Task<CheckoutSessionInfo?> GetSessionAsync(string sessionId)
    {
        try
        {
            return Map(await new SessionService().GetAsync(sessionId));
        }
        catch (StripeException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<CheckoutSessionInfo> CreateSessionAsync(CheckoutSessionSpec spec, string idempotencyKey)
    {
        var options = new SessionCreateOptions
        {
            PaymentMethodTypes = new List<string> { "card" },
            LineItems = new List<SessionLineItemOptions>
            {
                new()
                {
                    PriceData = new SessionLineItemPriceDataOptions
                    {
                        Currency = OsitoPolar.Subscriptions.Service.Domain.Model.ValueObjects.CatalogPrice.Currency.ToLowerInvariant(),
                        ProductData = new SessionLineItemPriceDataProductDataOptions
                        {
                            Name = spec.ProductName,
                            Description = spec.Description
                        },
                        UnitAmount = (long)Math.Round(spec.Amount * 100m),
                    },
                    Quantity = 1,
                },
            },
            Mode = "payment",
            SuccessUrl = $"{spec.SuccessUrl}{(spec.SuccessUrl.Contains('?') ? "&" : "?")}session_id={{CHECKOUT_SESSION_ID}}",
            CancelUrl = spec.CancelUrl,
            Metadata = new Dictionary<string, string>(spec.Metadata)
        };
        var session = await new SessionService().CreateAsync(options, new RequestOptions { IdempotencyKey = idempotencyKey });
        return Map(session);
    }

    private static CheckoutSessionInfo Map(Session s) => new(
        s.Id, s.PaymentStatus ?? "", s.Status ?? "", s.PaymentIntentId,
        s.CustomerEmail ?? s.CustomerDetails?.Email, s.Url,
        s.Metadata ?? new Dictionary<string, string>());
}
