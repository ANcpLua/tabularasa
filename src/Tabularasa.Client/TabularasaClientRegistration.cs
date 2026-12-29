using Microsoft.Extensions.DependencyInjection;
using Microsoft.Kiota.Abstractions.Authentication;
using Microsoft.Kiota.Http.HttpClientLibrary;

namespace Tabularasa.Client;

/// <summary>Wires <see cref="TabularasaClient" /> into <see cref="IHttpClientFactory" /> for .NET 8 and .NET 10 apps.</summary>
public static class TabularasaClientRegistration
{
    /// <summary>Name of the HTTP client configured by <see cref="AddTabularasaClient" />.</summary>
    public const string HttpClientName = nameof(TabularasaClient);

    /// <summary>
    /// Registers <see cref="TabularasaClient" /> over <see cref="IHttpClientFactory" /> with Windows integrated
    /// sign-in (<see cref="HttpClientHandler.UseDefaultCredentials" />).
    /// </summary>
    public static IHttpClientBuilder AddTabularasaClient(this IServiceCollection services, Uri baseAddress)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(baseAddress);
        if (!baseAddress.IsAbsoluteUri)
        {
            throw new ArgumentException("The API base address must be an absolute URI.", nameof(baseAddress));
        }

        // Kiota URL templates start with "{+baseurl}/api/...", so a trailing slash would double the slash.
        var baseUrl = baseAddress.AbsoluteUri.TrimEnd('/');

        return services
            .AddHttpClient(HttpClientName, httpClient => httpClient.BaseAddress = baseAddress)
            .ConfigurePrimaryHttpMessageHandler(static () => new HttpClientHandler
            {
                UseDefaultCredentials = true,
            })
            .AddTypedClient(httpClient =>
            {
                // Windows credentials flow through HttpClientHandler, not a Kiota bearer token provider.
                var adapter = new HttpClientRequestAdapter(new AnonymousAuthenticationProvider(), httpClient: httpClient)
                {
                    BaseUrl = baseUrl,
                };
                return new TabularasaClient(adapter);
            });
    }
}
