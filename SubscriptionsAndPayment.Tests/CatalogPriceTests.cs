using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OsitoPolar.Subscriptions.Service.Application.Internal.QueryServices;
using OsitoPolar.Subscriptions.Service.Domain.Model.Aggregates;
using OsitoPolar.Subscriptions.Service.Domain.Model.Queries;
using OsitoPolar.Subscriptions.Service.Domain.Model.ValueObjects;
using OsitoPolar.Subscriptions.Service.Domain.Services;
using OsitoPolar.Subscriptions.Service.Infrastructure.Persistence.EFC.Configuration;
using OsitoPolar.Subscriptions.Service.Infrastructure.Persistence.EFC.Repositories;
using OsitoPolar.Subscriptions.Service.Interfaces.REST;
using OsitoPolar.Subscriptions.Service.Interfaces.REST.Resources;
using OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Persistence.EFC.Configuration;
using Xunit;

namespace SubscriptionsAndPayment.Tests;

public class CatalogPriceTests
{
    [Fact]
    public void Tb2_Formula_PricesOwnerPlansFromBasePlusExtraUnits()
    {
        Assert.Equal(176.00m, CatalogPrice.ForEquipment(6));
        Assert.Equal(350.00m, CatalogPrice.ForEquipment(12));
        Assert.Equal(698.00m, CatalogPrice.ForEquipment(24));
        Assert.Equal(89.00m, CatalogPrice.ForEquipment(3));
    }

    [Fact]
    public void ProviderLadder_IsOneTwoFourFromBaseTariff()
    {
        Assert.Equal(89.00m, CatalogPrice.SmallCompany);
        Assert.Equal(178.00m, CatalogPrice.MediumCompany);
        Assert.Equal(356.00m, CatalogPrice.EnterprisePremium);
    }

    [Fact]
    public void CatalogIds_MatchSeededOwnerAndProviderPlans()
    {
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, CatalogPrice.ByPlanId.Keys.OrderBy(k => k));
        Assert.Equal(176.00m, CatalogPrice.ByPlanId[1]);
        Assert.Equal(350.00m, CatalogPrice.ByPlanId[2]);
        Assert.Equal(698.00m, CatalogPrice.ByPlanId[3]);
        Assert.Equal(89.00m, CatalogPrice.ByPlanId[4]);
        Assert.Equal(178.00m, CatalogPrice.ByPlanId[5]);
        Assert.Equal(356.00m, CatalogPrice.ByPlanId[6]);
    }

    [Fact]
    public void UpdatePrice_ChangesAmountOnly_KeepsLimitsAndFeatures()
    {
        var features = new List<string> { "Up to 10 clients", "Email support" };
        var plan = new Subscription(4, "Small Company", 40.51m, BillingCycle.Monthly, maxEquipment: null, maxClients: 10, featureNames: features);

        plan.UpdatePrice(CatalogPrice.SmallCompany);

        Assert.Equal(89.00m, plan.Price.Amount);
        Assert.Equal("Small Company", plan.PlanName);
        Assert.Null(plan.MaxEquipment);
        Assert.Equal(10, plan.MaxClients);
        Assert.Equal(features, plan.Features.Select(f => f.Name).ToList());
    }

    [Fact]
    public async Task GetPlans_ReturnsTb2Prices_SplitByUserType()
    {
        var plans = CatalogPlans();
        var query = new StubQueries(plans);
        var controller = new SubscriptionsController(new StubCommands(), query);

        var owners = Resources(await controller.GetAllSubscriptions("user"));
        var providers = Resources(await controller.GetAllSubscriptions("provider"));

        Assert.Equal(
            [(1, "Basic (Polar Bear)", 176.00m, 6, (int?)null), (2, "Standard (Snow Bear)", 350.00m, 12, null), (3, "Premium (Glacial Bear)", 698.00m, 24, null)],
            owners.Select(p => (p.Id, p.PlanName, p.Price, p.MaxEquipment, p.MaxClients)).ToList());
        Assert.Equal(
            [(4, "Small Company", 89.00m, (int?)null, 10), (5, "Medium Company", 178.00m, null, 30), (6, "Enterprise Premium", 356.00m, null, (int?)null)],
            providers.Select(p => (p.Id, p.PlanName, p.Price, p.MaxEquipment, p.MaxClients)).ToList());
        Assert.All(owners.Concat(providers), p => Assert.Equal("Monthly", p.BillingCycle));
    }

    [Fact]
    public async Task Seeder_InsertsThenAlignsPriceWithoutTouchingLimits()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<SubscriptionsDbContext>().UseSqlite(conn).Options;
        await using var db = new SubscriptionsDbContext(options);
        await db.Database.EnsureCreatedAsync();

        await DatabaseSeeder.SeedDatabase(db);
        var first = await db.Set<Subscription>().OrderBy(p => p.Id).ToListAsync();
        Assert.Equal(6, first.Count);
        Assert.Equal(CatalogPrice.ByPlanId.Values, first.Select(p => p.Price.Amount));
        Assert.Equal(new int?[] { 6, 12, 24, null, null, null }, first.Select(p => p.MaxEquipment).ToArray());
        Assert.Equal(new int?[] { null, null, null, 10, 30, null }, first.Select(p => p.MaxClients).ToArray());

        first[4].UpdatePrice(40.51m);
        await db.SaveChangesAsync();

        await DatabaseSeeder.SeedDatabase(db);
        var aligned = await db.Set<Subscription>().SingleAsync(p => p.Id == first[4].Id);
        Assert.Equal(CatalogPrice.MediumCompany, aligned.Price.Amount);
        Assert.Equal(30, aligned.MaxClients);
        Assert.Equal("Medium Company", aligned.PlanName);
    }

    [Fact]
    public async Task QueryService_AfterSeed_ServesCatalogThroughRepository()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<SubscriptionsDbContext>().UseSqlite(conn).Options;
        await using var db = new SubscriptionsDbContext(options);
        await db.Database.EnsureCreatedAsync();
        await DatabaseSeeder.SeedDatabase(db);

        var service = new SubscriptionQueryService(new SubscriptionRepository(db));
        var providers = (await service.Handle(new GetPlansQuery("provider"))).OrderBy(p => p.Id).ToList();
        Assert.Equal(new[] { 89.00m, 178.00m, 356.00m }, providers.Select(p => p.Price.Amount));
        Assert.All(providers, p => Assert.Null(p.MaxEquipment));
    }

    [Fact]
    public void Catalog_IsPricedInSoles_EndToEnd()
    {
        Assert.Equal("PEN", CatalogPrice.Currency);
        var plan = new Subscription(1, "Basic (Polar Bear)", CatalogPrice.Basic, BillingCycle.Monthly, 6);
        Assert.Equal("PEN", plan.Price.Currency);
        plan.UpdatePrice(CatalogPrice.Standard);
        Assert.Equal("PEN", plan.Price.Currency);
        var payment = new Payment(1, 1, CatalogPrice.Basic, "cs_test_1");
        Assert.Equal("PEN", payment.Amount.Currency);
    }

    [Fact]
    public async Task Seeder_RoundTrip_KeepsPenCurrency()
    {
        await using var conn = new SqliteConnection("DataSource=:memory:");
        await conn.OpenAsync();
        var options = new DbContextOptionsBuilder<SubscriptionsDbContext>().UseSqlite(conn).Options;
        await using (var db = new SubscriptionsDbContext(options))
        {
            await db.Database.EnsureCreatedAsync();
            await DatabaseSeeder.SeedDatabase(db);
        }
        await using var fresh = new SubscriptionsDbContext(options);
        var plans = await fresh.Set<Subscription>().ToListAsync();
        Assert.All(plans, p => Assert.Equal("PEN", p.Price.Currency));
    }

    private static List<Subscription> CatalogPlans() =>
    [
        new(1, "Basic (Polar Bear)", CatalogPrice.Basic, BillingCycle.Monthly, 6, null, ["Up to 6 units"]),
        new(2, "Standard (Snow Bear)", CatalogPrice.Standard, BillingCycle.Monthly, 12, null, ["Up to 12 units"]),
        new(3, "Premium (Glacial Bear)", CatalogPrice.Premium, BillingCycle.Monthly, 24, null, ["Up to 24 units"]),
        new(4, "Small Company", CatalogPrice.SmallCompany, BillingCycle.Monthly, null, 10, ["Manage up to 10 clients"]),
        new(5, "Medium Company", CatalogPrice.MediumCompany, BillingCycle.Monthly, null, 30, ["Up to 30 clients"]),
        new(6, "Enterprise Premium", CatalogPrice.EnterprisePremium, BillingCycle.Monthly, null, null, ["Unlimited clients"])
    ];

    private static List<SubscriptionResource> Resources(IActionResult result) =>
        Assert.IsType<List<SubscriptionResource>>(Assert.IsType<OkObjectResult>(result).Value);

    private sealed class StubQueries(List<Subscription> items) : ISubscriptionQueryService
    {
        public Task<Subscription?> Handle(GetSubscriptionByIdQuery q) =>
            Task.FromResult(items.FirstOrDefault(x => x.Id == q.SubscriptionId));

        public Task<IEnumerable<Subscription>> Handle(GetPlansQuery q) =>
            Task.FromResult<IEnumerable<Subscription>>(
                q.UserType.ToLower() == "provider" ? items.Where(p => p.Id >= 4) : items.Where(p => p.Id <= 3));
    }

    private sealed class StubCommands : ISubscriptionCommandService
    {
        public Task<Subscription?> Handle(OsitoPolar.Subscriptions.Service.Domain.Model.Commands.UpgradePlanCommand command) =>
            Task.FromResult<Subscription?>(null);
    }
}
