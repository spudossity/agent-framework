from pathlib import Path

import httpx
import pytest
from agent_sdk.mcp import McpClient
from test_mcp import POLICY

SEEN: list[httpx.Request] = []


def handler(request: httpx.Request) -> httpx.Response:
    SEEN.append(request)
    return httpx.Response(200, json={"jsonrpc": "2.0", "id": 1, "result": {"content": []}})


def make(**kwargs: object) -> McpClient:
    http = httpx.AsyncClient(transport=httpx.MockTransport(handler))
    return McpClient({"search": "http://search.svc/mcp"}, POLICY, "orchestrator", http, **kwargs)  # type: ignore[arg-type]


@pytest.fixture(autouse=True)
def _clear() -> None:
    SEEN.clear()


async def test_token_provider_sends_bearer_on_call_and_list() -> None:
    client = make(token_provider=lambda: "sa-jwt")
    await client.call_tool("search/query", {})
    await client.list_tools("search")
    assert [r.headers.get("authorization") for r in SEEN] == ["Bearer sa-jwt"] * 2


async def test_token_provider_is_called_per_request() -> None:
    tokens = iter(["first", "second"])
    client = make(token_provider=lambda: next(tokens))
    await client.call_tool("search/query", {})
    await client.call_tool("search/query", {})
    assert [r.headers.get("authorization") for r in SEEN] == ["Bearer first", "Bearer second"]


async def test_token_path_reads_rotated_file(tmp_path: Path) -> None:
    path = tmp_path / "token"
    path.write_text("old\n")
    client = make(token_path=path)
    await client.call_tool("search/query", {})
    path.write_text("new\n")
    await client.call_tool("search/query", {})
    assert [r.headers.get("authorization") for r in SEEN] == ["Bearer old", "Bearer new"]


@pytest.mark.parametrize(
    "kwargs", [{}, {"token_provider": lambda: None}, {"token_provider": lambda: ""}]
)
async def test_no_authorization_without_token(kwargs: dict[str, object]) -> None:
    await make(**kwargs).call_tool("search/query", {})
    assert "authorization" not in SEEN[0].headers
