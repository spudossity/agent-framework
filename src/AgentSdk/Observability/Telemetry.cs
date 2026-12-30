using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Temporalio.Extensions.OpenTelemetry;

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

    public static ActivitySource Source { get; } = new(SourceName);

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
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation());

        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")))
        {
            builder.WithTracing(tracing => tracing.AddOtlpExporter())
                .WithMetrics(metrics => metrics.AddOtlpExporter());
        }
        return services;
    }
}
