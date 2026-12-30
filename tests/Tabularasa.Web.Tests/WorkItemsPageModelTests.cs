using System.Net;
using System.Text.Json;
using Tabularasa.Client.Models;

namespace Tabularasa.Web.Tests;

[TestClass]
public sealed class WorkItemsPageModelTests
{
    private static readonly Guid s_itemId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    public TestContext TestContext { get; set; } = null!;

    // Bug caught: starting a new search from page 2 without resetting Page to 1 leaves the user on an empty page.
    [TestMethod]
    public async Task Search_ResetsToFirstPageAndSendsTrimmedFilters()
    {
        var call = 0;
        using var stub = new StubHttpMessageHandler(_ =>
        {
            call++;
            return call switch
            {
                1 => StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(totalCount: 25, page: 1, pageSize: 10)),
                2 => StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(totalCount: 25, page: 2, pageSize: 10)),
                _ => StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(totalCount: 1, page: 1, pageSize: 10)),
            };
        });
        var model = new WorkItemsPageModel(StubHttpMessageHandler.CreateClient(stub));

        await model.LoadAsync(TestContext.CancellationToken);
        await model.GoToPageAsync(2, TestContext.CancellationToken);
        Assert.AreEqual(2, model.Page);

        model.SearchText = "  US-1  ";
        model.StatusFilter = WorkItemStatusDto.Open;
        await model.SearchAsync(TestContext.CancellationToken);

        Assert.AreEqual(1, model.Page);
        // Each part as a whole: "text=US-1" also stands in "text=US-1%20%20", and "page=1" in "page=12".
        Assert.AreSequenceEqual(
            ["page=1", "pageSize=10", "status=Open", "text=US-1"],
            stub.Requests[^1].Uri.Query.TrimStart('?').Split('&'),
            SequenceOrder.InAnyOrder);
    }

    // Bug caught: off-by-one TotalPages calculation or issuing requests for out-of-range page numbers.
    [TestMethod]
    public async Task GoToPage_ComputesTotalPagesAndIgnoresOutOfBounds()
    {
        using var stub = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(totalCount: 21, page: 1, pageSize: 10)));
        var model = new WorkItemsPageModel(StubHttpMessageHandler.CreateClient(stub));

        await model.LoadAsync(TestContext.CancellationToken);

        Assert.AreEqual(3, model.TotalPages);
        Assert.IsFalse(model.HasPreviousPage);
        Assert.IsTrue(model.HasNextPage);

        await model.GoToPageAsync(0, TestContext.CancellationToken);
        await model.GoToPageAsync(4, TestContext.CancellationToken);

        Assert.HasCount(1, stub.Requests);
        Assert.AreEqual(1, model.Page);
    }

    // Bug caught: clearing NewCode/NewTitle on validation failure or failing to expose field errors under each input.
    [TestMethod]
    public async Task Create_WithValidationError_SetsFieldErrorsAndKeepsUserInput()
    {
        using var stub = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Problem(
            HttpStatusCode.BadRequest,
            """
            {
              "status": 400,
              "errors": {
                "Code": ["Code must not be empty."],
                "Title": ["Title must not be longer than 200 characters."]
              }
            }
            """));
        var model = new WorkItemsPageModel(StubHttpMessageHandler.CreateClient(stub))
        {
            NewCode = " ",
            NewTitle = "zu lang",
        };

        await model.CreateAsync(TestContext.CancellationToken);

        Assert.AreSequenceEqual(["Code must not be empty."], model.ErrorsFor("Code"));
        Assert.AreSequenceEqual(["Title must not be longer than 200 characters."], model.ErrorsFor("Title"));
        Assert.AreEqual(" ", model.NewCode);
        Assert.AreEqual("zu lang", model.NewTitle);
        Assert.IsFalse(model.ChangedMeanwhile);
    }

    // Bug caught: missing field-level feedback when the API rejects a duplicate code with 409 work_item.code_taken.
    [TestMethod]
    public async Task Create_WhenCodeIsTaken_ShowsErrorOnCodeFieldAndKeepsInput()
    {
        using var stub = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Problem(
            HttpStatusCode.Conflict,
            """{"status":409,"detail":"The code 'US-1' is taken.","code":"work_item.code_taken"}"""));
        var model = new WorkItemsPageModel(StubHttpMessageHandler.CreateClient(stub))
        {
            NewCode = "US-1",
            NewTitle = "Doppelt",
        };

        await model.CreateAsync(TestContext.CancellationToken);

        Assert.AreSequenceEqual(["Diese Nummer ist bereits vergeben."], model.ErrorsFor("Code"));
        Assert.AreEqual("US-1", model.NewCode);
        Assert.AreEqual("Doppelt", model.NewTitle);
    }

    // Bug caught: a double click that creates twice and then says the number is taken.
    [TestMethod]
    [Timeout(10_000, CooperativeCancellation = true)]
    public async Task ADoubleClick_SendsOnce()
    {
        var requestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stub = new StubHttpMessageHandler(async (request, ct) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                requestStarted.TrySetResult();
                await releaseResponse.Task.WaitAsync(ct);
                return StubHttpMessageHandler.Json(HttpStatusCode.Created, ItemJson(s_itemId, "US-9", "Neu", "Open", version: 1));
            }

            return StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(0, 1, 10));
        });
        var model = new WorkItemsPageModel(StubHttpMessageHandler.CreateClient(stub)) { NewCode = "US-9", NewTitle = "Neu" };

        var first = model.CreateAsync(TestContext.CancellationToken);
        await requestStarted.Task.WaitAsync(TestContext.CancellationToken);
        Assert.IsTrue(model.IsBusy);

        await model.CreateAsync(TestContext.CancellationToken);
        releaseResponse.SetResult();
        await first;

        Assert.ContainsSingle(stub.Requests.Where(static request => request.Method == HttpMethod.Post));
    }

    // Bug caught: clicking Search, Reset, or GoToPage while a request is in flight mutates Page/filters without sending a request.
    [TestMethod]
    [Timeout(10_000, CooperativeCancellation = true)]
    public async Task BusyGuard_LeavesPageAndFiltersUntouchedWhileRequestIsInFlight()
    {
        var call = 0;
        var inFlightStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stub = new StubHttpMessageHandler(async (_, ct) =>
        {
            call++;
            if (call == 1)
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(totalCount: 25, page: 1, pageSize: 10));
            }

            if (call == 2)
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(totalCount: 25, page: 2, pageSize: 10));
            }

            inFlightStarted.TrySetResult();
            await releaseInFlight.Task.WaitAsync(ct);
            return StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(totalCount: 25, page: 2, pageSize: 10));
        });
        var model = new WorkItemsPageModel(StubHttpMessageHandler.CreateClient(stub))
        {
            SearchText = "keep-me",
            StatusFilter = WorkItemStatusDto.Open,
        };
        await model.LoadAsync(TestContext.CancellationToken);
        await model.GoToPageAsync(2, TestContext.CancellationToken);
        Assert.AreEqual(2, model.Page);

        var inFlight = model.LoadAsync(TestContext.CancellationToken);
        await inFlightStarted.Task.WaitAsync(TestContext.CancellationToken);
        Assert.IsTrue(model.IsBusy);

        await model.GoToPageAsync(3, TestContext.CancellationToken);
        Assert.AreEqual(2, model.Page);

        await model.SearchAsync(TestContext.CancellationToken);
        Assert.AreEqual(2, model.Page);

        await model.ResetSearchAsync(TestContext.CancellationToken);
        Assert.AreEqual(2, model.Page);
        Assert.AreEqual("keep-me", model.SearchText);
        Assert.AreEqual(WorkItemStatusDto.Open, model.StatusFilter);

        releaseInFlight.SetResult();
        await inFlight;
        Assert.HasCount(3, stub.Requests);
    }

    // Bug caught: PageSize <= 0 causes DivideByZeroException in TotalPages.
    [TestMethod]
    [DataRow(0)]
    [DataRow(-5)]
    public void PageSize_RejectsZeroOrNegative(int badPageSize)
    {
        using var stub = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(0, 1, 10)));
        var client = StubHttpMessageHandler.CreateClient(stub);

        var ex = Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => new WorkItemsPageModel(client) { PageSize = badPageSize });
        Assert.AreEqual(nameof(WorkItemsPageModel.PageSize), ex.ParamName);
    }

    // Bug caught: an exception in the log for everybody who closes the page while it loads.
    [TestMethod]
    public async Task ClosingThePage_EndsTheCallQuietly()
    {
        using var closed = new CancellationTokenSource();
        await closed.CancelAsync();
        var token = closed.Token;
        using var stub = new StubHttpMessageHandler(_ => throw new OperationCanceledException(token));
        var model = new WorkItemsPageModel(StubHttpMessageHandler.CreateClient(stub));

        await model.LoadAsync(token);

        Assert.IsFalse(model.IsBusy);
    }

    // Bug caught: leaving old form values or stale field errors behind after a successful create.
    [TestMethod]
    public async Task Create_OnSuccess_ClearsFormAndReloadsList()
    {
        using var stub = new StubHttpMessageHandler(request => request.Method == HttpMethod.Post
            ? StubHttpMessageHandler.Json(HttpStatusCode.Created, ItemJson(s_itemId, "US-9", "Neu", "Open", version: 1))
            : StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(1, 1, 10, ItemJson(s_itemId, "US-9", "Neu", "Open", version: 1))));
        var model = new WorkItemsPageModel(StubHttpMessageHandler.CreateClient(stub))
        {
            NewCode = "US-9",
            NewTitle = "Neu",
        };

        await model.CreateAsync(TestContext.CancellationToken);

        Assert.AreEqual("", model.NewCode);
        Assert.AreEqual("", model.NewTitle);
        Assert.IsEmpty(model.FieldErrors);
        Assert.IsNull(model.ErrorMessage);
        Assert.AreEqual("US-9", Assert.ContainsSingle(model.Items).Code);
    }

    // Bug caught: not updating the item's Version in state causes the second status click to send a stale ExpectedVersion.
    [TestMethod]
    public async Task ChangeStatus_UpdatesItemVersionInPlaceForNextChange()
    {
        var putCall = 0;
        using var stub = new StubHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Get)
            {
                return StubHttpMessageHandler.Json(
                    HttpStatusCode.OK, PageJson(1, 1, 10, ItemJson(s_itemId, "US-1", "Test", "Open", version: 1)));
            }

            putCall++;
            return putCall == 1
                ? StubHttpMessageHandler.Json(HttpStatusCode.OK, ItemJson(s_itemId, "US-1", "Test", "InProgress", version: 2))
                : StubHttpMessageHandler.Json(HttpStatusCode.OK, ItemJson(s_itemId, "US-1", "Test", "Done", version: 3));
        });
        var model = new WorkItemsPageModel(StubHttpMessageHandler.CreateClient(stub));
        await model.LoadAsync(TestContext.CancellationToken);

        await model.ChangeStatusAsync(model.Items[0], WorkItemStatusDto.InProgress, TestContext.CancellationToken);
        await model.ChangeStatusAsync(model.Items[0], WorkItemStatusDto.Done, TestContext.CancellationToken);

        Assert.AreEqual((WorkItemStatusDto.Done, 3), (model.Items[0].Status, model.Items[0].Version));
        var putVersions = stub.Requests
            .Where(static r => r.Method == HttpMethod.Put)
            .Select(static r => JsonDocument.Parse(r.Body!).RootElement.GetProperty("expectedVersion").GetInt32())
            .ToArray();
        Assert.AreSequenceEqual([1, 2], putVersions);
    }

    // Bug caught: missing ChangedMeanwhile flag on 409 conflict or failing to clear it after reloading fresh data.
    [TestMethod]
    public async Task ChangeStatus_WhenChangedMeanwhile_SetsConflictFlagAndClearsOnReload()
    {
        var getCall = 0;
        using var stub = new StubHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Put)
            {
                return StubHttpMessageHandler.Problem(
                    HttpStatusCode.Conflict,
                    """{"status":409,"detail":"Changed","code":"work_item.changed_meanwhile"}""");
            }

            getCall++;
            return getCall == 1
                ? StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(1, 1, 10, ItemJson(s_itemId, "US-1", "Alt", "Open", version: 1)))
                : StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(1, 1, 10, ItemJson(s_itemId, "US-1", "Alt", "InProgress", version: 2)));
        });
        var model = new WorkItemsPageModel(StubHttpMessageHandler.CreateClient(stub));
        await model.LoadAsync(TestContext.CancellationToken);

        await model.ChangeStatusAsync(model.Items[0], WorkItemStatusDto.Done, TestContext.CancellationToken);

        Assert.IsTrue(model.ChangedMeanwhile);
        Assert.Contains("inzwischen geändert", model.ErrorMessage!);
        Assert.AreEqual(WorkItemStatusDto.Open, model.Items[0].Status);

        await model.LoadAsync(TestContext.CancellationToken);

        Assert.IsFalse(model.ChangedMeanwhile);
        Assert.IsNull(model.ErrorMessage);
        Assert.AreEqual((WorkItemStatusDto.InProgress, 2), (model.Items[0].Status, model.Items[0].Version));
    }

    // Bug caught: staying on an empty page 2 after changing the status of the last remaining filtered item on page 2.
    [TestMethod]
    public async Task ChangeStatus_UnderStatusFilter_StepsBackWhenLastItemLeavesPage()
    {
        var getCall = 0;
        using var stub = new StubHttpMessageHandler(request =>
        {
            if (request.Method == HttpMethod.Put)
            {
                return StubHttpMessageHandler.Json(HttpStatusCode.OK, ItemJson(s_itemId, "US-11", "Letzter", "Done", version: 2));
            }

            getCall++;
            return getCall switch
            {
                1 => StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(11, 1, 10, ItemJson(s_itemId, "US-1", "A", "Open", 1))),
                2 => StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(11, 2, 10, ItemJson(s_itemId, "US-11", "Letzter", "Open", 1))),
                3 => StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(10, 2, 10)),
                _ => StubHttpMessageHandler.Json(HttpStatusCode.OK, PageJson(10, 1, 10, ItemJson(s_itemId, "US-1", "A", "Open", 1))),
            };
        });
        var model = new WorkItemsPageModel(StubHttpMessageHandler.CreateClient(stub))
        {
            StatusFilter = WorkItemStatusDto.Open,
        };
        await model.LoadAsync(TestContext.CancellationToken);
        await model.GoToPageAsync(2, TestContext.CancellationToken);

        await model.ChangeStatusAsync(model.Items[0], WorkItemStatusDto.Done, TestContext.CancellationToken);

        Assert.AreEqual(1, model.Page);
        Assert.AreEqual("US-1", Assert.ContainsSingle(model.Items).Code);
    }

    private static string ItemJson(Guid id, string code, string title, string status, int version) =>
        $$"""{"id":"{{id:D}}","code":"{{code}}","title":"{{title}}","status":"{{status}}","createdUtc":"2026-12-29T08:00:00Z","version":{{version}}}""";

    private static string PageJson(long totalCount, int page, int pageSize, params string[] items) =>
        $$"""{"items":[{{string.Join(',', items)}}],"totalCount":{{totalCount}},"page":{{page}},"pageSize":{{pageSize}}}""";
}
