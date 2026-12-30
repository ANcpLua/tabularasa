using System.Net;
using Tabularasa.Client.Models;

namespace Tabularasa.Api.Tests;

/// <summary>The client that Kiota generated fits the API it was generated from.</summary>
[TestClass]
public sealed class GeneratedClientTests : IDisposable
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
        Assert.AreEqual(
            ("US-1", "Erfassen", WorkItemStatusDto.Open, 1), (created!.Code, created.Title, created.Status, created.Version));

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
        Assert.AreSequenceEqual(["Code"], error.Errors!.AdditionalData.Keys);
    }
}
