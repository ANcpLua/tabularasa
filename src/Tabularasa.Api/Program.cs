using System.Text.Json;
using System.Text.Json.Serialization;
using Tabularasa.Api;
using Tabularasa.Api.Infrastructure;
using Tabularasa.Application;
using Tabularasa.Data;
using Tabularasa.Domain;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddApiErrorHandling();
builder.Services.AddControllers().AddJsonOptions(static json => ConfigureJson(json.JsonSerializerOptions));
// The OpenAPI document reads HTTP JSON options, not controller ones; defaults turn numbers into "integer or string".
builder.Services.ConfigureHttpJsonOptions(static json => ConfigureJson(json.SerializerOptions));
builder.Services.AddOpenApi();

builder.Services.AddApiAuth(builder.Environment);
builder.Services.AddDatabase();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IWorkItemRepository, WorkItemRepository>();
builder.Services.AddSingleton<IWorkItemService, WorkItemService>();

var app = builder.Build();

app.UseRequestLogging();
app.UseApiErrorHandling();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapApiHealthChecks(ApiRoutes.Health);
app.MapOpenApi(ApiRoutes.OpenApi).AllowAnonymous();

// The build starts this program to write the OpenAPI document. It has no database then.
if (!DatabaseSetup.IsOpenApiGeneration())
{
    await app.PrepareDatabaseAsync();
}

await app.RunAsync();

static void ConfigureJson(JsonSerializerOptions options)
{
    options.Converters.Add(new JsonStringEnumConverter());
    options.NumberHandling = JsonNumberHandling.Strict;
}
