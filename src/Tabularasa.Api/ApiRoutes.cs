namespace Tabularasa.Api;

/// <summary>Addresses that belong to no area. An area has its own on its controller.</summary>
public static class ApiRoutes
{
    public const string Health = "/health";
    public const string OpenApi = "/openapi/{documentName}.json";
}
