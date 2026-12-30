using System.Security.Claims;
using Microsoft.AspNetCore.Diagnostics;

namespace Tabularasa.Api.Infrastructure;

internal static class RequestLogging
{
    public static WebApplication UseRequestLogging(this WebApplication app)
    {
        app.UseMiddleware<RequestLoggingMiddleware>();
        return app;
    }
}

/// <summary>Writes one structured line per request with route template and user, never URL values or payloads.</summary>
internal sealed partial class RequestLoggingMiddleware(
    RequestDelegate next,
    ILogger<RequestLoggingMiddleware> logger,
    TimeProvider clock)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var started = clock.GetTimestamp();
        try
        {
            await next(context);
        }
        finally
        {
            if (logger.IsEnabled(LogLevel.Information))
            {
                var elapsedMs = clock.GetElapsedTime(started).TotalMilliseconds;
                var route = RouteTemplate(context);
                var user = UserName(context.User);
                LogRequest(logger, context.Request.Method, route, context.Response.StatusCode, elapsedMs, user);
            }
        }
    }

    private static string RouteTemplate(HttpContext context)
    {
        // ExceptionHandlerMiddleware clears the active endpoint and preserves the matched one on its feature.
        var endpoint = context.GetEndpoint() ?? context.Features.Get<IExceptionHandlerFeature>()?.Endpoint;
        if (endpoint is not RouteEndpoint { RoutePattern.RawText: { Length: > 0 } rawText })
        {
            return "(unmatched)";
        }

        return rawText.StartsWith('/') ? rawText : $"/{rawText}";
    }

    private static string UserName(ClaimsPrincipal user) => user.Identity switch
    {
        // A line break in a name would write a log line of its own.
        { IsAuthenticated: true, Name: { Length: > 0 } name } => string.Concat(name.Where(static c => !char.IsControl(c))),
        _ => "anonymous",
    };

    [LoggerMessage(
        EventId = 1000,
        Level = LogLevel.Information,
        SkipEnabledCheck = true,
        Message = "HTTP {Method} {Route} -> {StatusCode} in {ElapsedMs:F1} ms ({User})")]
    private static partial void LogRequest(
        ILogger logger, string method, string route, int statusCode, double elapsedMs, string user);
}
