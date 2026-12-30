using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tabularasa.Api.Tests;

public sealed record CapturedLog(
    string Category,
    LogLevel Level,
    EventId EventId,
    string Message,
    Exception? Exception,
    IReadOnlyDictionary<string, object?> Properties);

/// <summary>Captures all log entries emitted during an in-process API test.</summary>
public sealed class LogCollector : ILoggerProvider
{
    private readonly ConcurrentQueue<CapturedLog> _entries = [];
    private readonly Action<CapturedLog>? _onLog;

    public LogCollector(Action<CapturedLog>? onLog = null) => _onLog = onLog;

    public IReadOnlyList<CapturedLog> Entries => [.. _entries];

    public ILogger CreateLogger(string categoryName) => new CollectorLogger(categoryName, _entries, _onLog);

    public void Dispose()
    {
    }

    private sealed class CollectorLogger(
        string category,
        ConcurrentQueue<CapturedLog> entries,
        Action<CapturedLog>? onLog) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var properties = new Dictionary<string, object?>(StringComparer.Ordinal);
            if (state is IEnumerable<KeyValuePair<string, object?>> pairs)
            {
                foreach (var (key, value) in pairs)
                {
                    properties[key] = value;
                }
            }

            var entry = new CapturedLog(category, logLevel, eventId, formatter(state, exception), exception, properties);
            entries.Enqueue(entry);
            onLog?.Invoke(entry);
        }
    }
}

/// <summary>Signs in a fixed test user with chosen roles, used only from test DI overrides.</summary>
internal sealed class TestAuthOptions : AuthenticationSchemeOptions
{
    public string UserName { get; set; } = "test-user";

    public string[] Roles { get; set; } = [];
}

internal sealed class TestAuthHandler(
    IOptionsMonitor<TestAuthOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<TestAuthOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var claims = new List<Claim> { new(ClaimTypes.Name, Options.UserName) };
        claims.AddRange(Options.Roles.Select(static role => new Claim(ClaimTypes.Role, role)));

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme.Name));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
    }
}

internal static class TestAuthExtensions
{
    public static void UseTestUser(this IServiceCollection services, string userName, params string[] roles)
    {
        services.AddAuthentication(TestAuthHandler.SchemeName)
            .AddScheme<TestAuthOptions, TestAuthHandler>(TestAuthHandler.SchemeName, options =>
            {
                options.UserName = userName;
                options.Roles = roles;
            });

        services.PostConfigure<AuthenticationOptions>(static options =>
        {
            options.DefaultScheme = TestAuthHandler.SchemeName;
            options.DefaultAuthenticateScheme = TestAuthHandler.SchemeName;
            options.DefaultChallengeScheme = TestAuthHandler.SchemeName;
            options.DefaultForbidScheme = TestAuthHandler.SchemeName;
        });
    }
}

internal static class ProblemAssert
{
    public static JsonSerializerOptions ApiJson { get; } = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Reads the response and verifies RFC 9457 ProblemDetails with status and traceId.</summary>
    public static async Task<(JsonDocument Json, string RawBody)> ReadProblemAsync(
        HttpResponseMessage response, HttpStatusCode expectedStatus, CancellationToken cancellationToken)
    {
        Assert.AreEqual(expectedStatus, response.StatusCode);
        Assert.IsNotNull(response.Content.Headers.ContentType);
        Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType.MediaType);

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        var json = JsonDocument.Parse(body);
        var root = json.RootElement;

        Assert.AreEqual((int)expectedStatus, root.GetProperty("status").GetInt32());
        Assert.IsTrue(root.TryGetProperty("traceId", out var traceId), $"Missing traceId in ProblemDetails: {body}");
        Assert.IsFalse(string.IsNullOrWhiteSpace(traceId.GetString()), $"Empty traceId in ProblemDetails: {body}");

        return (json, body);
    }
}
