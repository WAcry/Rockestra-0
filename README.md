# Rockestra

Run the CI-equivalent workflow locally:

```powershell
pwsh -File ./build.ps1 -Configuration Release
```

## Telemetry

Rockestra emits tracing and metrics signals via `System.Diagnostics.ActivitySource` and `System.Diagnostics.Metrics.Meter`.
Core does not depend on the OpenTelemetry SDK packages (pay-for-play via listeners).

### Minimal OpenTelemetry wiring (Generic Host / ASP.NET Core)

```csharp
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Rockestra.Core;

builder.Services.AddOpenTelemetry()
    .WithTracing(tracing => tracing
        .AddSource(RockestraTelemetry.ActivitySourceName)
        .AddConsoleExporter())
    .WithMetrics(metrics => metrics
        .AddMeter(RockestraTelemetry.MeterName)
        .AddConsoleExporter());
```
