using Tabularasa.Application;
using Tabularasa.Data;
using Tabularasa.Domain;

namespace Tabularasa.Api;

/// <summary>Registers the services of this area with dependency injection.</summary>
internal static class WorkItemsRegistration
{
    public static IServiceCollection AddWorkItems(this IServiceCollection services)
    {
        services.AddSingleton<IWorkItemRepository, WorkItemRepository>();
        services.AddSingleton<IWorkItemService, WorkItemService>();
        return services;
    }
}
