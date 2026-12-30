using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tabularasa.Application;
using Tabularasa.Contracts;
using Tabularasa.Domain;
using Tabularasa.Kit;

namespace Tabularasa.Api.Tests;

[TestClass]
public sealed class RequestLoggingApiTests
{
    public TestContext TestContext { get; set; } = null!;

    /// <summary>Catches a name with a line break that writes a log line of its own.</summary>
    [TestMethod]
    public async Task AUserName_CannotWriteItsOwnLogLine()
    {
        var logs = new LogCollector();
        await using var api = new ApiFixture
        {
            Logs = logs,
            ConfigureTestServices = static services => services.UseTestUser("alice\r\ninfo: forged"),
        };
        using var http = api.CreateClient();

        using var response = await http.GetAsync("/api/work-items", TestContext.CancellationToken);

        Assert.AreEqual("aliceinfo: forged", Assert.ContainsSingle(logs.Entries.Where(static e => e.EventId.Id == 1000)).Properties["User"]);
    }

    /// <summary>Catches logging raw URLs, query parameters, request payloads or missing structured fields.</summary>
    [TestMethod]
    public async Task EachRequest_LogsOneLineWithMethodRouteTemplateStatusDurationAndUser_WithoutValuesOrContent()
    {
        var logs = new LogCollector();
        await using var api = new ApiFixture { Logs = logs };
        using var http = api.CreateClient();

        using var createResponse = await http.PostAsJsonAsync(
            "/api/work-items",
            new CreateWorkItemRequest("CODE-999", "SecretTitle-999"),
            TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<WorkItemDto>(
            ProblemAssert.ApiJson, TestContext.CancellationToken);
        Assert.IsNotNull(created);

        using var getResponse = await http.GetAsync(
            $"/api/work-items/{created.Id}?text=QuerySecret-888", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, getResponse.StatusCode);

        using var missingResponse = await http.GetAsync("/unknown/PathSecret-777", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NotFound, missingResponse.StatusCode);

        var requestLogs = logs.Entries.Where(static e => e.EventId.Id == 1000).ToArray();
        Assert.HasCount(3, requestLogs);

        var getLog = requestLogs[1];
        Assert.AreEqual(LogLevel.Information, getLog.Level);
        Assert.AreEqual("GET", getLog.Properties["Method"]);
        Assert.AreEqual("/api/work-items/{id:guid}", getLog.Properties["Route"]);
        Assert.AreEqual(200, getLog.Properties["StatusCode"]);
        Assert.AreEqual("developer", getLog.Properties["User"]);
        Assert.IsGreaterThanOrEqualTo(0d, (double)getLog.Properties["ElapsedMs"]!);

        var unmatchedLog = requestLogs[2];
        Assert.AreEqual("GET", unmatchedLog.Properties["Method"]);
        Assert.AreEqual("(unmatched)", unmatchedLog.Properties["Route"]);
        Assert.AreEqual(404, unmatchedLog.Properties["StatusCode"]);
        Assert.AreEqual("developer", unmatchedLog.Properties["User"]);

        var allMessages = string.Join('\n', requestLogs.Select(static e => e.Message));
        Assert.DoesNotContain(created.Id.ToString("D"), allMessages, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CODE-999", allMessages, StringComparison.Ordinal);
        Assert.DoesNotContain("SecretTitle-999", allMessages, StringComparison.Ordinal);
        Assert.DoesNotContain("QuerySecret-888", allMessages, StringComparison.Ordinal);
        Assert.DoesNotContain("PathSecret-777", allMessages, StringComparison.Ordinal);
    }

    /// <summary>Catches ExceptionHandlerMiddleware clearing Endpoint so 500 responses lose their route template in logs.</summary>
    [TestMethod]
    public async Task ServerError_StillLogsMatchedRouteTemplateAndNotRawId()
    {
        var logs = new LogCollector();
        await using var api = new ApiFixture
        {
            Logs = logs,
            ConfigureTestServices = static services =>
                services.AddSingleton<IWorkItemService, FailingGetService>(),
        };
        using var http = api.CreateClient();
        var itemId = Guid.NewGuid();

        using var response = await http.GetAsync($"/api/work-items/{itemId}", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);

        var requestLog = Assert.ContainsSingle(logs.Entries.Where(static e => e.EventId.Id == 1000));
        Assert.AreEqual("/api/work-items/{id:guid}", requestLog.Properties["Route"]);
        Assert.AreEqual(500, requestLog.Properties["StatusCode"]);
        Assert.DoesNotContain(itemId.ToString("D"), requestLog.Message, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FailingGetService : IWorkItemService
    {
        public Task<Result<WorkItem>> CreateAsync(string? code, string? title, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<WorkItem>> GetAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Simulated crash");

        public Task<Page<WorkItem>> SearchAsync(WorkItemFilter filter, PageRequest page, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<WorkItem>> ChangeStatusAsync(
            Guid id, WorkItemStatus newStatus, int expectedVersion, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<Result<Guid>> DeleteAsync(Guid id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
