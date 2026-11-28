using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Idempotency;
using Xunit;

namespace SubscriptionsAndPayment.Tests;

public class IdempotencyKeyTests : IDisposable
{
    private sealed class Ctx(DbContextOptions<Ctx> o) : DbContext(o)
    {
        protected override void OnModelCreating(ModelBuilder b) => b.ApplyIdempotencyConfiguration();
    }

    private readonly SqliteConnection _conn = new("DataSource=:memory:");
    private readonly ServiceProvider _sp;
    private int _executions;

    public IdempotencyKeyTests()
    {
        _conn.Open();
        var s = new ServiceCollection();
        s.AddDbContext<Ctx>(o => o.UseSqlite(_conn));
        s.AddScoped<DbContext>(p => p.GetRequiredService<Ctx>());
        s.AddScoped<IIdempotencyStore, EfIdempotencyStore>();
        _sp = s.BuildServiceProvider();
        using var scope = _sp.CreateScope();
        scope.ServiceProvider.GetRequiredService<Ctx>().Database.EnsureCreated();
    }

    public void Dispose() { _sp.Dispose(); _conn.Dispose(); }

    private async Task<DefaultHttpContext> Call(string? key, string body, int user = 1, string path = "/api/v1/x", int status = 201, string method = "POST")
    {
        var mw = new IdempotencyMiddleware(async ctx =>
        {
            _executions++;
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.WriteAsync("{\"n\":" + _executions + "}");
        }, _ => user);
        var http = new DefaultHttpContext { RequestServices = _sp.CreateScope().ServiceProvider };
        http.Request.Method = method;
        http.Request.Path = path;
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        http.Response.Body = new MemoryStream();
        if (key != null) http.Request.Headers["Idempotency-Key"] = key;
        await mw.InvokeAsync(http);
        return http;
    }

    private static string Body(DefaultHttpContext c)
    {
        c.Response.Body.Position = 0;
        return new StreamReader(c.Response.Body).ReadToEnd();
    }

    [Fact]
    public async Task SameKeySameBody_ReplaysStoredResponse_WithoutReexecuting()
    {
        var first = await Call("k1", "{\"a\":1}");
        var second = await Call("k1", "{\"a\":1}");
        Assert.Equal(1, _executions);
        Assert.Equal(201, second.Response.StatusCode);
        Assert.Equal(Body(first), Body(second));
        Assert.Equal("true", second.Response.Headers["Idempotent-Replayed"].ToString());
    }

    [Fact]
    public async Task SameKeyDifferentBody_Returns422()
    {
        await Call("k2", "{\"a\":1}");
        var second = await Call("k2", "{\"a\":2}");
        Assert.Equal(422, second.Response.StatusCode);
        Assert.Equal(1, _executions);
    }

    [Fact]
    public async Task NoHeader_ExecutesEveryTime()
    {
        await Call(null, "{}");
        await Call(null, "{}");
        Assert.Equal(2, _executions);
    }

    [Fact]
    public async Task KeysAreScopedPerUser()
    {
        await Call("k3", "{}", user: 1);
        await Call("k3", "{}", user: 2);
        Assert.Equal(2, _executions);
    }

    [Fact]
    public async Task ServerErrors_AreNotStored_SoRetryRuns()
    {
        await Call("k4", "{}", status: 500);
        await Call("k4", "{}", status: 201);
        Assert.Equal(2, _executions);
    }

    [Fact]
    public async Task Get_IsNeverIntercepted()
    {
        await Call("k5", "", method: "GET");
        await Call("k5", "", method: "GET");
        Assert.Equal(2, _executions);
    }

    [Fact]
    public async Task ExpiredRecord_IsIgnored()
    {
        await Call("k6", "{}");
        using (var scope = _sp.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Ctx>();
            await db.Set<IdempotencyRecord>().ExecuteUpdateAsync(s => s.SetProperty(r => r.CreatedAt, DateTime.UtcNow.AddHours(-25)));
        }
        await Call("k6", "{}");
        Assert.Equal(2, _executions);
    }
}
