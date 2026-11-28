using System.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using OsitoPolar.Subscriptions.Service.Domain.Model.Aggregates;
using OsitoPolar.Subscriptions.Service.Domain.Model.Commands;
using OsitoPolar.Subscriptions.Service.Domain.Model.Queries;
using OsitoPolar.Subscriptions.Service.Domain.Model.ValueObjects;
using OsitoPolar.Subscriptions.Service.Domain.Services;
using OsitoPolar.Subscriptions.Service.Interfaces.REST;
using OsitoPolar.Subscriptions.Service.Interfaces.REST.Resources;
using OsitoPolar.Subscriptions.Service.Shared.Domain.Model;
using Xunit;

namespace SubscriptionsAndPayment.Tests;

public class UpgradeContractTests
{
    private class Plans : ISubscriptionCommandService, ISubscriptionQueryService
    {
        public List<Subscription> Items = new()
        {
            new Subscription(1, "Free", 0m, BillingCycle.Monthly, 3),
            new Subscription(2, "Pro", 29m, BillingCycle.Monthly, 20),
        };
        public List<UpgradePlanCommand> Upgrades = new();
        public Task<Subscription?> Handle(UpgradePlanCommand c) { Upgrades.Add(c); return Task.FromResult(Items.FirstOrDefault(x => x.Id == c.PlanId)); }
        public Task<Subscription?> Handle(GetSubscriptionByIdQuery q) => Task.FromResult(Items.FirstOrDefault(x => x.Id == q.SubscriptionId));
        public Task<IEnumerable<Subscription>> Handle(GetPlansQuery q) => Task.FromResult<IEnumerable<Subscription>>(Items);
    }

    private static SubscriptionsController As(Plans p, int id, string role)
    {
        var c = new SubscriptionsController(p, p);
        var http = new DefaultHttpContext();
        http.Items["User"] = new User(id, "", "") { Role = role };
        c.ControllerContext = new ControllerContext { HttpContext = http };
        return c;
    }

    private static int? Status(IActionResult r) => (r as ObjectResult)?.StatusCode;

    [Fact]
    public async Task Upgrade_UsesTokenIdentity_AndIgnoresBodyUserId_ForFreePlan()
    {
        var p = new Plans();
        var r = await As(p, 5, "owner").UpgradePlan(new UpgradeSubscriptionResource(999, 1));
        var res = Assert.IsType<SubscriptionResource>(Assert.IsType<OkObjectResult>(r).Value);
        Assert.Equal("Free", res.PlanName);
        Assert.Equal(5, p.Upgrades.Single().UserId);
    }

    [Fact]
    public async Task Upgrade_PaidPlan_RequiresCheckout_402()
    {
        var p = new Plans();
        var r = await As(p, 5, "owner").UpgradePlan(new UpgradeSubscriptionResource(5, 2));
        Assert.Equal(402, Status(r));
        Assert.Empty(p.Upgrades);
    }

    [Fact]
    public async Task Upgrade_UnknownPlan_404()
    {
        Assert.Equal(404, Status(await As(new Plans(), 5, "owner").UpgradePlan(new UpgradeSubscriptionResource(5, 77))));
    }

    [Fact]
    public async Task Upgrade_AdminMayUpgradeOtherUser_ToPaidPlan()
    {
        var p = new Plans();
        Assert.IsType<OkObjectResult>(await As(p, 1, "admin").UpgradePlan(new UpgradeSubscriptionResource(8, 2)));
        Assert.Equal(8, p.Upgrades.Single().UserId);
    }

    [Fact]
    public async Task LegacyPatch_PaidPlan_AlsoRequiresCheckout()
    {
        var p = new Plans();
        Assert.Equal(402, Status(await As(p, 5, "owner").UpgradeSubscription(5, new UpgradeSubscriptionResource(5, 2))));
    }

    [Fact]
    public void Upgrade_Route_IsPostUpgrade() =>
        Assert.Contains("upgrade", typeof(SubscriptionsController).GetMethod("UpgradePlan")!.GetCustomAttributes<HttpPostAttribute>().Select(a => a.Template));
}
