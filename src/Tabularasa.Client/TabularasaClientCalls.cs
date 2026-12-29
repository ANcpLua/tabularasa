using System.Diagnostics.CodeAnalysis;
using System.Net;
using Microsoft.Kiota.Abstractions;
using Microsoft.Kiota.Abstractions.Serialization;
using Tabularasa.Client.Models;
using Tabularasa.Kit;

namespace Tabularasa.Client;

/// <summary>
/// Runs generated Kiota requests and maps expected HTTP error responses into <see cref="Result{T}" /> so UI code
/// does not need try/catch blocks around domain errors.
/// </summary>
public static class TabularasaClientCalls
{
    /// <summary>Executes a request returning a response body and turns expected API exceptions into <see cref="AppError" />.</summary>
    public static async Task<Result<T>> CallAsync<T>(
        this TabularasaClient client,
        Func<TabularasaClient, Task<T?>> request)
        where T : class
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            return await request(client).ConfigureAwait(false)
                ?? throw new InvalidOperationException("The API returned an empty response body.");
        }
        catch (ApiException exception) when (TryToAppError(exception, out var error))
        {
            return error;
        }
    }

    /// <summary>Executes a request without a response body and turns expected API exceptions into <see cref="AppError" />.</summary>
    public static async Task<Result<bool>> CallAsync(
        this TabularasaClient client,
        Func<TabularasaClient, Task> request)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            await request(client).ConfigureAwait(false);
            return true;
        }
        catch (ApiException exception) when (TryToAppError(exception, out var error))
        {
            return error;
        }
    }

    /// <summary>
    /// Translates an expected Kiota <see cref="ApiException" /> (400/401/403/404/409/422) into an <see cref="AppError" />.
    /// Returns <see langword="false" /> for unexpected server errors (such as 500) so callers do not mislabel them.
    /// </summary>
    public static bool TryToAppError(ApiException exception, [NotNullWhen(true)] out AppError? error)
    {
        ArgumentNullException.ThrowIfNull(exception);

        error = exception switch
        {
            ValidationProblemDetails validation => FromValidation(validation),
            ProblemDetails problem => FromStatus(
                problem.Status is > 0 ? problem.Status.Value : problem.ResponseStatusCode,
                ReadString(problem.AdditionalData, "code"),
                FirstText(problem.Detail, problem.Title)),
            _ => FromStatus(exception.ResponseStatusCode, code: null, message: null),
        };

        return error is not null;
    }

    private static AppError FromValidation(ValidationProblemDetails validation)
    {
        var fields = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (validation.Errors?.AdditionalData is { } entries)
        {
            foreach (var (field, raw) in entries)
            {
                var messages = ExtractMessages(raw);
                if (messages.Length > 0)
                {
                    fields[field] = messages;
                }
            }
        }

        var message = FirstText(validation.Detail, validation.Title) ?? "One or more fields are not valid.";
        return AppError.Validation(fields) with { Message = message };
    }

    private static AppError? FromStatus(int status, string? code, string? message) => status switch
    {
        (int)HttpStatusCode.BadRequest or (int)HttpStatusCode.UnprocessableEntity =>
            AppError.Validation(new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase)) with
            {
                Code = code ?? "validation",
                Message = message ?? "One or more fields are not valid.",
            },
        (int)HttpStatusCode.Unauthorized =>
            AppError.Forbidden(code ?? "unauthorized", message ?? "Sign-in is required."),
        (int)HttpStatusCode.Forbidden =>
            AppError.Forbidden(code ?? "forbidden", message ?? "Access is not allowed."),
        (int)HttpStatusCode.NotFound =>
            AppError.NotFound(code ?? "not_found", message ?? "The requested item was not found."),
        (int)HttpStatusCode.Conflict =>
            AppError.Conflict(code ?? "conflict", message ?? "The change conflicted with the current state."),
        _ => null,
    };

    private static string? ReadString(IDictionary<string, object>? data, string key)
    {
        if (data is null)
        {
            return null;
        }

        foreach (var entry in data)
        {
            if (string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return ExtractText(entry.Value);
            }
        }

        return null;
    }

    private static string[] ExtractMessages(object? raw) => raw switch
    {
        UntypedArray array => [.. array.GetValue().Select(ExtractText).OfType<string>()],
        UntypedString single when ExtractText(single) is { } text => [text],
        string text when !string.IsNullOrWhiteSpace(text) => [text],
        IEnumerable<string> items => [.. items.Where(static item => !string.IsNullOrWhiteSpace(item))],
        _ => [],
    };

    private static string? ExtractText(object? raw) => raw switch
    {
        UntypedString text when !string.IsNullOrWhiteSpace(text.GetValue()) => text.GetValue(),
        string text when !string.IsNullOrWhiteSpace(text) => text,
        _ => null,
    };

    private static string? FirstText(params string?[] candidates) =>
        candidates.FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));
}
