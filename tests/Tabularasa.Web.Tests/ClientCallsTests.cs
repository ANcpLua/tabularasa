using System.Net;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using Microsoft.Kiota.Abstractions;
using Tabularasa.Client;
using Tabularasa.Client.Models;
using Tabularasa.Kit;

namespace Tabularasa.Web.Tests;

[TestClass]
public sealed class ClientCallsTests
{
    public TestContext TestContext { get; set; } = null!;

    // Bug caught: forgetting UseDefaultCredentials = true breaks Windows sign-in, or keeping a trailing slash doubles "//api".
    [TestMethod]
    public async Task AddTabularasaClient_ConfiguresDefaultCredentialsAndTrimsTrailingSlash()
    {
        var services = new ServiceCollection();
        services.AddTabularasaClient(new Uri("http://intranet.local/app/"));

        using var defaultProvider = services.BuildServiceProvider();
        var options = defaultProvider.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>()
            .Get(TabularasaClientRegistration.HttpClientName);
        var builder = new TestHandlerBuilder(defaultProvider);
        foreach (var configure in options.HttpMessageHandlerBuilderActions)
        {
            configure(builder);
        }

        var primary = Assert.IsInstanceOfType<HttpClientHandler>(builder.PrimaryHandler);
        Assert.IsTrue(primary.UseDefaultCredentials);

        using var stub = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.Json(HttpStatusCode.OK, """{"items":[],"totalCount":0,"page":1,"pageSize":10}"""));
        services.AddTabularasaClient(new Uri("http://intranet.local/app/"))
            .ConfigurePrimaryHttpMessageHandler(() => stub);

        using var stubProvider = services.BuildServiceProvider();
        var client = stubProvider.GetRequiredService<TabularasaClient>();
        var result = await client.CallAsync(api => api.Api.WorkItems.GetAsync(cancellationToken: TestContext.CancellationToken));

        Assert.IsInstanceOfType<Result<WorkItemPageDto>.Success>(result);
        var sent = Assert.ContainsSingle(stub.Requests);
        Assert.AreEqual("http://intranet.local/app/api/work-items", sent.Uri.AbsoluteUri);
    }

    // Bug caught: accepting a relative URI defers a configuration mistake until the first HTTP call.
    [TestMethod]
    public void AddTabularasaClient_RejectsRelativeBaseAddress()
    {
        var services = new ServiceCollection();

        Assert.ThrowsExactly<ArgumentException>(
            () => services.AddTabularasaClient(new Uri("/api", UriKind.Relative)));
    }

    // Bug caught: forgetting to unwrap Kiota UntypedArray/UntypedString leaves ValidationProblemDetails.Fields empty.
    [TestMethod]
    public async Task CallAsync_MapsValidationProblemDetailsFieldsFromKiotaJson()
    {
        using var stub = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Problem(
            HttpStatusCode.BadRequest,
            """
            {
              "title": "One or more validation errors occurred.",
              "status": 400,
              "errors": {
                "Code": ["Code must not be empty."],
                "Title": ["Title must not be empty."]
              }
            }
            """));
        var client = StubHttpMessageHandler.CreateClient(stub);

        var result = await client.CallAsync(api => api.Api.WorkItems.PostAsync(
            new CreateWorkItemRequest { Code = "", Title = "" }, cancellationToken: TestContext.CancellationToken));

        var error = Assert.IsInstanceOfType<Result<WorkItemDto>.Failure>(result).Error;
        Assert.AreEqual(ErrorKind.Validation, error.Kind);
        Assert.AreEqual("validation", error.Code);
        Assert.AreSequenceEqual(["Code must not be empty."], error.Fields["code"]);
        Assert.AreSequenceEqual(["Title must not be empty."], error.Fields["title"]);
    }

    // Bug caught: losing the "code" UntypedString extension on 409 ProblemDetails breaks "changed_meanwhile" detection.
    [TestMethod]
    public async Task CallAsync_MapsConflictProblemDetailsWithExtensionCode()
    {
        using var stub = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Problem(
            HttpStatusCode.Conflict,
            """
            {
              "title": "Conflict",
              "status": 409,
              "detail": "Work item 'US-1' was changed by someone else. Load it again.",
              "code": "work_item.changed_meanwhile"
            }
            """));
        var client = StubHttpMessageHandler.CreateClient(stub);

        var result = await client.CallAsync(api => api.Api.WorkItems[Guid.NewGuid()].Status.PutAsync(
            new ChangeWorkItemStatusRequest { Status = WorkItemStatusDto.Done, ExpectedVersion = 1 },
            cancellationToken: TestContext.CancellationToken));

        var error = Assert.IsInstanceOfType<Result<WorkItemDto>.Failure>(result).Error;
        Assert.AreEqual(ErrorKind.Conflict, error.Kind);
        Assert.AreEqual("work_item.changed_meanwhile", error.Code);
        Assert.AreEqual("Work item 'US-1' was changed by someone else. Load it again.", error.Message);
    }

    // Bug caught: wrong HTTP status mapping or missing base ApiException handling for unmapped 403 responses.
    [TestMethod]
    [DataRow(HttpStatusCode.NotFound, ErrorKind.NotFound, "work_item.not_found", """{"status":404,"detail":"Missing","code":"work_item.not_found"}""", ArgumentsDisplayName = "404 ProblemDetails")]
    [DataRow(HttpStatusCode.Unauthorized, ErrorKind.Forbidden, "unauthorized", """{"status":401,"title":"Unauthorized"}""", ArgumentsDisplayName = "401 ProblemDetails")]
    [DataRow(HttpStatusCode.Forbidden, ErrorKind.Forbidden, "forbidden", "", ArgumentsDisplayName = "403 plain ApiException")]
    public async Task CallAsync_MapsNotFoundUnauthorizedAndForbidden(
        HttpStatusCode status, ErrorKind expectedKind, string expectedCode, string body)
    {
        using var stub = new StubHttpMessageHandler(_ =>
            string.IsNullOrEmpty(body) ? new HttpResponseMessage(status) : StubHttpMessageHandler.Problem(status, body));
        var client = StubHttpMessageHandler.CreateClient(stub);

        var result = await client.CallAsync(
            api => api.Api.WorkItems[Guid.NewGuid()].DeleteAsync(cancellationToken: TestContext.CancellationToken));

        var error = Assert.IsInstanceOfType<Result<bool>.Failure>(result).Error;
        Assert.AreEqual(expectedKind, error.Kind);
        Assert.AreEqual(expectedCode, error.Code);
    }

    // Bug caught: swallowing HTTP 500 as a fake domain AppError hides unexpected server crashes.
    [TestMethod]
    public async Task CallAsync_DoesNotMislabelUnexpectedServerError()
    {
        using var stub = new StubHttpMessageHandler(_ =>
            StubHttpMessageHandler.Problem(HttpStatusCode.InternalServerError, """{"status":500,"title":"Server Error"}"""));
        var client = StubHttpMessageHandler.CreateClient(stub);

        var exception = await Assert.ThrowsExactlyAsync<ApiException>(() => client.CallAsync(
            api => api.Api.WorkItems.GetAsync(cancellationToken: TestContext.CancellationToken)));

        Assert.AreEqual(500, exception.ResponseStatusCode);
    }

    private sealed class TestHandlerBuilder(IServiceProvider services) : HttpMessageHandlerBuilder
    {
        public override string Name { get; set; } = TabularasaClientRegistration.HttpClientName;

        public override HttpMessageHandler PrimaryHandler { get; set; } = new HttpClientHandler();

        public override IList<DelegatingHandler> AdditionalHandlers { get; } = [];

        public override IServiceProvider Services => services;

        public override HttpMessageHandler Build() => PrimaryHandler;
    }
}
