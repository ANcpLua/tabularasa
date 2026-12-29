using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Tabularasa.Contracts;

namespace Tabularasa.Api.Tests;

/// <summary>Through HTTP, controller, service and SQL, and back.</summary>
[TestClass]
public sealed class WorkItemsApiTests : IDisposable
{
    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly ApiFixture _api = new();

    public TestContext TestContext { get; set; } = null!;

    public void Dispose() => _api.Dispose();

    [TestMethod]
    public async Task AWorkItem_IsCreatedReadMovedAndDeleted()
    {
        using var http = _api.CreateClient();

        using var createResponse = await http.PostAsJsonAsync(
            "/api/work-items", new CreateWorkItemRequest("US-1", "Erfassen"), s_json, TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Created, createResponse.StatusCode);
        var created = await createResponse.Content.ReadFromJsonAsync<WorkItemDto>(s_json, TestContext.CancellationToken);
        Assert.AreEqual(("US-1", WorkItemStatusDto.Open, 1), (created!.Code, created.Status, created.Version));

        using var moveResponse = await http.PutAsJsonAsync(
            $"/api/work-items/{created.Id}/status",
            new ChangeWorkItemStatusRequest(WorkItemStatusDto.Done, 1),
            s_json,
            TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, moveResponse.StatusCode);
        var moved = await moveResponse.Content.ReadFromJsonAsync<WorkItemDto>(s_json, TestContext.CancellationToken);
        Assert.AreEqual((WorkItemStatusDto.Done, 2), (moved!.Status, moved.Version));

        var page = await http.GetFromJsonAsync<WorkItemPageDto>(
            "/api/work-items?text=erfass", s_json, TestContext.CancellationToken);
        Assert.AreEqual(1L, page!.TotalCount);
        Assert.AreEqual(created.Id, Assert.ContainsSingle(page.Items).Id);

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
        Assert.Contains("Code", error!.Errors.Keys);
    }

    [TestMethod]
    public async Task OutsideDevelopment_NobodyGetsInWithoutSigningIn()
    {
        await using var production = new ApiFixture { EnvironmentName = "Production" };
        production.UseKestrel(port: 0); // Windows sign-in needs a real connection, which the in-memory server has not.
        using var http = production.CreateClient();

        using var data = await http.GetAsync("/api/work-items", TestContext.CancellationToken);
        using var health = await http.GetAsync("/health", TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.Unauthorized, data.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, health.StatusCode);
    }
}
