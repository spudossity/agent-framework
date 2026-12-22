from uuid import UUID

import httpx
from opentelemetry.trace import SpanKind

from agent_sdk import telemetry as tel
from agent_sdk.contracts import AgentCard, AgentTaskRequest, AgentTaskResult, JsonObject


class A2AError(RuntimeError):
    def __init__(self, code: int, message: str) -> None:
        super().__init__(f"A2A error {code}: {message}")
        self.code = code


class A2AClient:
    def __init__(self, http: httpx.AsyncClient | None = None, timeout_s: float = 30.0) -> None:
        self._http = http or httpx.AsyncClient(timeout=timeout_s)
        self._next_id = 0

    async def get_card(self, agent_url: str) -> AgentCard:
        response = await self._http.get(
            agent_url.rstrip("/") + "/.well-known/agent-card.json",
            headers=tel.inject_traceparent(),
        )
        response.raise_for_status()
        return AgentCard.model_validate(response.json())

    async def _rpc(self, agent_url: str, method: str, params: JsonObject) -> AgentTaskResult:
        self._next_id += 1
        with tel.tracer().start_as_current_span(f"a2a {method}", kind=SpanKind.CLIENT):
            response = await self._http.post(
                agent_url.rstrip("/") + "/a2a",
                json={"jsonrpc": "2.0", "id": self._next_id, "method": method, "params": params},
                headers=tel.inject_traceparent(),
            )
        response.raise_for_status()
        payload: JsonObject = response.json()
        if "error" in payload:
            err = payload["error"]
            raise A2AError(int(err.get("code", -1)), str(err.get("message", "")))
        return AgentTaskResult.model_validate(payload["result"])

    async def send_task(self, agent_url: str, request: AgentTaskRequest) -> AgentTaskResult:
        if request.traceparent is None:
            tp = tel.inject_traceparent().get("traceparent")
            if tp:
                request = request.model_copy(update={"traceparent": tp})
        return await self._rpc(agent_url, "tasks/send", request.model_dump(mode="json"))

    async def get_task(self, agent_url: str, task_id: UUID) -> AgentTaskResult:
        return await self._rpc(agent_url, "tasks/get", {"task_id": str(task_id)})

    async def cancel_task(self, agent_url: str, task_id: UUID) -> AgentTaskResult:
        return await self._rpc(agent_url, "tasks/cancel", {"task_id": str(task_id)})
