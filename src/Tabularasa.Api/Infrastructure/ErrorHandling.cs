using System.Diagnostics;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;

namespace Tabularasa.Api.Infrastructure;

internal static class ErrorHandling
{
    public static IServiceCollection AddApiErrorHandling(this IServiceCollection services)
    {
        services.AddProblemDetails(static options => options.CustomizeProblemDetails = static context =>
        {
            context.ProblemDetails.Extensions["traceId"] = TraceId(context.HttpContext);
        });

        services.AddExceptionHandler<ApiExceptionHandler>();
        services.Configure<ExceptionHandlerOptions>(static options =>
        {
            options.SuppressDiagnosticsCallback = static context => IsClientAbort(context.Exception, context.HttpContext);
        });

        return services;
    }

    public static WebApplication UseApiErrorHandling(this WebApplication app)
    {
        app.UseExceptionHandler();
        app.UseStatusCodePages(static async statusContext =>
        {
            var httpContext = statusContext.HttpContext;
            var problemDetails = httpContext.RequestServices.GetRequiredService<IProblemDetailsService>();
            var problem = new ProblemDetails { Status = httpContext.Response.StatusCode };
            await WriteProblemAsync(httpContext, problemDetails, problem, httpContext.RequestAborted);
        });

        return app;
    }

    /// <summary>True when the caller hung up or cancelled the request; not a server failure.</summary>
    public static bool IsClientAbort(Exception exception, HttpContext httpContext) =>
        httpContext.RequestAborted.IsCancellationRequested
        && (exception is OperationCanceledException || exception.InnerException is OperationCanceledException);

    /// <summary>Writes RFC 9457 ProblemDetails even when the client sends a non-JSON Accept header.</summary>
    public static async Task WriteProblemAsync(
        HttpContext httpContext,
        IProblemDetailsService problemDetails,
        ProblemDetails problem,
        CancellationToken cancellationToken)
    {
        var wrote = await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = problem,
        });

        if (wrote)
        {
            return;
        }

        var status = problem.Status ?? httpContext.Response.StatusCode;
        problem.Status = status;
        problem.Title ??= ReasonPhrases.GetReasonPhrase(status);
        problem.Extensions["traceId"] = TraceId(httpContext);

        await httpContext.Response.WriteAsJsonAsync(
            problem, options: null, contentType: "application/problem+json", cancellationToken: cancellationToken);
    }

    public static string TraceId(HttpContext httpContext) =>
        Activity.Current?.Id ?? httpContext.TraceIdentifier;
}

/// <summary>
/// Turns unhandled exceptions into ProblemDetails with traceId and keeps stack traces, SQL and connection strings
/// out of responses outside Development.
/// </summary>
internal sealed class ApiExceptionHandler(
    IProblemDetailsService problemDetails,
    IHostEnvironment environment) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(
        HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (ErrorHandling.IsClientAbort(exception, httpContext))
        {
            if (!httpContext.Response.HasStarted)
            {
                httpContext.Response.StatusCode = StatusCodes.Status499ClientClosedRequest;
            }

            return true;
        }

        var (status, title) = exception switch
        {
            BadHttpRequestException badRequest => (badRequest.StatusCode, ReasonPhrases.GetReasonPhrase(badRequest.StatusCode)),
            _ => (StatusCodes.Status500InternalServerError, "An unexpected error occurred."),
        };

        var problem = new ProblemDetails
        {
            Status = status,
            Title = string.IsNullOrEmpty(title) ? "An unexpected error occurred." : title,
            Detail = environment.IsDevelopment() ? exception.Message : null,
        };

        httpContext.Response.StatusCode = status;
        await ErrorHandling.WriteProblemAsync(httpContext, problemDetails, problem, cancellationToken);
        return true;
    }
}
