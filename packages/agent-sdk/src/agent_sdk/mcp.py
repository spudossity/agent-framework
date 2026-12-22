from collections.abc import Callable
from pathlib import Path
from typing import Any

import httpx
from opentelemetry.trace import SpanKind

from agent_sdk import telemetry as tel
from agent_sdk.contracts import JsonObject, ToolPolicy, ToolResult


class ToolNotAllowedError(PermissionError):
    def __init__(self, agent: str, tool: str) -> None:
        super().__init__(f"agent {agent!r} is not allowed to call tool {tool!r}")
        self.agent = agent
        self.tool = tool


class ToolApprovalRequiredError(PermissionError):
    def __init__(self, agent: str, tool: str) -> None:
        super().__init__(f"agent {agent!r} needs approval to call tool {tool!r}")
        self.agent = agent
        self.tool = tool


class McpError(RuntimeError):
    pass


class McpClient:
    """MCP Streamable HTTP client enforcing ToolPolicy at the call boundary."""

    def __init__(
        self,
        servers: dict[str, str],
        policy: ToolPolicy,
        agent: str,
        http: httpx.AsyncClient | None = None,
        timeout_s: float = 30.0,
        token_provider: Callable[[], str | None] | None = None,
        token_path: Path | None = None,
    ) -> None:
        self._servers = servers
        self._policy = policy
        self._agent = agent
        self._http = http or httpx.AsyncClient(timeout=timeout_s)
        self._token_provider = token_provider
        self._token_path = token_path
        self._next_id = 0

    def _token(self) -> str | None:
        if self._token_provider is not None:
            return self._token_provider() or None
        if self._token_path is not None:
            return self._token_path.read_text().strip() or None
        return None

    def _headers(self) -> dict[str, str]:
        headers = {
            "Accept": "application/json, text/event-stream",
            "Content-Type": "application/json",
        }
        token = self._token()
        if token:
            headers["Authorization"] = f"Bearer {token}"
        return headers

    def _server_url(self, tool: str) -> str:
        server = tool.split("/", 1)[0]
        try:
            return self._servers[server]
        except KeyError:
            raise McpError(f"no MCP server configured for {server!r}") from None

    async def _rpc(self, url: str, method: str, params: JsonObject) -> JsonObject:
        self._next_id += 1
        response = await self._http.post(
            url,
            json={"jsonrpc": "2.0", "id": self._next_id, "method": method, "params": params},
            headers=tel.inject_traceparent(self._headers()),
        )
        response.raise_for_status()
        payload: JsonObject = _decode(response)
        if "error" in payload:
            raise McpError(str(payload["error"]))
        result: JsonObject = payload.get("result") or {}
        return result

    async def list_tools(self, server: str) -> list[JsonObject]:
        result = await self._rpc(self._server_url(server + "/"), "tools/list", {})
        tools: list[JsonObject] = result.get("tools") or []
        return [
            t for t in tools if self._policy.is_allowed(self._agent, f"{server}/{t.get('name')}")
        ]

    async def call_tool(self, tool: str, arguments: JsonObject) -> ToolResult:
        if not self._policy.is_allowed(self._agent, tool):
            raise ToolNotAllowedError(self._agent, tool)
        if self._policy.requires_approval(self._agent, tool):
            raise ToolApprovalRequiredError(self._agent, tool)
        name = tool.split("/", 1)[1] if "/" in tool else tool
        params: dict[str, Any] = {"name": name, "arguments": arguments}
        with tel.tracer().start_as_current_span("mcp.tools/call", kind=SpanKind.CLIENT) as span:
            span.set_attribute(tel.MCP_TOOL_NAME, tool)
            span.set_attribute(tel.AGENT_NAME, self._agent)
            traceparent = tel.inject_traceparent().get("traceparent")
            if traceparent:
                params["_meta"] = {"traceparent": traceparent}
            result = await self._rpc(self._server_url(tool), "tools/call", params)
        return ToolResult(
            tool=tool,
            content=list(result.get("content") or []),
            is_error=bool(result.get("isError", False)),
        )


def _decode(response: httpx.Response) -> JsonObject:
    import json

    if response.headers.get("content-type", "").startswith("text/event-stream"):
        for line in response.text.splitlines():
            if line.startswith("data:"):
                data: JsonObject = json.loads(line[5:].strip())
                return data
        raise McpError("empty SSE response")
    body: JsonObject = response.json()
    return body
