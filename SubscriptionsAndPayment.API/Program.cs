using OsitoPolar.Shared.Caching;
using OsitoPolar.Shared.Resilience;
using OsitoPolar.Shared.Health;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi.Models;
using MySql.EntityFrameworkCore.Extensions;
using OsitoPolar.Subscriptions.Service.Domain.Repositories;
using OsitoPolar.Subscriptions.Service.Domain.Services;
using OsitoPolar.Subscriptions.Service.Application.Internal.CommandServices;
using OsitoPolar.Subscriptions.Service.Application.Internal.QueryServices;
using OsitoPolar.Subscriptions.Service.Infrastructure.Persistence.EFC.Configuration;
using OsitoPolar.Subscriptions.Service.Infrastructure.Persistence.EFC.Repositories;
using OsitoPolar.Subscriptions.Service.Infrastructure.External.Stripe;
using OsitoPolar.Subscriptions.Service.Infrastructure.External.Http;
using OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Persistence.EFC.Configuration.Extensions;
using OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Interfaces.ASP.Configuration;
using OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Tokens.JWT.Configuration;
using OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Tokens.JWT.Services;
using OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Pipeline.Middleware.Extensions;
using MassTransit;
using OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Idempotency;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

// CORS Configuration
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAllPolicy",
        policy => policy.AllowAnyOrigin()
            .AllowAnyMethod()
            .AllowAnyHeader()
            .WithExposedHeaders("Retry-After"));
});

// Database Configuration
var connectionString = builder.Configuration.GetConnectionString("DefaultConnection");
if (string.IsNullOrWhiteSpace(connectionString))
    throw new InvalidOperationException("ConnectionStrings__DefaultConnection is not configured (set it via environment).");

builder.Services.AddDbContext<SubscriptionsDbContext>(options =>
{
    if (connectionString != null)
    {
        options.UseMySQL(connectionString)
            .EnableSensitiveDataLogging()
            .EnableDetailedErrors();
    }
});

// ⚠️ CRÍTICO: Register DbContext as base class for UnitOfWork and BaseRepository
// Sin esto, obtendrás error: "Unable to resolve service for type 'Microsoft.EntityFrameworkCore.DbContext'"
builder.Services.AddScoped<DbContext>(provider => provider.GetRequiredService<SubscriptionsDbContext>());

// Dependency Injection - Repositories
builder.Services.AddIdempotency();
builder.Services.AddScoped<IPaymentRepository, PaymentRepository>();
builder.Services.AddScoped<ISubscriptionRepository, SubscriptionRepository>();
builder.Services.AddScoped<IServicePaymentRepository, ServicePaymentRepository>();
builder.Services.AddScoped<IRentalPaymentRepository, RentalPaymentRepository>();

// Dependency Injection - ACL Facades
// ✅ REACTIVADO: Facade para que otros servicios obtengan datos de suscripciones
builder.Services.AddScoped<OsitoPolar.Subscriptions.Service.Interfaces.ACL.ISubscriptionContextFacade,
    OsitoPolar.Subscriptions.Service.Application.ACL.SubscriptionContextFacade>();

// Dependency Injection - UnitOfWork
builder.Services.AddScoped<OsitoPolar.Subscriptions.Service.Shared.Domain.Repositories.IUnitOfWork, OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Persistence.EFC.Repositories.UnitOfWork>();

// Dependency Injection - Services
// ⚠️ COMENTADO TEMPORALMENTE: PaymentCommandService necesita IStripeService que no está implementado
// builder.Services.AddScoped<IPaymentCommandService, PaymentCommandService>();
builder.Services.AddScoped<ISubscriptionCommandService, SubscriptionCommandService>();
builder.Services.AddScoped<ISubscriptionQueryService, SubscriptionQueryService>();

// HTTP Clients for Cross-Service Communication
var profilesServiceUrl = builder.Configuration["ServiceUrls:Profiles"] ?? "http://profiles-service:8080";
builder.Services.AddHttpClient<IProfilesHttpFacade, ProfilesHttpFacade>(client =>
{
    client.BaseAddress = new Uri(profilesServiceUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
}).AddOsitoResilience().AddHttpMessageHandler<ServiceTokenHandler>();

var workOrdersServiceUrl = builder.Configuration["ServiceUrls:WorkOrders"] ?? "http://workorders-service:8080";
builder.Services.AddHttpClient<IWorkOrdersHttpFacade, WorkOrdersHttpFacade>(client =>
{
    client.BaseAddress = new Uri(workOrdersServiceUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
}).AddOsitoResilience().AddHttpMessageHandler<ServiceTokenHandler>();

var serviceRequestsServiceUrl = builder.Configuration["ServiceUrls:ServiceRequests"] ?? "http://servicerequests-service:8080";
builder.Services.AddHttpClient<IServiceRequestsHttpFacade, ServiceRequestsHttpFacade>(client =>
{
    client.BaseAddress = new Uri(serviceRequestsServiceUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
}).AddOsitoResilience().AddHttpMessageHandler<ServiceTokenHandler>();

var notificationsServiceUrl = builder.Configuration["ServiceUrls:Notifications"] ?? "http://notifications-service:8080";
builder.Services.AddHttpClient<INotificationsHttpFacade, NotificationsHttpFacade>(client =>
{
    client.BaseAddress = new Uri(notificationsServiceUrl);
    client.Timeout = TimeSpan.FromSeconds(30);
}).AddOsitoResilience().AddHttpMessageHandler<ServiceTokenHandler>();

// Stripe Configuration
builder.Services.Configure<StripeConfiguration>(builder.Configuration.GetSection("Stripe"));
builder.Services.AddScoped<IPaymentProvider, StripePaymentProvider>();
builder.Services.AddSingleton<IStripeCheckoutGateway, StripeCheckoutGateway>();
builder.Services.AddScoped<PaymentCompletionService>();

// Checkout redirect allow-list: Payments:AllowedRedirectOrigins (array or comma-separated env value).
var redirectOrigins = builder.Configuration.GetSection("Payments:AllowedRedirectOrigins").Get<string[]>()
                      ?? new[] { builder.Configuration["Payments:AllowedRedirectOrigins"] ?? "http://localhost:5173" };
builder.Services.AddSingleton(new RedirectUrlPolicy(redirectOrigins));

// JWT Token Configuration - Must use same secret as IAM Service
builder.Services.Configure<TokenSettings>(builder.Configuration.GetSection("TokenSettings"));
if (string.IsNullOrWhiteSpace(builder.Configuration["TokenSettings:Secret"]))
    throw new InvalidOperationException("TokenSettings__Secret is not configured (set it via environment).");
builder.Services.AddScoped<ITokenService, TokenService>();
builder.Services.AddTransient<ServiceTokenHandler>();

// ===========================
// MassTransit + RabbitMQ Configuration
// ===========================
builder.Services.AddMassTransit(x =>
{
    // Configure RabbitMQ
    x.UsingRabbitMq((context, cfg) =>
    {
        var rabbitMqHost = builder.Configuration["RabbitMQ:Host"] ?? "localhost";
        var rabbitMqPort = builder.Configuration["RabbitMQ:Port"] ?? "5672";
        var rabbitMqUser = builder.Configuration["RabbitMQ:Username"] ?? "guest";
        var rabbitMqPass = builder.Configuration["RabbitMQ:Password"] is { Length: > 0 } rmqPass ? rmqPass : "guest";

        cfg.Host($"rabbitmq://{rabbitMqHost}:{rabbitMqPort}", h =>
        {
            h.Username(rabbitMqUser);
            h.Password(rabbitMqPass);
        });

        // Configure message retry policy
        cfg.UseMessageRetry(r => r.Incremental(3, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2)));

        // Auto-configure all consumers
        cfg.ConfigureEndpoints(context);
    });
});

Console.WriteLine("✅ MassTransit + RabbitMQ configured for Subscriptions Service");

// Controllers
builder.Services.AddControllers(options =>
{
    options.Conventions.Add(new KebabCaseRouteNamingConvention());
})
    .AddJsonOptions(o => OsitoPolar.Subscriptions.Service.Shared.Contracts.ApiJson.Configure(o.JsonSerializerOptions));
OsitoPolar.Subscriptions.Service.Shared.Contracts.ApiContractExtensions.AddApiContract(builder.Services);

// Swagger/OpenAPI
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "OsitoPolar Subscriptions & Payment Service API",
        Version = "v1",
        Description = "Subscriptions & Payment Microservice - Plans, Payments & Service Payments"
    });
    options.EnableAnnotations();
});

builder.Services.AddOsitoHealth().AddDbContextReadyCheck<SubscriptionsDbContext>();

builder.Services.AddLookupCache();

var app = builder.Build();

// Verify database connection, ensure schema, and seed data on startup
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    var context = services.GetRequiredService<SubscriptionsDbContext>();
    try
    {
        if (builder.Configuration.GetValue<bool>("Database:UseMigrations")) context.Database.Migrate(); // baseline first, see SCHEMA-CHANGES.md
        else
        {
            context.Database.EnsureCreated();
            // Databases created by an older model never get new tables/columns from EnsureCreated: add them (additive, idempotent, never throws).
            if (builder.Configuration.GetValue("Database:AutoUpgrade", true))
                OsitoPolar.Shared.Schema.SchemaUpgrader.UpgradeAsync(context, scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("SchemaUpgrader"), new[]
        {
            new OsitoPolar.Shared.Schema.SchemaBackfill("payments", "event_published", "UPDATE payments SET event_published = 1"),
            new OsitoPolar.Shared.Schema.SchemaBackfill("service_payments", "event_published", "UPDATE service_payments SET event_published = 1, stripe_session_id = stripe_transaction_id WHERE status = 'Completed'"),
        }).GetAwaiter().GetResult();
        }
        Console.WriteLine("✅ Database connection successful and schema ensured");

        // Seed initial data (subscription plans)
        await OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Persistence.EFC.Configuration.DatabaseSeeder.SeedDatabase(context);
    }
    catch (Exception ex)
    {
        Console.WriteLine($"❌ Database initialization failed: {ex.Message}");
    }
}

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

OsitoPolar.Subscriptions.Service.Shared.Contracts.ApiContractExtensions.UseApiExceptionHandler(app);
app.UseCors("AllowAllPolicy");

// JWT Authorization Middleware - validates tokens and sets HttpContext.Items["User"]
app.UseRequestAuthorization();

// Optional Idempotency-Key on POST (after auth so the caller is known)
app.UseIdempotency(ctx => (ctx.Items["User"] as OsitoPolar.Subscriptions.Service.Shared.Domain.Model.User)?.Id ?? 0);

app.UseAuthorization();

app.MapControllers();
app.MapOsitoHealth();

Console.WriteLine("🚀 Subscriptions & Payment Service running on port 5006");

app.Run();
