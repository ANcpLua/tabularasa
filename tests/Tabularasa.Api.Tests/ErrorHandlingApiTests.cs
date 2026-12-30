using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tabularasa.Application;
using Tabularasa.Domain;
using Tabularasa.Kit;

namespace Tabularasa.Api.Tests;

[TestClass]
public sealed class ErrorHandlingApiTests
{
    public TestContext TestContext { get; set; } = null!;

    /// <summary>Catches a number that is no status and gets through to the mapping, which answered 500.</summary>
    [TestMethod]
    [DataRow("999")]
    [DataRow("\"Bogus\"")]
    public async Task AnUnknownStatusInTheBody_IsABadRequest(string status)
    {
        await using var api = new ApiFixture();
        using var http = api.CreateClient();
        using var body = new StringContent(
            $$"""{"status":{{status}},"expectedVersion":1}""", Encoding.UTF8, "application/json");

        using var response = await http.PutAsync($"/api/work-items/{Guid.NewGuid()}/status", body, TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    /// <summary>Catches missing UseStatusCodePages or missing traceId customization on 404 (even with Accept: text/plain).</summary>
    [TestMethod]
    [DataRow("application/json", ArgumentsDisplayName = "default JSON client")]
    [DataRow("text/plain", ArgumentsDisplayName = "non-JSON Accept header")]
    public async Task UnknownRoute_Returns404ProblemDetailsWithTraceId(string accept)
    {
        await using var api = new ApiFixture();
        using var http = api.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/does-not-exist/secret-42");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));

        using var response = await http.SendAsync(request, TestContext.CancellationToken);
        using var problem = (await ProblemAssert.ReadProblemAsync(
            response, HttpStatusCode.NotFound, TestContext.CancellationToken)).Json;
    }

    /// <summary>Catches missing traceId or non-ProblemDetails response on 415 Unsupported Media Type.</summary>
    [TestMethod]
    public async Task UnsupportedMediaType_Returns415ProblemDetailsWithTraceId()
    {
        await using var api = new ApiFixture();
        using var http = api.CreateClient();
        using var content = new StringContent("plain text", Encoding.UTF8, "text/plain");

        using var response = await http.PostAsync("/api/work-items", content, TestContext.CancellationToken);
        using var problem = (await ProblemAssert.ReadProblemAsync(
            response, HttpStatusCode.UnsupportedMediaType, TestContext.CancellationToken)).Json;
    }

    /// <summary>Catches malformed JSON turning into 500 or missing ProblemDetails/traceId.</summary>
    [TestMethod]
    public async Task BrokenJson_Returns400ProblemDetailsWithTraceId()
    {
        await using var api = new ApiFixture();
        using var http = api.CreateClient();
        using var content = new StringContent("{broken", Encoding.UTF8, "application/json");

        using var response = await http.PostAsync("/api/work-items", content, TestContext.CancellationToken);
        var (json, _) = await ProblemAssert.ReadProblemAsync(
            response, HttpStatusCode.BadRequest, TestContext.CancellationToken);
        using (json)
        {
            Assert.IsTrue(json.RootElement.TryGetProperty("errors", out _));
        }
    }

    /// <summary>Catches 401 returning an empty body, missing traceId, or logging wrong user when Negotiate challenges.</summary>
    [TestMethod]
    public async Task UnauthenticatedProductionRequest_Returns401ProblemDetailsWithTraceId()
    {
        var logs = new LogCollector();
        await using var production = new ApiFixture { EnvironmentName = "Production", Logs = logs };
        production.UseKestrel(port: 0);
        using var http = production.CreateClient();

        using var response = await http.GetAsync("/api/work-items", TestContext.CancellationToken);
        using var problem = (await ProblemAssert.ReadProblemAsync(
            response, HttpStatusCode.Unauthorized, TestContext.CancellationToken)).Json;
        Assert.Contains(static h => h.Scheme == "Negotiate", response.Headers.WwwAuthenticate);

        var requestLog = Assert.ContainsSingle(logs.Entries.Where(static e => e.EventId.Id == 1000));
        Assert.AreEqual("anonymous", requestLog.Properties["User"]);
        Assert.AreEqual("/api/work-items", requestLog.Properties["Route"]);
        Assert.AreEqual(401, requestLog.Properties["StatusCode"]);
    }

    /// <summary>Catches controller AppError mapping losing application/problem+json or traceId on 404/409.</summary>
    [TestMethod]
    public async Task ExpectedAppErrors_ReturnProblemDetailsWithTraceIdAndCode()
    {
        await using var api = new ApiFixture();
        using var http = api.CreateClient();

        using var notFound = await http.GetAsync($"/api/work-items/{Guid.NewGuid()}", TestContext.CancellationToken);
        var (notFoundJson, _) = await ProblemAssert.ReadProblemAsync(
            notFound, HttpStatusCode.NotFound, TestContext.CancellationToken);
        using (notFoundJson)
        {
            Assert.AreEqual("work_item.not_found", notFoundJson.RootElement.GetProperty("code").GetString());
        }

        using var payload = new StringContent("""{"code":"DUP-1","title":"First"}""", Encoding.UTF8, "application/json");
        using var first = await http.PostAsync("/api/work-items", payload, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);

        using var duplicatePayload = new StringContent("""{"code":"DUP-1","title":"Second"}""", Encoding.UTF8, "application/json");
        using var conflict = await http.PostAsync("/api/work-items", duplicatePayload, TestContext.CancellationToken);
        var (conflictJson, _) = await ProblemAssert.ReadProblemAsync(
            conflict, HttpStatusCode.Conflict, TestContext.CancellationToken);
        using (conflictJson)
        {
            Assert.AreEqual("work_item.code_taken", conflictJson.RootElement.GetProperty("code").GetString());
        }
    }

    /// <summary>Catches unhandled exceptions leaking stack traces, SQL or connection strings outside Development.</summary>
    [TestMethod]
    public async Task UnhandledException_OutsideDevelopment_HidesStackTraceSqlAndConnectionString()
    {
        var logs = new LogCollector();
        await using var production = new ApiFixture
        {
            EnvironmentName = "Production",
            Logs = logs,
            ConfigureTestServices = static services =>
            {
                services.UseTestUser("operator");
                services.AddSingleton<IWorkItemService, ThrowingWorkItemService>();
            },
        };
        using var http = production.CreateClient();

        using var response = await http.GetAsync("/api/work-items", TestContext.CancellationToken);
        var (json, body) = await ProblemAssert.ReadProblemAsync(
            response, HttpStatusCode.InternalServerError, TestContext.CancellationToken);
        using (json)
        {
            Assert.IsFalse(json.RootElement.TryGetProperty("detail", out _), $"Unexpected detail in Production: {body}");
            Assert.DoesNotContain("SELECT", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Password", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Server=", body, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ThrowingWorkItemService", body, StringComparison.Ordinal);
            Assert.DoesNotContain("InvalidOperationException", body, StringComparison.Ordinal);
        }

        Assert.Contains(
            static e => e.Level == LogLevel.Error,
            logs.Entries,
            "An unexpected 500 must still be logged at Error level on the server.");
    }

    /// <summary>Catches invalid query enum (?status=Bogus) losing application/problem+json or traceId.</summary>
    [TestMethod]
    public async Task InvalidQueryEnum_Returns400ProblemDetailsWithTraceId()
    {
        await using var api = new ApiFixture();
        using var http = api.CreateClient();

        using var response = await http.GetAsync("/api/work-items?status=Bogus", TestContext.CancellationToken);
        var (json, _) = await ProblemAssert.ReadProblemAsync(
            response, HttpStatusCode.BadRequest, TestContext.CancellationToken);
        using (json)
        {
            Assert.IsTrue(json.RootElement.TryGetProperty("errors", out _));
        }
    }

    /// <summary>Catches Development falling back to an HTML developer page instead of ProblemDetails with traceId.</summary>
    [TestMethod]
    public async Task UnhandledException_InDevelopment_ReturnsProblemDetailsWithTraceId()
    {
        await using var dev = new ApiFixture
        {
            ConfigureTestServices = static services =>
                services.AddSingleton<IWorkItemService, ThrowingWorkItemService>(),
        };
        using var http = dev.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/work-items");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));

        using var response = await http.SendAsync(request, TestContext.CancellationToken);
        var (json, _) = await ProblemAssert.ReadProblemAsync(
            response, HttpStatusCode.InternalServerError, TestContext.CancellationToken);
        using (json)
        {
            Assert.IsTrue(json.RootElement.TryGetProperty("detail", out var detail));
            var detailText = detail.GetString();
            Assert.IsNotNull(detailText);
            Assert.Contains("SELECT", detailText, StringComparison.Ordinal);
        }
    }

    /// <summary>Catches caller cancellation being logged as an Error or missing 499 when UseExceptionHandler/IsClientAbort is absent.</summary>
    [TestMethod]
    public async Task CallerAbort_IsNotLoggedAsError()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestLogged = new TaskCompletionSource<CapturedLog>(TaskCreationOptions.RunContinuationsAsynchronously);
        var logs = new LogCollector(entry =>
        {
            if (entry.EventId.Id == 1000)
            {
                requestLogged.TrySetResult(entry);
            }
        });

        await using var api = new ApiFixture
        {
            Logs = logs,
            ConfigureTestServices = services =>
                services.AddSingleton<IWorkItemService>(new BlockingWorkItemService(entered)),
        };
        using var http = api.CreateClient();
        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.CancellationToken);

        var requestTask = http.GetAsync("/api/work-items", callerCts.Token);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);
        await callerCts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(() => requestTask);
        var logEntry = await requestLogged.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.CancellationToken);

        var errorLogs = logs.Entries.Where(static e => e.Level >= LogLevel.Error).ToArray();
        Assert.IsEmpty(
            errorLogs,
            $"Caller abort must not log errors, but logged: {string.Join(" | ", errorLogs.Select(static e => $"{e.Category}: {e.Message}"))}");
        Assert.AreEqual(StatusCodes.Status499ClientClosedRequest, logEntry.Properties["StatusCode"]);
    }

    private sealed class ThrowingWorkItemService : IWorkItemService
    {
        public Task<Result<WorkItem>> CreateAsync(string? code, string? title, CancellationToken cancellationToken = default) =>
            throw LeakException();

        public Task<Result<WorkItem>> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw LeakException();

        public Task<Page<WorkItem>> SearchAsync(WorkItemFilter filter, PageRequest page, CancellationToken cancellationToken = default) =>
            throw LeakException();

        public Task<Result<WorkItem>> ChangeStatusAsync(
            Guid id, WorkItemStatus newStatus, int expectedVersion, CancellationToken cancellationToken = default) =>
            throw LeakException();

        public Task<Result<Guid>> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw LeakException();

        private static InvalidOperationException LeakException() =>
            new("Query failed: SELECT * FROM work_items; Server=db.internal;Password=topsecret");
    }

    private sealed class BlockingWorkItemService(TaskCompletionSource entered) : IWorkItemService
    {
        public Task<Result<WorkItem>> CreateAsync(string? code, string? title, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<WorkItem>> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public async Task<Page<WorkItem>> SearchAsync(
            WorkItemFilter filter, PageRequest page, CancellationToken cancellationToken = default)
        {
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new UnreachableException();
        }

        public Task<Result<WorkItem>> ChangeStatusAsync(
            Guid id, WorkItemStatus newStatus, int expectedVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Guid>> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
