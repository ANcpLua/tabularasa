using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Kiota.Abstractions.Authentication;
using Microsoft.Kiota.Http.HttpClientLibrary;
using Tabularasa.Client;

namespace Tabularasa.Api.Tests;

/// <summary>The whole API in this process, over a database of its own in a temporary file.</summary>
public sealed class ApiFixture : WebApplicationFactory<Program>
{
    private readonly string _database = Path.Combine(Path.GetTempPath(), $"tabularasa-api-{Guid.NewGuid():N}.sqlite");

    public string EnvironmentName { get; init; } = "Development";

    public IReadOnlyDictionary<string, string?> Settings { get; init; } = new Dictionary<string, string?>();

    public Action<IServiceCollection>? ConfigureTestServices { get; init; }

    public LogCollector? Logs { get; init; }

    public TabularasaClient CreateApiClient() =>
        new(new HttpClientRequestAdapter(new AnonymousAuthenticationProvider(), httpClient: CreateClient()));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(EnvironmentName);
        builder.UseSetting("Database:Dialect", "Sqlite");
        builder.UseSetting("Database:ConnectionString", $"Data Source={_database};Pooling=False");
        builder.UseSetting("Database:MigrateAtStart", "true");
        builder.UseSetting("Database:SeedAtStart", "false");

        foreach (var (key, value) in Settings)
        {
            builder.UseSetting(key, value);
        }

        if (Logs is not null)
        {
            builder.ConfigureLogging(logging =>
            {
                logging.SetMinimumLevel(LogLevel.Trace);
                logging.AddProvider(Logs);
            });
        }

        if (ConfigureTestServices is not null)
        {
            builder.ConfigureTestServices(ConfigureTestServices);
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync().ConfigureAwait(false);
        DeleteDatabaseFile();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        DeleteDatabaseFile();
    }

    private void DeleteDatabaseFile()
    {
        if (File.Exists(_database))
        {
            File.Delete(_database);
        }
    }
}
