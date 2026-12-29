using System.Net;
using Tabularasa.Client.Models;

namespace Tabularasa.Api.Tests;

/// <summary>From the generated client through HTTP, controller, service and SQL, and back.</summary>
[TestClass]
public sealed class WorkItemsApiTests : IDisposable
{
    private readonly ApiFixture _api = new();

    public TestContext TestContext { get; set; } = null!;

    public void Dispose() => _api.Dispose();

    [TestMethod]
    public async Task AWorkItem_IsCreatedReadMovedAndDeleted()
    {
        var workItems = _api.CreateApiClient().Api.WorkItems;

        var created = await workItems.PostAsync(
            new CreateWorkItemRequest { Code = "US-1", Title = "Erfassen" }, cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual(("US-1", WorkItemStatusDto.Open, 1), (created!.Code, created.Status, created.Version));

        var moved = await workItems[created.Id!.Value].Status.PutAsync(
            new ChangeWorkItemStatusRequest { Status = WorkItemStatusDto.Done, ExpectedVersion = 1 },
            cancellationToken: TestContext.CancellationToken);
        Assert.AreEqual((WorkItemStatusDto.Done, 2), (moved!.Status, moved.Version));

        var page = await workItems.GetAsync(
            request => request.QueryParameters.Text = "erfass", TestContext.CancellationToken);
        Assert.AreEqual(1L, page!.TotalCount);
        Assert.AreEqual(created.Id, Assert.ContainsSingle(page.Items!).Id);

        await workItems[created.Id.Value].DeleteAsync(cancellationToken: TestContext.CancellationToken);
        var gone = await Assert.ThrowsExactlyAsync<ProblemDetails>(
            () => workItems[created.Id.Value].GetAsync(cancellationToken: TestContext.CancellationToken));
        Assert.AreEqual((int)HttpStatusCode.NotFound, gone.ResponseStatusCode);
    }

    [TestMethod]
    public async Task WrongInput_ComesBackWithTheFieldThatIsWrong()
    {
        var error = await Assert.ThrowsExactlyAsync<ValidationProblemDetails>(() => _api.CreateApiClient().Api.WorkItems.PostAsync(
            new CreateWorkItemRequest { Code = " ", Title = "x" }, cancellationToken: TestContext.CancellationToken));

        Assert.AreEqual((int)HttpStatusCode.BadRequest, error.ResponseStatusCode);
        Assert.Contains("Code", error.Errors!.AdditionalData.Keys);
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
