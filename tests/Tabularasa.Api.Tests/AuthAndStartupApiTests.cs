using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Tabularasa.Contracts;

namespace Tabularasa.Api.Tests;

[TestClass]
public sealed class AuthAndStartupApiTests
{
    public TestContext TestContext { get; set; } = null!;

    /// <summary>Catches the description of the whole API being open to everybody who reaches the server.</summary>
    [TestMethod]
    public async Task OpenApi_OutsideDevelopment_NeedsASignIn()
    {
        await using var api = new ApiFixture { EnvironmentName = "Production" };
        api.UseKestrel(port: 0); // Windows sign-in needs a real connection, which the in-memory server has not.
        using var http = api.CreateClient();

        using var response = await http.GetAsync("/openapi/v1.json", TestContext.CancellationToken);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>Catches missing [Authorize(Policy = AuthPolicies.Delete)] on WorkItemsController.Delete.</summary>
    [TestMethod]
    public async Task Delete_WithoutAdministratorRole_Returns403ProblemDetailsAndKeepsItem()
    {
        await using var api = new ApiFixture
        {
            ConfigureTestServices = static services => services.UseTestUser("reader"),
        };
        using var http = api.CreateClient();

        using var createdResponse = await http.PostAsJsonAsync(
            "/api/work-items",
            new CreateWorkItemRequest("US-403", "Protected item"),
            TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.Created, createdResponse.StatusCode);
        var created = await createdResponse.Content.ReadFromJsonAsync<WorkItemDto>(
            ProblemAssert.ApiJson, TestContext.CancellationToken);
        Assert.IsNotNull(created);

        using var deleteResponse = await http.DeleteAsync(
            $"/api/work-items/{created.Id}", TestContext.CancellationToken);
        using var problem = (await ProblemAssert.ReadProblemAsync(
            deleteResponse, HttpStatusCode.Forbidden, TestContext.CancellationToken)).Json;

        using var getResponse = await http.GetAsync(
            $"/api/work-items/{created.Id}", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, getResponse.StatusCode);
    }

    /// <summary>Catches Development auth accidentally becoming reachable outside Development via configuration.</summary>
    [TestMethod]
    [DataRow("Production")]
    [DataRow("Staging")]
    public async Task DevelopmentAuth_CannotBeEnabledOutsideDevelopment_EvenViaConfiguration(string environmentName)
    {
        await using var api = new ApiFixture
        {
            EnvironmentName = environmentName,
            Settings = new Dictionary<string, string?>
            {
                ["Authentication:DefaultScheme"] = "Development",
                ["Authentication:DefaultAuthenticateScheme"] = "Development",
                ["Authentication:DefaultChallengeScheme"] = "Development",
                ["Authentication:DefaultForbidScheme"] = "Development",
                ["Authentication:Schemes:Development:Enabled"] = "true",
                ["DevelopmentAuthentication:Enabled"] = "true",
            },
        };
        api.UseKestrel(port: 0);
        using var http = api.CreateClient();

        var schemes = api.Services.GetRequiredService<IAuthenticationSchemeProvider>();
        Assert.IsNull(await schemes.GetSchemeAsync("Development"));

        using var response = await http.GetAsync("/api/work-items", TestContext.CancellationToken);
        using var problem = (await ProblemAssert.ReadProblemAsync(
            response, HttpStatusCode.Unauthorized, TestContext.CancellationToken)).Json;
    }

    /// <summary>Catches missing startup validation when Database:ConnectionString is empty and MigrateAtStart is false.</summary>
    [TestMethod]
    public async Task Startup_FailsFast_WhenConnectionStringIsMissing()
    {
        await using var api = new ApiFixture
        {
            EnvironmentName = "Production",
            Settings = new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = "",
                ["Database:MigrateAtStart"] = "false",
            },
        };

        var ex = Assert.ThrowsExactly<OptionsValidationException>(() => _ = api.CreateClient());
        Assert.Contains("Database:ConnectionString", ex.Message, StringComparison.Ordinal);
        Assert.Contains("user-secrets", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Database__ConnectionString", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Catches invalid Database:Dialect crashing lazily or without listing allowed values and config location.</summary>
    [TestMethod]
    public async Task Startup_FailsFast_WhenDialectIsUnsupported()
    {
        await using var api = new ApiFixture
        {
            Settings = new Dictionary<string, string?>
            {
                ["Database:Dialect"] = "Oracle",
                ["Database:MigrateAtStart"] = "false",
            },
        };

        var ex = Assert.ThrowsExactly<OptionsValidationException>(() => _ = api.CreateClient());
        Assert.Contains("Database:Dialect", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Oracle", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Sqlite", ex.Message, StringComparison.Ordinal);
        Assert.Contains("SqlServer", ex.Message, StringComparison.Ordinal);
        Assert.Contains("PostgreSql", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Catches malformed connection strings passing startup or echoing secret text in the error message.</summary>
    [TestMethod]
    public async Task Startup_FailsFast_WhenConnectionStringSyntaxIsInvalid_WithoutEchoingValue()
    {
        const string badSecret = "not-a-valid-connection-string-SecretValue42";
        await using var api = new ApiFixture
        {
            Settings = new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = badSecret,
                ["Database:MigrateAtStart"] = "false",
            },
        };

        var ex = Assert.ThrowsExactly<OptionsValidationException>(() => _ = api.CreateClient());
        Assert.Contains("Database:ConnectionString", ex.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SecretValue42", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Catches synthetic seed scripts being accidentally allowed outside Development.</summary>
    [TestMethod]
    public async Task Startup_FailsFast_WhenSeedAtStartIsEnabledOutsideDevelopment()
    {
        await using var api = new ApiFixture
        {
            EnvironmentName = "Production",
            Settings = new Dictionary<string, string?>
            {
                ["Database:MigrateAtStart"] = "true",
                ["Database:SeedAtStart"] = "true",
            },
        };

        var ex = Assert.ThrowsExactly<OptionsValidationException>(() => _ = api.CreateClient());
        Assert.Contains("Database:SeedAtStart", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Production", ex.Message, StringComparison.Ordinal);
    }

    /// <summary>Catches /health failing to report healthy DB or leaking database details in the 200 payload.</summary>
    [TestMethod]
    public async Task Health_Returns200WithoutInternalDetails_WhenDatabaseResponds()
    {
        await using var api = new ApiFixture();
        using var http = api.CreateClient();

        using var response = await http.GetAsync("/health", TestContext.CancellationToken);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync(TestContext.CancellationToken);
        using var json = JsonDocument.Parse(body);
        Assert.AreEqual("Healthy", json.RootElement.GetProperty("status").GetString());
        Assert.DoesNotContain("Sqlite", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Data Source", body, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Catches /health ignoring database outages or leaking SQLite paths/errors on 503.</summary>
    [TestMethod]
    public async Task Health_Returns503ProblemDetailsWithoutDetails_WhenDatabaseIsUnreachable()
    {
        await using var api = new ApiFixture
        {
            Settings = new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = "Data Source=/nonexistent/dir/secret-db-name.sqlite;Mode=ReadOnly",
                ["Database:MigrateAtStart"] = "false",
            },
        };
        using var http = api.CreateClient();

        using var response = await http.GetAsync("/health", TestContext.CancellationToken);
        var (json, body) = await ProblemAssert.ReadProblemAsync(
            response, HttpStatusCode.ServiceUnavailable, TestContext.CancellationToken);
        json.Dispose();

        Assert.DoesNotContain("secret-db-name", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Sqlite", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("SELECT 1", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Data Source", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("unable to open", body, StringComparison.OrdinalIgnoreCase);
    }
}
