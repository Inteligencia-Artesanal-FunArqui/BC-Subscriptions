using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace OsitoPolar.Subscriptions.Service.Shared.Infrastructure.Idempotency;

/// <summary>Stored outcome of a POST that carried an Idempotency-Key (kept 24h).</summary>
public class IdempotencyRecord
{
    public int Id { get; set; }
    public string Key { get; set; } = string.Empty;
    public int UserId { get; set; }
    public string Route { get; set; } = string.Empty;
    public string RequestHash { get; set; } = string.Empty;
    /// <summary>0 while the first request is still running.</summary>
    public int StatusCode { get; set; }
    public string? ResponseBody { get; set; }
    public string? ContentType { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public static class IdempotencyModelExtensions
{
    public static void ApplyIdempotencyConfiguration(this ModelBuilder builder)
    {
        builder.Entity<IdempotencyRecord>(e =>
        {
            e.ToTable("idempotency_records");
            e.HasKey(r => r.Id);
            e.Property(r => r.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(r => r.Key).HasColumnName("idem_key").HasMaxLength(128).IsRequired();
            e.Property(r => r.UserId).HasColumnName("user_id");
            e.Property(r => r.Route).HasColumnName("route").HasMaxLength(200).IsRequired();
            e.Property(r => r.RequestHash).HasColumnName("request_hash").HasMaxLength(64).IsRequired();
            e.Property(r => r.StatusCode).HasColumnName("status_code");
            e.Property(r => r.ResponseBody).HasColumnName("response_body");
            e.Property(r => r.ContentType).HasColumnName("content_type").HasMaxLength(100);
            e.Property(r => r.CreatedAt).HasColumnName("created_at");
            e.HasIndex(r => new { r.Key, r.UserId, r.Route }).IsUnique().HasDatabaseName("ux_idempotency_key_user_route");
        });
    }
}

public interface IIdempotencyStore
{
    Task<IdempotencyRecord?> FindAsync(string key, int userId, string route);
    /// <summary>Inserts the in-flight placeholder; false when another request already holds the key.</summary>
    Task<IdempotencyRecord?> TryBeginAsync(string key, int userId, string route, string hash);
    Task CompleteAsync(IdempotencyRecord record, int status, string? body, string? contentType);
    Task AbandonAsync(IdempotencyRecord record);
    Task DeleteAsync(IdempotencyRecord record);
}

public class EfIdempotencyStore(DbContext db) : IIdempotencyStore
{
    public Task<IdempotencyRecord?> FindAsync(string key, int userId, string route) =>
        db.Set<IdempotencyRecord>().AsNoTracking()
            .FirstOrDefaultAsync(r => r.Key == key && r.UserId == userId && r.Route == route);

    public async Task<IdempotencyRecord?> TryBeginAsync(string key, int userId, string route, string hash)
    {
        var rec = new IdempotencyRecord { Key = key, UserId = userId, Route = route, RequestHash = hash, CreatedAt = DateTime.UtcNow };
        db.Set<IdempotencyRecord>().Add(rec);
        try
        {
            await db.SaveChangesAsync();
            return rec;
        }
        catch (DbUpdateException)
        {
            db.Entry(rec).State = EntityState.Detached;
            return null;
        }
    }

    public async Task CompleteAsync(IdempotencyRecord record, int status, string? body, string? contentType)
    {
        record.StatusCode = status;
        record.ResponseBody = body;
        record.ContentType = contentType;
        db.Set<IdempotencyRecord>().Update(record);
        await db.SaveChangesAsync();
    }

    public Task AbandonAsync(IdempotencyRecord record) => DeleteAsync(record);

    public async Task DeleteAsync(IdempotencyRecord record)
    {
        await db.Set<IdempotencyRecord>().Where(r => r.Id == record.Id).ExecuteDeleteAsync();
        db.ChangeTracker.Clear();
    }
}

/// <summary>
/// Honours an optional Idempotency-Key header on POST: same key + same body replays the stored response,
/// same key + different body is 422, concurrent duplicate is 409. No header: unchanged behaviour.
/// Place it after authentication so the caller id is known.
/// </summary>
public class IdempotencyMiddleware(RequestDelegate next, Func<HttpContext, int> userId)
{
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    public async Task InvokeAsync(HttpContext ctx)
    {
        var key = ctx.Request.Headers["Idempotency-Key"].FirstOrDefault();
        var uid = userId(ctx);
        if (!HttpMethods.IsPost(ctx.Request.Method) || string.IsNullOrWhiteSpace(key) || uid <= 0)
        {
            await next(ctx);
            return;
        }
        if (key.Length > 128) { await Problem(ctx, 400, "Idempotency-Key is too long (max 128)"); return; }

        var store = ctx.RequestServices.GetRequiredService<IIdempotencyStore>();
        var route = (ctx.Request.Path.Value ?? "/").ToLowerInvariant();
        if (route.Length > 200) route = route[..200];

        ctx.Request.EnableBuffering();
        string hash;
        using (var sha = SHA256.Create())
        {
            using var ms = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(ms);
            ctx.Request.Body.Position = 0;
            ms.Position = 0;
            hash = Convert.ToHexString(sha.ComputeHash(Encoding.UTF8.GetBytes(ctx.Request.QueryString.Value + "|").Concat(ms.ToArray()).ToArray()));
        }

        var existing = await store.FindAsync(key, uid, route);
        if (existing != null && DateTime.UtcNow - existing.CreatedAt > Retention)
        {
            await store.DeleteAsync(existing);
            existing = null;
        }
        if (existing != null)
        {
            if (existing.RequestHash != hash) { await Problem(ctx, 422, "Idempotency-Key was already used with a different request"); return; }
            if (existing.StatusCode == 0) { await Problem(ctx, 409, "A request with this Idempotency-Key is still in progress"); return; }
            ctx.Response.StatusCode = existing.StatusCode;
            ctx.Response.ContentType = existing.ContentType;
            ctx.Response.Headers["Idempotent-Replayed"] = "true";
            if (existing.ResponseBody != null) await ctx.Response.WriteAsync(existing.ResponseBody);
            return;
        }

        var record = await store.TryBeginAsync(key, uid, route, hash);
        if (record == null) { await Problem(ctx, 409, "A request with this Idempotency-Key is still in progress"); return; }

        var original = ctx.Response.Body;
        using var buffer = new MemoryStream();
        ctx.Response.Body = buffer;
        try
        {
            await next(ctx);
            buffer.Position = 0;
            var body = await new StreamReader(buffer, Encoding.UTF8, leaveOpen: true).ReadToEndAsync();
            if (ctx.Response.StatusCode >= 500) await store.AbandonAsync(record);   // let the client retry
            else await store.CompleteAsync(record, ctx.Response.StatusCode, body, ctx.Response.ContentType);
            buffer.Position = 0;
            await buffer.CopyToAsync(original);
        }
        catch
        {
            await store.AbandonAsync(record);
            throw;
        }
        finally
        {
            ctx.Response.Body = original;
        }
    }

    private static async Task Problem(HttpContext ctx, int status, string detail)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = "application/problem+json";
        await ctx.Response.WriteAsync(System.Text.Json.JsonSerializer.Serialize(new { status, title = status == 422 ? "Unprocessable Entity" : status == 409 ? "Conflict" : "Bad Request", detail }));
    }
}

public static class IdempotencyExtensions
{
    public static IServiceCollection AddIdempotency(this IServiceCollection services) =>
        services.AddScoped<IIdempotencyStore, EfIdempotencyStore>();

    public static IApplicationBuilder UseIdempotency(this IApplicationBuilder app, Func<HttpContext, int> userId) =>
        app.UseMiddleware<IdempotencyMiddleware>(userId);
}
