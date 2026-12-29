using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Tabularasa.Client;

namespace Tabularasa.Web.Tests;

[TestClass]
public sealed class WorkItemsPageRenderTests
{
    public TestContext TestContext { get; set; } = null!;

    // Bug caught: broken DI registration, route mapping, or Razor markup fails server-side prerendering of the WorkItems page.
    [TestMethod]
    public async Task GetHomePage_RendersWorkItemsFromApiInGerman()
    {
        using var apiStub = new StubHttpMessageHandler(_ => StubHttpMessageHandler.Json(
            HttpStatusCode.OK,
            """
            {
              "items": [
                {
                  "id": "00000000-0000-0000-0000-000000000001",
                  "code": "US-001",
                  "title": "Beispiel: Auftrag erfassen",
                  "status": "Open",
                  "createdUtc": "2026-12-29T00:00:00Z",
                  "version": 1
                }
              ],
              "totalCount": 1,
              "page": 1,
              "pageSize": 10
            }
            """));
        await using var web = new WebFixture(apiStub);
        using var http = web.CreateClient();

        using var response = await http.GetAsync("/", TestContext.CancellationToken);
        var html = await response.Content.ReadAsStringAsync(TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("Aufgaben", html);
        Assert.Contains("US-001", html);
        Assert.Contains("Beispiel: Auftrag erfassen", html);
        Assert.Contains("Offen", html);
        Assert.Contains("Anlegen", html);
        Assert.Contains("Suchen", html);
    }

    private sealed class WebFixture(StubHttpMessageHandler apiStub) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Api:BaseUrl", "http://localhost:5080");
            builder.ConfigureServices(services =>
            {
                services.AddHttpClient(TabularasaClientRegistration.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => apiStub);
            });
        }
    }
}
