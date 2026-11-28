# Inventory Aggregation Service

A .NET 8 Minimal API service that fetches paginated inventory records from an upstream REST API, validates dataset completeness and consistency, aggregates available stock by category, and exposes the result via `GET /api/inventory/aggregated`.

## Prerequisites

- [.NET 8.0 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) or newer (`8.0.x` / `10.0.x`)

## Configuration

The upstream base URL and API key are excluded from source control (`appsettings.json`). Configure both via **.NET User Secrets** from the solution root (loaded automatically in the default `Development` environment):

```bash
dotnet user-secrets --project src/InventoryAggregator.Api set "InventoryApi:BaseUrl" "<upstream-base-url>"
dotnet user-secrets --project src/InventoryAggregator.Api set "InventoryApi:ApiKey" "<api-key>"
```

Alternatively, supply them via environment variables:

```bash
export InventoryApi__BaseUrl="<upstream-base-url>"
export InventoryApi__ApiKey="<api-key>"
```

## Running the Application & Tests

Start the service from the solution root:

```bash
dotnet run --project src/InventoryAggregator.Api --urls http://localhost:5080
```

Query the aggregation endpoint:

```bash
curl http://localhost:5080/api/inventory/aggregated
```

Example response:

```json
{
  "categories": [
    {
      "category": "Electronics",
      "totalInventoryValue": 18253.18,
      "availableRecordCount": 25,
      "mostRecentlyUpdated": {
        "id": 1037,
        "name": "Barcode Scanner MK-1037",
        "lastUpdated": "2026-09-23T17:05:00+00:00"
      },
      "items": [
        {
          "id": 1016,
          "name": "Label Printer MK-1016",
          "price": 53.74,
          "quantity": 14,
          "lastUpdated": "2026-09-20T01:10:00+00:00"
        }
      ]
    }
  ]
}
```

Run the test suite:

```bash
dotnet test
```

## Architecture

The solution separates HTTP transport from domain aggregation logic so business rules can be tested in isolation without mocking network plumbing, and upstream resilience policies can evolve independently of domain logic:

```text
├── src/InventoryAggregator.Api/     # Minimal API host, Polly client, aggregation service
└── tests/InventoryAggregator.Tests/ # Unit and integration tests
```

1. **Upstream Client & Resilience (`Program.cs` & `Clients/InventoryApiClient.cs`):**
   - Registered as a typed client via `IHttpClientFactory` with a configured `SocketsHttpHandler` (enabling TLS 1.2 server-initiated renegotiation required by the upstream host) and `Microsoft.Extensions.Http.Resilience` (`AddStandardResilienceHandler` tuned with a 30s per-attempt timeout and 90s total timeout) for exponential backoff with jitter on transient HTTP failures (`5xx`, `408`, `429` honoring `Retry-After`, and network timeouts), while failing fast on non-retryable client/auth errors (`400`, `401`, `403`).
   - Walks through all pages sequentially using `pageSize=25` (the maximum permitted) to discover `totalPages` and minimize round-trips rather than stopping after page 1.
   - Treats `200 OK` responses defensively by verifying page index alignment, checking cross-page `totalPages`/`totalRecords` consistency, rejecting truncated non-final pages, deduplicating identical records by `id`, flagging conflicting duplicate records, and confirming that the final unique record count matches `totalRecords`.
   - Translates all upstream transport, protocol, and data-integrity errors into `UpstreamApiException`, which `Program.cs` maps to a `502 Bad Gateway` `ProblemDetails` response.

2. **Domain Aggregation (`Services/InventoryAggregator.cs`):**
   - Pure, stateless business logic with zero dependency on HTTP or serialization.
   - Filters out `quantity <= 0` items, groups remaining records by category, computes `totalInventoryValue`, counts available records, identifies the `mostRecentlyUpdated` record, and returns the sorted category summary.

## Documented Judgment Calls & Known Limitations

- **Zero-stock categories:** Because records with `quantity <= 0` are excluded before grouping, categories whose items all have zero stock are omitted from the response rather than returned with a `$0.00` total and empty `items` array.
- **Category normalization & sorting:** Category names are trimmed and grouped case-insensitively (`OrdinalIgnoreCase`), preserving the casing of the first encountered record. Output categories are sorted alphabetically by name, and items within each category are sorted ascending by `id`.
- **Timestamp tie-breaking:** If multiple records in a category share the exact same `lastUpdated` timestamp, the record with the higher `id` is selected deterministically for `mostRecentlyUpdated`.
- **Decimal precision:** `totalInventoryValue` uses `decimal` arithmetic (`price * quantity`) rounded to 2 decimal places (`MidpointRounding.AwayFromZero`) to prevent binary floating-point drift.
- **Duplicate IDs across pages:** Identical duplicate records encountered across pagination boundaries are deduplicated and logged as warnings; records sharing an `id` with conflicting field values fail validation with `502 Bad Gateway`.
- **TLS 1.2 renegotiation:** `SocketsHttpHandler` explicitly enables `AllowRenegotiation` on `SslProtocols.Tls12` to accommodate the staging endpoint's SChannel TLS handshake; this constraint can be removed once the upstream host migrates to TLS 1.3 without renegotiation.
- **What I would do differently with more time:**
  - **Bounded concurrent pagination:** Pages `2..N` are currently fetched sequentially to avoid overloading the staging server; with higher upstream rate limits, fetching remaining pages concurrently via `SemaphoreSlim` would reduce end-to-end latency.
  - **Response caching & conditional requests:** All pages are currently fetched and buffered in memory per incoming request. In production, adding short-lived caching (`IMemoryCache` or ASP.NET Core Output Caching) would cut latency and upstream API load.
  - **Observability & OpenAPI documentation:** Adding OpenTelemetry tracing/metrics around upstream page latency and retry counts, along with Swagger/OpenAPI schema generation (`Microsoft.AspNetCore.OpenApi`), would make the service easier to monitor and consume in production.