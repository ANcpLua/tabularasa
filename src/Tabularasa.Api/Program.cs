using System.Reflection;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Tabularasa.Api;
using Tabularasa.Api.Infrastructure;
using Tabularasa.Application;
using Tabularasa.Data;
using Tabularasa.Domain;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddProblemDetails();
builder.Services.AddControllers().AddJsonOptions(static json =>
{
    json.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
    json.JsonSerializerOptions.NumberHandling = JsonNumberHandling.Strict;
});

// The OpenAPI document reads these options and not those of the controllers. With the defaults it describes every number
// as "integer or string", and the generated client gets no usable int.
builder.Services.ConfigureHttpJsonOptions(static json =>
{
    json.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    json.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
});
builder.Services.AddOpenApi();

if (builder.Environment.IsDevelopment())
{
    builder.Services.AddAuthentication(DevelopmentAuthentication.SchemeName)
        .AddScheme<AuthenticationSchemeOptions, DevelopmentAuthentication>(DevelopmentAuthentication.SchemeName, null);
}
else
{
    builder.Services.AddAuthentication(NegotiateDefaults.AuthenticationScheme).AddNegotiate();
}

// Nothing answers without a sign-in unless it says so with [AllowAnonymous].
builder.Services.AddAuthorizationBuilder()
    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
builder.Services.AddHealthChecks();

builder.Services.AddDatabase(builder.Configuration);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IWorkItemRepository, WorkItemRepository>();
builder.Services.AddSingleton<IWorkItemService, WorkItemService>();

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapHealthChecks(ApiRoutes.Health).AllowAnonymous();
app.MapOpenApi(ApiRoutes.OpenApi).AllowAnonymous();

// The build starts this program to write the OpenAPI document. It has no database then.
if (Assembly.GetEntryAssembly()?.GetName().Name != "GetDocument.Insider")
{
    await app.PrepareDatabaseAsync();
}

await app.RunAsync();
