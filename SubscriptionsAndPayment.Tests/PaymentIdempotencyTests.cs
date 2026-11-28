using MassTransit;
using MassTransit.Testing;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OsitoPolar.Shared.Events.Events;
using OsitoPolar.Subscriptions.Service.Application.Internal.CommandServices;
using OsitoPolar.Subscriptions.Service.Domain.Model.Aggregates;
using OsitoPolar.Subscriptions.Service.Domain.Model.ValueObjects;
using OsitoPolar.Subscriptions.Service.Domain.Repositories;
using OsitoPolar.Subscriptions.Service.Infrastructure.External.Http;
using OsitoPolar.Subscriptions.Service.Infrastructure.External.Stripe;
using OsitoPolar.Subscriptions.Service.Infrastructure.Persistence.EFC.Configuration;
using OsitoPolar.Subscriptions.Service.Infrastructure.Persistence.EFC.Repositories;
using OsitoPolar.Subscriptions.Service.Shared.Domain.Repositories;
using OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Persistence.EFC.Repositories;
using Xunit;

namespace SubscriptionsAndPayment.Tests;

public class PaymentIdempotencyTests : IAsyncLifetime
{
    private readonly SqliteConnection _conn = new("DataSource=:memory:");
    private ServiceProvider _sp = null!;
    private ITestHarness _harness = null!;
    private readonly FakeStripe _stripe = new();
    private readonly FakeProfiles _profiles = new();

    public async Task InitializeAsync()
    {
        _conn.Open();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<SubscriptionsDbContext>(o => o.UseSqlite(_conn));
        services.AddScoped<DbContext>(sp => sp.GetRequiredService<SubscriptionsDbContext>());
        services.AddScoped<IPaymentRepository, PaymentRepository>();
        services.AddScoped<ISubscriptionRepository, SubscriptionRepository>();
        services.AddScoped<IServicePaymentRepository, ServicePaymentRepository>();
        services.AddScoped<IRentalPaymentRepository, RentalPaymentRepository>();
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddSingleton<IStripeCheckoutGateway>(_stripe);
        services.AddSingleton<IProfilesHttpFacade>(_profiles);
        services.AddSingleton<INotificationsHttpFacade>(new FakeNotifications());
        services.AddSingleton<IWorkOrdersHttpFacade>(new FakeWorkOrders());
        services.AddSingleton<IServiceRequestsHttpFacade>(new FakeServiceRequests());
        services.AddSingleton(new RedirectUrlPolicy(new[] { "https://app.example.com" }));
        services.AddScoped<PaymentCompletionService>();
        services.AddMassTransitTestHarness();
        _sp = services.BuildServiceProvider(true);
        _harness = _sp.GetRequiredService<ITestHarness>();
        await _harness.Start();

        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>();
        await db.Database.EnsureCreatedAsync();
        db.Set<Subscription>().Add(new Subscription(2, "Pro", 49.90m, BillingCycle.Monthly, maxEquipment: 20));
        await db.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _harness.Stop();
        await _sp.DisposeAsync();
        _conn.Dispose();
    }

    private async Task<List<IPublishedMessage<T>>> Collect<T>() where T : class
    {
        var list = new List<IPublishedMessage<T>>();
        await foreach (var m in _harness.Published.SelectAsync<T>()) list.Add(m);
        return list;
    }

    private static CallerInfo Owner(int id = 7) => new(id, false);

    private async Task<T> InScope<T>(Func<IServiceProvider, Task<T>> f)
    {
        using var scope = _sp.CreateScope();
        return await f(scope.ServiceProvider);
    }

    [Fact]
    public async Task CompleteUpgrade_CalledTwice_OneRowOneEvent()
    {
        _stripe.Sessions["cs_1"] = FakeStripe.Paid("cs_1", ("userId", "7"), ("planId", "2"));
        _profiles.OwnerId = 11;

        var r1 = await InScope(sp => sp.GetRequiredService<PaymentCompletionService>().CompleteUpgradeAsync("cs_1", Owner()));
        var r2 = await InScope(sp => sp.GetRequiredService<PaymentCompletionService>().CompleteUpgradeAsync("cs_1", Owner()));

        Assert.Equal(200, r1.Status);
        Assert.Equal(200, r2.Status);
        using var scope = _sp.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>().Set<Payment>().CountAsync());
        Assert.Equal(1, await _harness.Published.SelectAsync<PaymentProcessedEvent>().Count());
        Assert.Equal(1, _profiles.PlanUpdates);
    }

    [Fact]
    public async Task CompleteUpgrade_PaymentOfAnotherUser_Forbidden()
    {
        _stripe.Sessions["cs_2"] = FakeStripe.Paid("cs_2", ("userId", "7"), ("planId", "2"));
        var r = await InScope(sp => sp.GetRequiredService<PaymentCompletionService>().CompleteUpgradeAsync("cs_2", Owner(99)));
        Assert.Equal(403, r.Status);
    }

    [Fact]
    public async Task CompleteUpgrade_UnpaidSession_400AndNoRow()
    {
        _stripe.Sessions["cs_3"] = FakeStripe.Paid("cs_3", ("userId", "7"), ("planId", "2")) with { PaymentStatus = "unpaid" };
        var r = await InScope(sp => sp.GetRequiredService<PaymentCompletionService>().CompleteUpgradeAsync("cs_3", Owner()));
        Assert.Equal(400, r.Status);
        using var scope = _sp.CreateScope();
        Assert.Equal(0, await scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>().Set<Payment>().CountAsync());
    }

    [Fact]
    public async Task CompleteUpgrade_ProfileUpdateFailsThenRetry_PublishesOnce()
    {
        _stripe.Sessions["cs_4"] = FakeStripe.Paid("cs_4", ("userId", "7"), ("planId", "2"));
        _profiles.OwnerId = 11;
        _profiles.FailPlanUpdates = true;
        var r1 = await InScope(sp => sp.GetRequiredService<PaymentCompletionService>().CompleteUpgradeAsync("cs_4", Owner()));
        Assert.Equal(502, r1.Status);
        Assert.Equal(0, await _harness.Published.SelectAsync<PaymentProcessedEvent>().Count());

        _profiles.FailPlanUpdates = false;
        var r2 = await InScope(sp => sp.GetRequiredService<PaymentCompletionService>().CompleteUpgradeAsync("cs_4", Owner()));
        Assert.Equal(200, r2.Status);
        Assert.Equal(1, await _harness.Published.SelectAsync<PaymentProcessedEvent>().Count());
    }

    [Fact]
    public async Task PaymentStripeSessionId_IsUnique()
    {
        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>();
        db.Set<Payment>().Add(new Payment(7, 2, 49.9m, "cs_dup"));
        db.Set<Payment>().Add(new Payment(7, 2, 49.9m, "cs_dup"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    [Fact]
    public async Task CompleteRental_CalledTwice_OneRowOneEvent()
    {
        _stripe.Sessions["cs_r"] = FakeStripe.Paid("cs_r", ("equipmentId", "5"), ("ownerId", "11"),
            ("providerId", "3"), ("months", "2"), ("monthlyFee", "100"));
        await InScope(sp => sp.GetRequiredService<PaymentCompletionService>().CompleteRentalAsync("cs_r", new CallerInfo(1, true)));
        var r2 = await InScope(sp => sp.GetRequiredService<PaymentCompletionService>().CompleteRentalAsync("cs_r", new CallerInfo(1, true)));
        Assert.Equal(200, r2.Status);
        using var scope = _sp.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>().Set<RentalPayment>().CountAsync());
        var published = await Collect<EquipmentRentalCompletedEvent>();
        Assert.Single(published);
        Assert.Equal(170m, published[0].Context.Message.ProviderAmount);
    }

    [Fact]
    public async Task CompleteServicePayment_CalledTwice_OneEvent_NoHttpBalanceCall()
    {
        await SeedServicePayment(workOrderId: 40);
        _stripe.Sessions["cs_s"] = FakeStripe.Paid("cs_s", ("paymentType", "service"), ("servicePaymentId", "1"));

        var r1 = await InScope(sp => sp.GetRequiredService<PaymentCompletionService>().CompleteServicePaymentAsync("cs_s", new CallerInfo(1, true)));
        var r2 = await InScope(sp => sp.GetRequiredService<PaymentCompletionService>().CompleteServicePaymentAsync("cs_s", new CallerInfo(1, true)));

        Assert.Equal(200, r1.Status);
        Assert.Equal(200, r2.Status);
        var events = await Collect<ServicePaymentCompletedEvent>();
        Assert.Single(events);
        Assert.Equal(85m, events[0].Context.Message.ProviderAmount);
        Assert.Equal("cs_s", events[0].Context.Message.StripeSessionId);
    }

    [Fact]
    public async Task ServicePayment_OnePerWorkOrder_Unique()
    {
        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>();
        db.Set<ServicePayment>().Add(new ServicePayment(40, 1, 11, 3, 100m, 15m, "a"));
        db.Set<ServicePayment>().Add(new ServicePayment(40, 1, 11, 3, 100m, 15m, "b"));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }

    private async Task SeedServicePayment(int workOrderId)
    {
        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>();
        db.Set<ServicePayment>().Add(new ServicePayment(workOrderId, 1, 11, 3, 100m, 15m, "x"));
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task ServiceCheckout_ReusesPendingSession_AndDerivesAmountOnServer()
    {
        var req = new ServiceCheckoutRequest(40, "https://app.example.com/ok", "https://app.example.com/cancel");
        var svc = new Func<Task<CompletionResult>>(() => InScope(sp =>
            sp.GetRequiredService<PaymentCompletionService>().CreateServiceCheckoutAsync(req, Owner())));
        var r1 = await svc();
        var r2 = await svc();
        Assert.Equal(200, r1.Status);
        Assert.Equal(200, r2.Status);
        Assert.Equal(1, _stripe.CreateCalls);
        using var scope = _sp.CreateScope();
        Assert.Equal(1, await scope.ServiceProvider.GetRequiredService<SubscriptionsDbContext>().Set<ServicePayment>().CountAsync());
        Assert.Equal(150m, _stripe.LastAmount);   // work order cost, never client supplied
        Assert.StartsWith("svc-checkout:", _stripe.LastIdempotencyKey);
    }

    [Fact]
    public async Task PlanCheckout_IgnoresClientAmount_RejectsMismatch_AndBadRedirect()
    {
        var ok = await InScope(sp => sp.GetRequiredService<PaymentCompletionService>().CreatePlanCheckoutAsync(
            new PlanCheckoutRequest(2, 0m, "https://app.example.com/ok", "https://app.example.com/c"), Owner()));
        Assert.Equal(200, ok.Status);
        Assert.Equal(49.90m, _stripe.LastAmount);

        var mismatch = await InScope(sp => sp.GetRequiredService<PaymentCompletionService>().CreatePlanCheckoutAsync(
            new PlanCheckoutRequest(2, 1m, "https://app.example.com/ok", "https://app.example.com/c"), Owner()));
        Assert.Equal(400, mismatch.Status);

        var evil = await InScope(sp => sp.GetRequiredService<PaymentCompletionService>().CreatePlanCheckoutAsync(
            new PlanCheckoutRequest(2, 0m, "https://evil.example.net/ok", "https://app.example.com/c"), Owner()));
        Assert.Equal(400, evil.Status);
    }

    [Theory]
    [InlineData("https://app.example.com/path", true)]
    [InlineData("https://app.example.com.evil.io/x", false)]
    [InlineData("http://app.example.com/x", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("", false)]
    public void RedirectPolicy_AllowListOnly(string url, bool allowed)
        => Assert.Equal(allowed, new RedirectUrlPolicy(new[] { "https://app.example.com" }).IsAllowed(url));

    // ---------------- fakes ----------------
    private sealed class FakeStripe : IStripeCheckoutGateway
    {
        public Dictionary<string, CheckoutSessionInfo> Sessions = new();
        public int CreateCalls; public decimal LastAmount; public string? LastIdempotencyKey;
        public static CheckoutSessionInfo Paid(string id, params (string, string)[] meta) =>
            new(id, "paid", "open", "pi_" + id, "a@b.c", null, meta.ToDictionary(m => m.Item1, m => m.Item2));
        public Task<CheckoutSessionInfo?> GetSessionAsync(string sessionId)
            => Task.FromResult(Sessions.TryGetValue(sessionId, out var s) ? s : null);
        public Task<CheckoutSessionInfo> CreateSessionAsync(CheckoutSessionSpec spec, string idempotencyKey)
        {
            CreateCalls++; LastAmount = spec.Amount; LastIdempotencyKey = idempotencyKey;
            var info = new CheckoutSessionInfo("cs_new" + CreateCalls, "unpaid", "open", null, null, "https://stripe/x", spec.Metadata);
            Sessions[info.Id] = info;
            return Task.FromResult(info);
        }
    }

    private sealed class FakeProfiles : IProfilesHttpFacade
    {
        public int OwnerId = 11; public int PlanUpdates; public bool FailPlanUpdates;
        public Task<int> FetchOwnerIdByUserId(int userId) => Task.FromResult(OwnerId);
        public Task<int> FetchProviderIdByUserId(int userId) => Task.FromResult(0);
        public Task<bool> UpdateOwnerPlan(int ownerId, int newPlanId, int maxUnits)
        { if (FailPlanUpdates) return Task.FromResult(false); PlanUpdates++; return Task.FromResult(true); }
        public Task<bool> UpdateProviderPlan(int providerId, int newPlanId, int maxClients) => Task.FromResult(true);
        public Task<(string firstName, string lastName)?> GetOwnerNameByOwnerId(int ownerId) => Task.FromResult<(string, string)?>(null);
        public Task<(string companyName, decimal balance)?> GetProviderProfileForAuthByUserId(int userId) => Task.FromResult<(string, decimal)?>(null);
        public Task<string?> FetchProviderCompanyName(int providerId) => Task.FromResult<string?>("ACME Co");
        public Task<int> GetProviderUserIdByProviderId(int providerId) => Task.FromResult(55);
    }

    private sealed class FakeNotifications : INotificationsHttpFacade
    { public Task<bool> CreateInAppNotification(int userId, string title, string message) => Task.FromResult(true); }

    private sealed class FakeWorkOrders : IWorkOrdersHttpFacade
    {
        public Task<WorkOrderData?> GetWorkOrderData(int id) =>
            Task.FromResult<WorkOrderData?>(new WorkOrderData(id, "WO-1", "Fix", "Resolved", 9, 150m));
    }

    private sealed class FakeServiceRequests : IServiceRequestsHttpFacade
    {
        public Task<ServiceRequestData?> GetServiceRequestData(int id) =>
            Task.FromResult<ServiceRequestData?>(new ServiceRequestData(id, 11, 3, "Resolved"));
    }
}
