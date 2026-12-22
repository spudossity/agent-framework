import json

import httpx
import pytest
from agent_sdk.contracts import AgentToolRules, ToolPolicy
from agent_sdk.mcp import McpClient, ToolNotAllowedError
from opentelemetry import trace
from opentelemetry.sdk.trace.export.in_memory_span_exporter import InMemorySpanExporter

POLICY = ToolPolicy(
    agents={"orchestrator": AgentToolRules(allow_tools=["search/query"], require_approval=[])}
)


def client_with(handler: httpx.MockTransport | object) -> McpClient:
    http = httpx.AsyncClient(transport=httpx.MockTransport(handler))  # type: ignore[arg-type]
    return McpClient({"search": "http://search.svc/mcp"}, POLICY, "orchestrator", http)


async def test_call_tool_propagates_traceparent(spans: InMemorySpanExporter) -> None:
    seen: list[httpx.Request] = []

    def handler(request: httpx.Request) -> httpx.Response:
        seen.append(request)
        return httpx.Response(
            200, json={"jsonrpc": "2.0", "id": 1, "result": {"content": [{"text": "ok"}]}}
        )

    with trace.get_tracer("t").start_as_current_span("parent"):
        result = await client_with(handler).call_tool("search/query", {"q": "x"})

    body = json.loads(seen[0].content)
    assert body["method"] == "tools/call"
    assert body["params"]["name"] == "query"
    header_tp = seen[0].headers["traceparent"]
    assert body["params"]["_meta"]["traceparent"] == header_tp
    assert result.content == [{"text": "ok"}] and not result.is_error

    call_span = next(s for s in spans.get_finished_spans() if s.name == "mcp.tools/call")
    attrs = dict(call_span.attributes or {})
    assert attrs["mcp.tool.name"] == "search/query"
    assert attrs["agent.name"] == "orchestrator"
    assert format(call_span.context.trace_id, "032x") == header_tp.split("-")[1]


async def test_sse_response_decoded() -> None:
    def handler(_: httpx.Request) -> httpx.Response:
        payload = json.dumps(
            {"jsonrpc": "2.0", "id": 1, "result": {"content": [], "isError": True}}
        )
        return httpx.Response(
            200,
            text=f"event: message\ndata: {payload}\n\n",
            headers={"content-type": "text/event-stream"},
        )

    result = await client_with(handler).call_tool("search/query", {})
    assert result.is_error


@pytest.mark.parametrize("tool", ["search/delete", "other/query"])
async def test_policy_rejects_before_network(tool: str) -> None:
    def handler(_: httpx.Request) -> httpx.Response:
        raise AssertionError("network must not be reached")

    with pytest.raises(ToolNotAllowedError):
        await client_with(handler).call_tool(tool, {})


async def test_list_tools_filters_by_policy() -> None:
    def handler(_: httpx.Request) -> httpx.Response:
        tools = [{"name": "query"}, {"name": "delete"}]
        return httpx.Response(200, json={"jsonrpc": "2.0", "id": 1, "result": {"tools": tools}})

    assert await client_with(handler).list_tools("search") == [{"name": "query"}]
