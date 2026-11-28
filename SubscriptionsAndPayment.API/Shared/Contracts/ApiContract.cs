using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.AspNetCore.Mvc;

namespace OsitoPolar.Subscriptions.Service.Shared.Contracts;

/// <summary>snake_case helpers: the frontend compares status values literally (in_progress, on_hold...).</summary>
public static class SnakeCase
{
    public static string Of(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var sb = new StringBuilder(value.Length + 4);
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (c == ' ' || c == '-') { sb.Append('_'); continue; }
            if (char.IsUpper(c) && i > 0 && value[i - 1] != '_' && value[i - 1] != ' ' && value[i - 1] != '-' && !char.IsUpper(value[i - 1])) sb.Append('_');
            sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    public static string Of(Enum value) => Of(value.ToString());

    /// <summary>Normalises "in_progress" / "InProgress" / "in-progress" to one comparable token.</summary>
    public static string Key(string? value) => Of(value).Replace("_", string.Empty);
}

public static class ApiJson
{
    /// <summary>Enums are written snake_case and read in either PascalCase or snake_case (or numerically).</summary>
    public static void Configure(JsonSerializerOptions options)
    {
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: true));
    }
}

/// <summary>?page=&amp;pageSize= (defaults 1/50, max 200); the body stays a plain array, the total goes in X-Total-Count.</summary>
public static class Paging
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;

    public static (int Page, int PageSize) Normalize(int? page, int? pageSize)
    {
        var p = page is null or < 1 ? 1 : page.Value;
        var s = pageSize is null or < 1 ? DefaultPageSize : Math.Min(pageSize.Value, MaxPageSize);
        return (p, s);
    }

    public static IReadOnlyList<T> Slice<T>(IEnumerable<T> items, int? page, int? pageSize, out int total)
    {
        var list = items as IList<T> ?? items.ToList();
        total = list.Count;
        var (p, s) = Normalize(page, pageSize);
        return list.Skip((p - 1) * s).Take(s).ToList();
    }

    public static IActionResult PagedOk<T>(this ControllerBase controller, IEnumerable<T> items, int? page, int? pageSize)
    {
        var slice = Slice(items, page, pageSize, out var total);
        controller.Response.Headers["X-Total-Count"] = total.ToString();
        controller.Response.Headers["Access-Control-Expose-Headers"] = "X-Total-Count";
        return controller.Ok(slice);
    }
}

/// <summary>Maps domain exceptions to ProblemDetails; 500s never leak the exception message.</summary>
public class ApiExceptionHandler : IExceptionHandler
{
    private readonly ILogger<ApiExceptionHandler> _logger;

    public ApiExceptionHandler(ILogger<ApiExceptionHandler> logger) => _logger = logger;

    public static (int Status, string Title) Map(Exception ex) => ex switch
    {
        KeyNotFoundException => (404, "Not found"),
        UnauthorizedAccessException => (403, "Forbidden"),
        Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException => (409, "Conflict"),
        ArgumentException or FormatException or BadHttpRequestException or JsonException => (400, "Validation failed"),
        _ when ex.GetType().Name == "InvalidStatusTransitionException" => (409, "Invalid status transition"),
        InvalidOperationException => (409, "Conflict"),
        _ => (500, "Internal server error")
    };

    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        var (status, title) = Map(exception);
        if (status == 500) _logger.LogError(exception, "Unhandled exception");
        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            Detail = status == 500 ? "An unexpected error occurred." : exception.Message
        };
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(problem, (JsonSerializerOptions?)null, "application/problem+json", ct);
        return true;
    }
}

public static class ApiContractExtensions
{
    /// <summary>Registers the exception handler + ProblemDetails; pair with app.UseApiExceptionHandler().</summary>
    public static IServiceCollection AddApiContract(this IServiceCollection services)
    {
        services.AddProblemDetails();
        services.AddExceptionHandler<ApiExceptionHandler>();
        return services;
    }

    public static IApplicationBuilder UseApiExceptionHandler(this IApplicationBuilder app) => app.UseExceptionHandler();
}
