using System.Reflection;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using OsitoPolar.Subscriptions.Service.Interfaces.REST;
using OsitoPolar.Subscriptions.Service.Shared.Domain.Model;
using OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Pipeline.Middleware;
using Xunit;

namespace SubscriptionsAndPayment.Tests;

public class IdentityTests
{
    private static T As<T>(T c, int id, string role) where T : ControllerBase
    {
        var http = new DefaultHttpContext();
        http.Items["User"] = new User(id, "", "") { Role = role };
        c.ControllerContext = new ControllerContext { HttpContext = http };
        return c;
    }

    private static int? Status(IActionResult r) => (r as ObjectResult)?.StatusCode;

    [Fact]
    public async Task OwnerPaymentHistory_ForOtherUser_Returns403()
    {
        var c = As(new PaymentHistoryController(null!, null!, null!, null!, null!,
            NullLogger<PaymentHistoryController>.Instance), 5, "owner");
        Assert.Equal(403, Status(await c.GetOwnerPaymentHistory(6)));
    }

    [Fact]
    public async Task ProviderPaymentHistory_ForOtherUser_Returns403()
    {
        var c = As(new PaymentHistoryController(null!, null!, null!, null!, null!,
            NullLogger<PaymentHistoryController>.Instance), 5, "provider");
        Assert.Equal(403, Status(await c.GetProviderPaymentHistory(6)));
    }

    [Fact]
    public async Task CreateCheckoutSession_ForOtherUser_Returns403()
    {
        var c = As(new PaymentsController(null!, null!,
            NullLogger<PaymentsController>.Instance), 5, "owner");
        Assert.Equal(403, Status(await c.CreateCheckoutSession(new CheckoutSessionRequest { UserId = 6, PlanId = 1 })));
    }

    [Fact]
    public async Task CreateServicePaymentCheckout_ForOtherUser_Returns403()
    {
        var c = As(new ServicePaymentsController(null!, null!,
            NullLogger<ServicePaymentsController>.Instance), 5, "owner");
        Assert.Equal(403, Status(await c.CreateServicePaymentCheckout(new CreateServicePaymentResource { UserId = 6 })));
    }

    [Fact]
    public void PlansListing_StaysAnonymous() =>
        Assert.NotEmpty(typeof(SubscriptionsController).GetMethod("GetAllSubscriptions")!
            .GetCustomAttributes<AllowAnonymousAttribute>());

    [Fact]
    public void StripeTestEndpoint_IsAdminOnly() =>
        Assert.NotEmpty(typeof(PaymentsController).GetMethod("TestStripePayment")!
            .GetCustomAttributes<RequireRolesAttribute>());

    [Fact]
    public async Task UpgradeSubscription_ForOtherUser_Returns403()
    {
        var c = As(new SubscriptionsController(null!, null!), 5, "owner");
        Assert.Equal(403, Status(await c.UpgradeSubscription(6, new UpgradeSubscriptionResource(6, 2))));
    }
}
