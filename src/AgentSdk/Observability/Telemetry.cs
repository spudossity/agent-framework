using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Temporalio.Client;
using Temporalio.Extensions.DiagnosticSource;
using Temporalio.Extensions.OpenTelemetry;
using Temporalio.Runtime;

namespace AgentSdk.Observability;

public static class Telemetry
{
    public const string SourceName = "spudossity.agent_sdk";

    public const string GenAiSystem = "gen_ai.system";
    public const string GenAiRequestModel = "gen_ai.request.model";
    public const string GenAiUsageInputTokens = "gen_ai.usage.input_tokens";
    public const string GenAiUsageOutputTokens = "gen_ai.usage.output_tokens";
    public const string GenAiOperationName = "gen_ai.operation.name";
    public const string AgentName = "agent.name";
    public const string McpToolName = "mcp.tool.name";
    public const string TemporalWorkflowId = "temporal.workflow.id";
    public const string ApprovalRequired = "agent.approval.required";
    public const string ApprovalDecision = "agent.approval.decision";
    public const string ApprovalCallId = "agent.approval.call_id";
    public const string ApprovalApprover = "agent.approval.approver";
    public const string K8sNamespaceName = "k8s.namespace.name";
    public const string PeerSource = "agent.peer.source";

    /// <summary>Meter carrying the Temporal SDK metrics (temporal_workflow_completed, temporal_workflow_failed, ...).</summary>
    public const string TemporalMeterName = "Temporalio";

    public static ActivitySource Source { get; } = new(SourceName);

    private static readonly Lazy<TemporalRuntime> SharedTemporalRuntime = new(() => CreateTemporalRuntime());

    /// <summary>Process-wide Temporal runtime whose SDK metrics are published on <see cref="TemporalMeterName"/>.</summary>
    public static TemporalRuntime TemporalRuntime => SharedTemporalRuntime.Value;

    /// <summary>
    /// Creates a Temporal runtime that bridges SDK metrics into System.Diagnostics.Metrics with the standard
    /// SDK names (prefix <c>temporal_</c>). Defaults to the <see cref="TemporalMeterName"/> meter.
    /// </summary>
    public static TemporalRuntime CreateTemporalRuntime(Meter? meter = null) =>
        new(new TemporalRuntimeOptions
        {
            Telemetry = new TelemetryOptions
            {
                Metrics = new MetricsOptions
                {
                    CustomMetricMeter = new CustomMetricMeter(meter ?? new Meter(TemporalMeterName)),
                },
            },
        });

    public static string? CurrentTraceparent()
    {
        var activity = Activity.Current;
        return activity is { IdFormat: ActivityIdFormat.W3C } ? activity.Id : null;
    }

    public static void Inject(HttpRequestMessage request)
    {
        if (CurrentTraceparent() is { } traceparent && !request.Headers.Contains("traceparent"))
        {
            request.Headers.TryAddWithoutValidation("traceparent", traceparent);
        }
    }

    public static Activity? StartFromHeaders(string name, IEnumerable<KeyValuePair<string, string>> headers, ActivityKind kind = ActivityKind.Server)
    {
        foreach (var (key, value) in headers)
        {
            if (string.Equals(key, "traceparent", StringComparison.OrdinalIgnoreCase)
                && ActivityContext.TryParse(value, null, out var parent))
            {
                return Source.StartActivity(name, kind, parent);
            }
        }
        return Source.StartActivity(name, kind);
    }

    /// <summary>
    /// Shared Temporal connection settings. HTTP/2 PINGs every 30s keep idle long-poll connections alive
    /// across hops that drop idle connections after ~5 minutes.
    /// </summary>
    public static void ConfigureTemporalConnection(TemporalClientConnectOptions options)
    {
        options.Runtime = TemporalRuntime;
        options.KeepAlive = new KeepAliveOptions
        {
            Interval = TimeSpan.FromSeconds(30),
            Timeout = TimeSpan.FromSeconds(15),
        };
    }

    public static IServiceCollection AddAgentTelemetry(this IServiceCollection services, string serviceName)
    {
        var builder = services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithTracing(tracing => tracing
                .AddSource(SourceName)
                .AddSource(TracingInterceptor.ClientSource.Name)
                .AddSource(TracingInterceptor.WorkflowsSource.Name)
                .AddSource(TracingInterceptor.ActivitiesSource.Name)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation())
            .WithMetrics(metrics => metrics
                .AddMeter(SourceName)
                .AddMeter(TemporalMeterName)
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation());

        // Every Temporal client (and every worker built from it) shares the metrics-bridged runtime.
        services.Configure<TemporalClientConnectOptions>(ConfigureTemporalConnection);

        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")))
        {
            builder.WithTracing(tracing => tracing.AddOtlpExporter())
                .WithMetrics(metrics => metrics.AddOtlpExporter());
        }
        return services;
    }
}
