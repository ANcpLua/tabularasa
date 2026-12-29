using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Kiota.Abstractions.Authentication;
using Microsoft.Kiota.Http.HttpClientLibrary;
using Tabularasa.Client;

namespace Tabularasa.Api.Tests;

/// <summary>The whole API in this process, over a database of its own in a temporary file.</summary>
public sealed class ApiFixture : WebApplicationFactory<Program>
{
    private readonly string _database = Path.Combine(Path.GetTempPath(), $"tabularasa-api-{Guid.NewGuid():N}.sqlite");

    public string EnvironmentName { get; init; } = "Development";

    public TabularasaClient CreateApiClient() =>
        new(new HttpClientRequestAdapter(new AnonymousAuthenticationProvider(), httpClient: CreateClient()));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(EnvironmentName);
        builder.UseSetting("Database:Dialect", "Sqlite");
        builder.UseSetting("Database:ConnectionString", $"Data Source={_database};Pooling=False");
        builder.UseSetting("Database:MigrateAtStart", "true");
        builder.UseSetting("Database:SeedAtStart", "false");
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        File.Delete(_database);
    }
}
