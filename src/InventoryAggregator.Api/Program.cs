using System.Net.Security;
using System.Security.Authentication;
using InventoryAggregator.Api.Clients;
using InventoryAggregator.Api.Configuration;
using InventoryAggregator.Api.Services;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<InventoryApiOptions>(
    builder.Configuration.GetSection(InventoryApiOptions.SectionName));

builder.Services.AddSingleton<IInventoryAggregator, InventoryAggregator.Api.Services.InventoryAggregator>();

builder.Services.AddHttpClient<IInventoryApiClient, InventoryApiClient>((sp, client) =>
    {
        var options = sp.GetRequiredService<IOptions<InventoryApiOptions>>().Value;
        client.BaseAddress = new Uri(options.BaseUrl);
        client.DefaultRequestHeaders.Add("X-Api-Key", options.ApiKey);
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        SslOptions = new SslClientAuthenticationOptions
        {
            AllowRenegotiation = true,
            EnabledSslProtocols = SslProtocols.Tls12
        }
    })
    .AddStandardResilienceHandler(options =>
    {
        options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(30);
        options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(90);
        options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(60);
    });

var app = builder.Build();

app.MapGet("/api/inventory/aggregated", async (
    IInventoryApiClient apiClient,
    IInventoryAggregator aggregator,
    ILogger<Program> logger,
    CancellationToken ct) =>
{
    try
    {
        var records = await apiClient.GetAllRecordsAsync(ct);
        var result = aggregator.Aggregate(records);
        return Results.Ok(result);
    }
    catch (UpstreamApiException ex)
    {
        logger.LogError(ex, "Failed to aggregate inventory due to upstream API issue.");
        return Results.Problem(
            title: "Upstream Inventory API Error",
            detail: ex.Message,
            statusCode: StatusCodes.Status502BadGateway);
    }
});

app.Run();

public partial class Program { }