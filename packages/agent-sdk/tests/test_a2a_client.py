import json

import httpx
import pytest
from agent_sdk.a2a_client import A2AClient, A2AError
from agent_sdk.server import create_app
from conftest import TASK_ID, make_request
from fakes import FakeBackend
from opentelemetry import trace
from opentelemetry.sdk.trace.export.in_memory_span_exporter import InMemorySpanExporter
from test_server import CARD

URL = "http://specialist.specialist-dev.svc:8080"


@pytest.fixture
def backend() -> FakeBackend:
    return FakeBackend()


@pytest.fixture
def client(backend: FakeBackend) -> A2AClient:
    app = create_app(CARD, backend)
    return A2AClient(httpx.AsyncClient(transport=httpx.ASGITransport(app=app)))


async def test_round_trip_send_get_cancel(client: A2AClient, backend: FakeBackend) -> None:
    assert await client.get_card(URL) == CARD
    sent = await client.send_task(URL, make_request())
    assert sent.task_id == TASK_ID and sent.status == "running"
    await client.send_task(URL, make_request())
    assert backend.starts == 1
    assert (await client.get_task(URL, TASK_ID)).status == "running"
    assert (await client.cancel_task(URL, TASK_ID)).status == "canceled"


async def test_client_propagates_traceparent_header_and_body(
    spans: InMemorySpanExporter,
) -> None:
    seen: list[httpx.Request] = []
    backend = FakeBackend()
    app = create_app(CARD, backend)

    async def spy(request: httpx.Request) -> httpx.Response:
        seen.append(request)
        return await httpx.ASGITransport(app=app).handle_async_request(request)

    client = A2AClient(httpx.AsyncClient(transport=httpx.MockTransport(spy)))
    with trace.get_tracer("t").start_as_current_span("parent"):
        await client.get_card(URL)
        await client.send_task(URL, make_request())
        trace_id = format(trace.get_current_span().get_span_context().trace_id, "032x")
    assert len(seen) == 2
    for req in seen:
        assert req.headers["traceparent"].split("-")[1] == trace_id

    assert json.loads(seen[1].content)["params"]["traceparent"].split("-")[1] == trace_id


async def test_client_raises_on_jsonrpc_error(client: A2AClient) -> None:
    from uuid import uuid4

    with pytest.raises(A2AError) as err:
        await client.get_task(URL, uuid4())
    assert err.value.code == -32001
