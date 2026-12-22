from typing import Any
from uuid import uuid4

import httpx
import pytest
from agent_sdk.contracts import AgentCard, AgentExtensions
from agent_sdk.server import create_app
from conftest import TASK_ID, make_request
from fakes import FakeBackend
from opentelemetry.sdk.trace.export.in_memory_span_exporter import InMemorySpanExporter

CARD = AgentCard(
    name="specialist",
    url="http://specialist.specialist-dev.svc:8080",
    version="0.1.0",
    extensions=AgentExtensions(task_queue="agent.specialist"),
)


@pytest.fixture
def backend() -> FakeBackend:
    return FakeBackend()


@pytest.fixture
def http(backend: FakeBackend) -> httpx.AsyncClient:
    app = create_app(CARD, backend)
    return httpx.AsyncClient(transport=httpx.ASGITransport(app=app), base_url="http://agent")


async def rpc(http: httpx.AsyncClient, method: str, params: dict[str, object]) -> dict[str, Any]:
    r = await http.post(
        "/a2a", json={"jsonrpc": "2.0", "id": 1, "method": method, "params": params}
    )
    assert r.status_code == 200
    body: dict[str, Any] = r.json()
    return body


async def test_agent_card_and_probes(http: httpx.AsyncClient) -> None:
    card = await http.get("/.well-known/agent-card.json")
    assert card.status_code == 200
    assert AgentCard.model_validate(card.json()) == CARD
    assert (await http.get("/healthz")).status_code == 200
    assert (await http.get("/readyz")).status_code == 200


async def test_readyz_503_when_backend_down(backend: FakeBackend) -> None:
    async def down() -> bool:
        return False

    app = create_app(CARD, backend, ready=down)
    async with httpx.AsyncClient(
        transport=httpx.ASGITransport(app=app), base_url="http://agent"
    ) as http:
        assert (await http.get("/readyz")).status_code == 503


async def test_send_is_idempotent_on_task_id(http: httpx.AsyncClient, backend: FakeBackend) -> None:
    params = make_request().model_dump(mode="json")
    first = await rpc(http, "tasks/send", params)
    second = await rpc(http, "tasks/send", params)
    assert first["result"]["task_id"] == str(TASK_ID)
    assert first["result"]["status"] == second["result"]["status"] == "running"
    assert backend.starts == 1

    got = await rpc(http, "tasks/get", {"task_id": str(TASK_ID)})
    assert got["result"]["status"] == "running"

    canceled = await rpc(http, "tasks/cancel", {"task_id": str(TASK_ID)})
    assert canceled["result"]["status"] == "canceled"
    assert (await rpc(http, "tasks/get", {"task_id": str(TASK_ID)}))["result"][
        "status"
    ] == "canceled"


async def test_unknown_task_and_bad_requests(http: httpx.AsyncClient) -> None:
    missing = str(uuid4())
    assert (await rpc(http, "tasks/get", {"task_id": missing}))["error"]["code"] == -32001
    assert (await rpc(http, "tasks/cancel", {"task_id": missing}))["error"]["code"] == -32001
    assert (await rpc(http, "tasks/get", {"task_id": "nope"}))["error"]["code"] == -32602
    assert (await rpc(http, "tasks/send", {"task_id": "x"}))["error"]["code"] == -32602
    assert (await rpc(http, "tasks/subscribe", {}))["error"]["code"] == -32601
    bad = await http.post("/a2a", content=b"{", headers={"content-type": "application/json"})
    assert bad.json()["error"]["code"] == -32700


async def test_unknown_method_creates_no_span(
    http: httpx.AsyncClient, spans: InMemorySpanExporter
) -> None:
    for method in ["tasks/subscribe", "x" * 500, None, 7]:
        body = await rpc(http, method, {})  # type: ignore[arg-type]
        assert body["error"]["code"] == -32601
    assert spans.get_finished_spans() == ()


async def test_known_method_creates_named_span(
    http: httpx.AsyncClient, spans: InMemorySpanExporter
) -> None:
    await rpc(http, "tasks/get", {"task_id": str(TASK_ID)})
    assert [s.name for s in spans.get_finished_spans()] == ["a2a tasks/get"]
