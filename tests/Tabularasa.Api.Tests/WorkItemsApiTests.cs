using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Tabularasa.Contracts;

namespace Tabularasa.Api.Tests;

/// <summary>Through HTTP, controller, service and SQL, and back.</summary>
[TestClass]
public sealed class WorkItemsApiTests : IAsyncDisposable
{
    private static readonly JsonSerializerOptions s_json = ProblemAssert.ApiJson;

    private readonly ApiFixture _api = new();

    public TestContext TestContext { get; set; } = null!;

    public ValueTask DisposeAsync() => _api.DisposeAsync();

    // Bug caught: a field that the mapper forgets or fills from another one. The whole DTO is compared, not a few fields.
    [TestMethod]
    public async Task AWorkItem_IsCreatedReadMovedAndDeleted()
    {
        using var http = _api.CreateClient();
        var before = DateTimeOffset.UtcNow;

        using var createResponse = await http.PostAsJsonAsync(
            "/api/work-items", new CreateWorkItemRequest("US-1", "Erfassen"), s_json, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<WorkItemDto>(s_json, TestContext.CancellationToken);
        Assert.IsNotNull(created);
        Assert.AreEqual(new WorkItemDto(created.Id, "US-1", "Erfassen", WorkItemStatusDto.Open, created.CreatedUtc, 1), created);
        Assert.IsInRange(before, DateTimeOffset.UtcNow, created.CreatedUtc);

        using var moveResponse = await http.PutAsJsonAsync(
            $"/api/work-items/{created.Id}/status",
            new ChangeWorkItemStatusRequest(WorkItemStatusDto.Done, 1),
            s_json,
            TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, moveResponse.StatusCode);
        var moved = await moveResponse.Content.ReadFromJsonAsync<WorkItemDto>(s_json, TestContext.CancellationToken);
        Assert.IsNotNull(moved);
        Assert.AreEqual(created with { Status = WorkItemStatusDto.Done, Version = 2 }, moved);

        Assert.AreEqual(moved, await http.GetFromJsonAsync<WorkItemDto>(
            $"/api/work-items/{created.Id}", s_json, TestContext.CancellationToken));

        var page = await http.GetFromJsonAsync<WorkItemPageDto>(
            "/api/work-items?text=erfass&page=1&pageSize=5", s_json, TestContext.CancellationToken);
        Assert.IsNotNull(page);
        Assert.AreEqual((1L, 1, 5), (page.TotalCount, page.Page, page.PageSize));
        Assert.AreEqual(moved, Assert.ContainsSingle(page.Items));

        using var deleteResponse = await http.DeleteAsync(
            $"/api/work-items/{created.Id}", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        using var getResponse = await http.GetAsync(
            $"/api/work-items/{created.Id}", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.NotFound, getResponse.StatusCode);
    }

    [TestMethod]
    public async Task WrongInput_ComesBackWithTheFieldThatIsWrong()
    {
        using var http = _api.CreateClient();

        using var response = await http.PostAsJsonAsync(
            "/api/work-items", new CreateWorkItemRequest(" ", "x"), s_json, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var error = await response.Content.ReadFromJsonAsync<ValidationProblemDetails>(s_json, TestContext.CancellationToken);
        Assert.IsNotNull(error);
        Assert.AreSequenceEqual(["Code"], error.Errors.Keys);
    }
}
