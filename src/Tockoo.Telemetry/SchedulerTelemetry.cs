using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using Azure.Monitor.OpenTelemetry.Exporter;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace Tockoo.Telemetry;

public static class SchedulerTelemetry
{
    public const string Name = "Tockoo";
    public static readonly ActivitySource Source = new(Name);
    public static readonly Meter Meter = new(Name);

    // Tags stay low-cardinality: run, job and correlation IDs belong on spans and logs only.
    public static readonly Counter<long> RunsStarted = Meter.CreateCounter<long>("scheduler.runs.started");
    public static readonly Counter<long> JobsDispatched = Meter.CreateCounter<long>("scheduler.jobs.dispatched");
    public static readonly Counter<long> JobRetries = Meter.CreateCounter<long>("scheduler.jobs.retries");
    public static readonly Counter<long> AttemptsCompleted = Meter.CreateCounter<long>("scheduler.attempts.completed");
    public static readonly UpDownCounter<long> JobsRunning = Meter.CreateUpDownCounter<long>("scheduler.jobs.running");
    public static readonly Histogram<double> AttemptDuration = Meter.CreateHistogram<double>("scheduler.attempt.duration", "s");
    public static readonly Histogram<double> DispatchLatency = Meter.CreateHistogram<double>("scheduler.dispatch.latency", "s");
    public static readonly Counter<long> LeasesLost = Meter.CreateCounter<long>("scheduler.leases.lost");

    public static string Version { get; } =
        Assembly.GetEntryAssembly()?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0";

    /// <summary>Starts a span under a stored W3C parent, so work done later or on another machine joins the run's trace.</summary>
    public static Activity? Start(string name, string? traceParent, ActivityKind kind = ActivityKind.Internal, string? runId = null, string? jobId = null, int? attempt = null, string? correlationId = null)
    {
        ActivityContext.TryParse(traceParent, null, true, out var parent);
        var a = Source.StartActivity(name, kind, parent);
        // Trace viewers list spans by this name, so say which job it is.
        if (a is not null && jobId is not null) a.DisplayName = $"{name} {jobId}";
        a?.SetTag("run.id", runId).SetTag("job.id", jobId).SetTag("job.attempt", attempt).SetTag("job.correlation_id", correlationId);
        return a;
    }

    /// <summary>Configures exporters from Telemetry:Mode (None, Otlp or AzureMonitor).</summary>
    public static IServiceCollection AddSchedulerTelemetry(this IServiceCollection services, IConfiguration config, string nodeId, string environment)
    {
        var mode = config["Telemetry:Mode"] ?? "None";
        if (mode.Equals("None", StringComparison.OrdinalIgnoreCase)) return services;
        var otel = services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService("scheduler", serviceVersion: Version, serviceInstanceId: $"{Environment.MachineName}:{Environment.ProcessId}")
                .AddAttributes([new("host.name", Environment.MachineName), new("deployment.environment.name", environment), new("scheduler.node.id", nodeId)]))
            .WithTracing(t => t.AddSource(Name).AddAspNetCoreInstrumentation(o =>
            {
                // Dashboard polling and health probes would drown out useful traces.
                o.Filter = c => c.Request.Method != "GET";
            }))
            .WithMetrics(m => m.AddMeter(Name).AddAspNetCoreInstrumentation())
            .WithLogging(null, l => { l.IncludeScopes = true; l.IncludeFormattedMessage = true; });

        if (mode.Equals("Otlp", StringComparison.OrdinalIgnoreCase))
        {
            var protocol = Enum.Parse<OtlpExportProtocol>(config["Telemetry:OtlpProtocol"] ?? nameof(OtlpExportProtocol.HttpProtobuf), true);
            otel.UseOtlpExporter(protocol, new Uri(config["Telemetry:OtlpEndpoint"] ?? "http://localhost:4318"));
        }
        else if (mode.Equals("AzureMonitor", StringComparison.OrdinalIgnoreCase))
        {
            var cs = config["APPLICATIONINSIGHTS_CONNECTION_STRING"] ?? config.GetConnectionString("ApplicationInsights")
                ?? throw new InvalidOperationException("Telemetry:Mode is AzureMonitor but no Application Insights connection string is configured.");
            services.ConfigureOpenTelemetryTracerProvider(b => b.AddAzureMonitorTraceExporter(o => o.ConnectionString = cs));
            services.ConfigureOpenTelemetryMeterProvider(b => b.AddAzureMonitorMetricExporter(o => o.ConnectionString = cs));
            services.ConfigureOpenTelemetryLoggerProvider(b => b.AddAzureMonitorLogExporter(o => o.ConnectionString = cs));
        }
        else throw new InvalidOperationException($"Unknown Telemetry:Mode '{mode}'. Use None, Otlp or AzureMonitor.");
        return services;
    }
}
