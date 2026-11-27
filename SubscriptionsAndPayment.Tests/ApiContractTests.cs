using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using OsitoPolar.Subscriptions.Service.Shared.Contracts;
using Xunit;

namespace SubscriptionsAndPayment.Tests;

public class ApiContractTests
{
    private enum Sample { Pending, InProgress, OnHold }

    [Theory]
    [InlineData("InProgress", "in_progress")]
    [InlineData("OnHold", "on_hold")]
    [InlineData("Pending", "pending")]
    [InlineData("in_progress", "in_progress")]
    [InlineData("On Leave", "on_leave")]
    public void SnakeCase_Converts(string input, string expected) => Assert.Equal(expected, SnakeCase.Of(input));

    [Fact]
    public void Json_WritesEnumsSnakeCase_AndReadsBothSpellings()
    {
        var o = new JsonSerializerOptions();
        ApiJson.Configure(o);
        Assert.Equal("\"in_progress\"", JsonSerializer.Serialize(Sample.InProgress, o));
        Assert.Equal(Sample.OnHold, JsonSerializer.Deserialize<Sample>("\"on_hold\"", o));
        Assert.Equal(Sample.OnHold, JsonSerializer.Deserialize<Sample>("\"OnHold\"", o));
        Assert.Equal(Sample.InProgress, JsonSerializer.Deserialize<Sample>("1", o));
    }

    [Theory]
    [InlineData(null, null, 1, 50)]
    [InlineData(0, 0, 1, 50)]
    [InlineData(3, 500, 3, 200)]
    [InlineData(2, 10, 2, 10)]
    public void Paging_Normalizes(int? page, int? size, int p, int s) => Assert.Equal((p, s), Paging.Normalize(page, size));

    [Fact]
    public void Paging_SlicesAndReportsTotal()
    {
        var slice = Paging.Slice(Enumerable.Range(1, 120), 2, 50, out var total);
        Assert.Equal(120, total);
        Assert.Equal(50, slice.Count);
        Assert.Equal(51, slice[0]);
    }

    [Theory]
    [InlineData(typeof(KeyNotFoundException), 404)]
    [InlineData(typeof(UnauthorizedAccessException), 403)]
    [InlineData(typeof(ArgumentException), 400)]
    [InlineData(typeof(InvalidOperationException), 409)]
    [InlineData(typeof(NotSupportedException), 500)]
    public void Handler_MapsStatus(Type type, int status) =>
        Assert.Equal(status, ApiExceptionHandler.Map((Exception)Activator.CreateInstance(type)!).Status);

    [Fact]
    public async Task Handler_500_DoesNotLeakMessage()
    {
        var ctx = new DefaultHttpContext();
        ctx.Response.Body = new MemoryStream();
        var handler = new ApiExceptionHandler(NullLogger<ApiExceptionHandler>.Instance);
        await handler.TryHandleAsync(ctx, new NotSupportedException("secret connection string"), default);
        ctx.Response.Body.Position = 0;
        var body = new StreamReader(ctx.Response.Body).ReadToEnd();
        Assert.Equal(500, ctx.Response.StatusCode);
        Assert.DoesNotContain("secret", body);
    }
}
