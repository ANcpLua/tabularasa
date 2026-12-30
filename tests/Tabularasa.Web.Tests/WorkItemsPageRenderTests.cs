using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tabularasa.Client;
using Tabularasa.Web.Components.Pages;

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

    // Bug caught: without its own sign-in the page hands everybody the rights of the account it runs under.
    [TestMethod]
    public async Task OutsideDevelopment_NobodySeesThePageWithoutSigningIn()
    {
        using var apiStub = new StubHttpMessageHandler(_ => throw new InvalidOperationException("The API must not be asked."));
        await using var web = new WebFixture(apiStub) { EnvironmentName = "Production" };
        web.UseKestrel(port: 0); // Windows sign-in needs a real connection, which the in-memory server has not.
        using var http = web.CreateClient();

        using var response = await http.GetAsync("/", TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // Bug caught: hostile Authentication:DefaultScheme configuration overriding Negotiate outside Development.
    [TestMethod]
    [DataRow("Production")]
    [DataRow("Staging")]
    public async Task OutsideDevelopment_HostileAuthenticationConfiguration_CannotOverrideNegotiate(string environmentName)
    {
        using var apiStub = new StubHttpMessageHandler(_ => throw new InvalidOperationException("The API must not be asked."));
        await using var web = new WebFixture(apiStub)
        {
            EnvironmentName = environmentName,
            Settings = new Dictionary<string, string?>
            {
                ["Authentication:DefaultScheme"] = "Development",
                ["Authentication:DefaultAuthenticateScheme"] = "Development",
                ["Authentication:DefaultChallengeScheme"] = "Development",
                ["Authentication:DefaultForbidScheme"] = "Development",
            },
        };
        web.UseKestrel(port: 0);
        using var http = web.CreateClient();

        var authOptions = web.Services.GetRequiredService<IOptions<AuthenticationOptions>>().Value;
        Assert.AreEqual(NegotiateDefaults.AuthenticationScheme, authOptions.DefaultScheme);
        Assert.AreEqual(NegotiateDefaults.AuthenticationScheme, authOptions.DefaultAuthenticateScheme);
        Assert.AreEqual(NegotiateDefaults.AuthenticationScheme, authOptions.DefaultChallengeScheme);
        Assert.AreEqual(NegotiateDefaults.AuthenticationScheme, authOptions.DefaultForbidScheme);

        using var response = await http.GetAsync("/", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains(static h => h.Scheme == NegotiateDefaults.AuthenticationScheme, response.Headers.WwwAuthenticate);
    }

    // Bug caught: disposing the WorkItems component twice throws ObjectDisposedException from its CancellationTokenSource.
    [TestMethod]
    public void WorkItemsComponent_DisposeIsIdempotent()
    {
        var page = new WorkItems();
        try
        {
            page.Dispose();
            page.Dispose();
        }
        finally
        {
            page.Dispose();
        }
    }

    private sealed class WebFixture(StubHttpMessageHandler apiStub) : WebApplicationFactory<Program>
    {
        public string EnvironmentName { get; init; } = "Development";

        public IReadOnlyDictionary<string, string?> Settings { get; init; } = new Dictionary<string, string?>();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(EnvironmentName);
            builder.UseSetting("Api:BaseUrl", "http://localhost:5080");
            foreach (var (key, value) in Settings)
            {
                builder.UseSetting(key, value);
            }

            builder.ConfigureServices(services =>
            {
                services.AddHttpClient(TabularasaClientRegistration.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => apiStub);
            });
        }
    }
}
