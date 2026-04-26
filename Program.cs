using Azure.Identity;
using func_project;
using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

var builder = FunctionsApplication.CreateBuilder(args);

builder.ConfigureFunctionsWebApplication();

// Azure App Configuration — private endpoint, read via managed identity.
// Keys like "source:<id>:search_index" are surfaced through IConfiguration.
var appConfigEndpoint = builder.Configuration["AZURE_APPCONFIG_ENDPOINT"];
if (!string.IsNullOrEmpty(appConfigEndpoint))
{
    builder.Configuration.AddAzureAppConfiguration(options =>
    {
        options.Connect(new Uri(appConfigEndpoint), new DefaultAzureCredential())
               .Select("*")
               .ConfigureRefresh(r => r.Register("_sentinel", refreshAll: true)
                                        .SetRefreshInterval(TimeSpan.FromSeconds(30)));
    });
}

builder.Services
    .AddSingleton<UserContextService>()
    .AddHttpClient()
    .AddApplicationInsightsTelemetryWorkerService()
    .ConfigureFunctionsApplicationInsights();

builder.Build().Run();
