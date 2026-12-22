from collections.abc import Iterator
from uuid import UUID

import pytest
from agent_sdk.contracts import AgentTaskRequest, TaskBudget
from opentelemetry import trace
from opentelemetry.sdk.trace import TracerProvider
from opentelemetry.sdk.trace.export import SimpleSpanProcessor
from opentelemetry.sdk.trace.export.in_memory_span_exporter import InMemorySpanExporter

TASK_ID = UUID("11111111-1111-1111-1111-111111111111")


@pytest.fixture(scope="session")
def span_exporter() -> InMemorySpanExporter:
    exporter = InMemorySpanExporter()
    provider = TracerProvider()
    provider.add_span_processor(SimpleSpanProcessor(exporter))
    trace.set_tracer_provider(provider)
    return exporter


@pytest.fixture
def spans(span_exporter: InMemorySpanExporter) -> Iterator[InMemorySpanExporter]:
    span_exporter.clear()
    yield span_exporter
    span_exporter.clear()


def make_request(
    task_id: UUID = TASK_ID, max_turns: int = 5, max_tokens: int = 1000
) -> AgentTaskRequest:
    return AgentTaskRequest(
        task_id=task_id,
        caller_agent="orchestrator",
        skill_id="answer",
        input={"q": "hello"},
        budget=TaskBudget(max_tokens=max_tokens, max_turns=max_turns),
    )
