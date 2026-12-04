using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Xpay.Api.Common;
using Xpay.Api.Middleware;
using Xunit;

namespace Xpay.Api.Tests.Common;

public sealed class PasarelaLoggingPrivacyTests
{
    [Theory]
    [InlineData("/api/pasarela/publico/secret-capability")]
    [InlineData("/API/PASARELA/PUBLICO/secret-capability")]
    [InlineData("/api/pasarela/publico")]
    public void Both_normal_and_error_logs_use_a_redacted_checkout_route(string path)
    {
        Assert.Equal("/api/pasarela/publico/[REDACTED]", RequestPathPrivacy.ForLogging(new(path)));
    }

    [Theory]
    [InlineData("/api/comercio/pasarela/cobros")]
    [InlineData("/api/pasarela/publico-other/traceable")]
    [InlineData("/health")]
    public void Unrelated_routes_remain_traceable(string path)
    {
        Assert.Equal(path, RequestPathPrivacy.ForLogging(new(path)));
    }

    [Fact]
    public async Task An_unhandled_error_preserves_correlation_without_logging_the_capability()
    {
        var logger = new CapturingLogger();
        var middleware = new ErrorHandlingMiddleware(_ => throw new InvalidOperationException("Synthetic safe failure"), logger);
        var http = new DefaultHttpContext();
        http.Request.Path = "/api/pasarela/publico/synthetic-private-token";
        http.Request.Method = "GET";
        http.Items["CorrelationId"] = "synthetic-correlation";
        http.Response.Body = new MemoryStream();
        await middleware.InvokeAsync(http);
        Assert.Equal(500, http.Response.StatusCode);
        Assert.Single(logger.Messages);
        Assert.Contains("synthetic-correlation", logger.Messages[0]);
        Assert.Contains("[REDACTED]", logger.Messages[0]);
        Assert.DoesNotContain("synthetic-private-token", logger.Messages[0]);
    }

    private sealed class CapturingLogger : ILogger<ErrorHandlingMiddleware>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }
}
