import os

from opentelemetry import metrics, trace
from opentelemetry.context import Context
from opentelemetry.exporter.otlp.proto.grpc.metric_exporter import OTLPMetricExporter
from opentelemetry.exporter.otlp.proto.grpc.trace_exporter import OTLPSpanExporter
from opentelemetry.sdk.metrics import MeterProvider
from opentelemetry.sdk.metrics.export import PeriodicExportingMetricReader
from opentelemetry.sdk.resources import Resource
from opentelemetry.sdk.trace import TracerProvider
from opentelemetry.sdk.trace.export import BatchSpanProcessor
from opentelemetry.trace.propagation.tracecontext import TraceContextTextMapPropagator

GEN_AI_SYSTEM = "gen_ai.system"
GEN_AI_REQUEST_MODEL = "gen_ai.request.model"
GEN_AI_USAGE_INPUT_TOKENS = "gen_ai.usage.input_tokens"
GEN_AI_USAGE_OUTPUT_TOKENS = "gen_ai.usage.output_tokens"
GEN_AI_OPERATION_NAME = "gen_ai.operation.name"
AGENT_NAME = "agent.name"
MCP_TOOL_NAME = "mcp.tool.name"
TEMPORAL_WORKFLOW_ID = "temporal.workflow.id"

_propagator = TraceContextTextMapPropagator()


def tracer(name: str = "agent_sdk") -> trace.Tracer:
    return trace.get_tracer(name)


def inject_traceparent(headers: dict[str, str] | None = None) -> dict[str, str]:
    carrier = dict(headers or {})
    _propagator.inject(carrier)
    return carrier


def extract_context(headers: dict[str, str] | None) -> Context:
    carrier = {k.lower(): v for k, v in (headers or {}).items()}
    return _propagator.extract(carrier)


def configure_telemetry(service_name: str) -> None:
    """Wire OTLP gRPC export when OTEL_EXPORTER_OTLP_ENDPOINT is set; otherwise no-op."""
    if not os.environ.get("OTEL_EXPORTER_OTLP_ENDPOINT"):
        return
    resource = Resource.create({"service.name": service_name})
    provider = TracerProvider(resource=resource)
    provider.add_span_processor(BatchSpanProcessor(OTLPSpanExporter()))
    trace.set_tracer_provider(provider)
    metrics.set_meter_provider(
        MeterProvider(
            resource=resource,
            metric_readers=[PeriodicExportingMetricReader(OTLPMetricExporter())],
        )
    )
