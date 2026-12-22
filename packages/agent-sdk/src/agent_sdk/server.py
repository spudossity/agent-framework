import contextlib
from collections.abc import Awaitable, Callable
from datetime import timedelta
from typing import Any, Protocol
from uuid import UUID

from starlette.applications import Starlette
from starlette.requests import Request
from starlette.responses import JSONResponse, Response
from starlette.routing import Route
from temporalio.client import Client, WorkflowExecutionStatus, WorkflowFailureError
from temporalio.common import WorkflowIDReusePolicy
from temporalio.contrib.pydantic import pydantic_data_converter
from temporalio.exceptions import WorkflowAlreadyStartedError
from temporalio.service import RPCError, RPCStatusCode

from agent_sdk import telemetry as tel
from agent_sdk.contracts import AgentCard, AgentTaskRequest, AgentTaskResult, JsonObject, TaskError

PARSE_ERROR = -32700
INVALID_REQUEST = -32600
METHOD_NOT_FOUND = -32601
INVALID_PARAMS = -32602
TASK_NOT_FOUND = -32001
METHODS = frozenset({"tasks/send", "tasks/get", "tasks/cancel"})

type JsonRpcId = str | int | None


class TaskBackend(Protocol):
    async def send(self, request: AgentTaskRequest) -> AgentTaskResult: ...
    async def get(self, task_id: UUID) -> AgentTaskResult | None: ...
    async def cancel(self, task_id: UUID) -> AgentTaskResult | None: ...
    async def ready(self) -> bool: ...


def task_queue_for(agent_name: str) -> str:
    return f"agent.{agent_name}"


class TemporalTaskBackend:
    """Maps A2A tasks onto AgentRunWorkflow with workflow_id = task_id."""

    def __init__(self, client: Client, agent_name: str) -> None:
        self._client = client
        self._queue = task_queue_for(agent_name)

    async def send(self, request: AgentTaskRequest) -> AgentTaskResult:
        with contextlib.suppress(WorkflowAlreadyStartedError):
            await self._client.start_workflow(
                "AgentRunWorkflow",
                request,
                id=str(request.task_id),
                task_queue=self._queue,
                id_reuse_policy=WorkflowIDReusePolicy.REJECT_DUPLICATE,
                execution_timeout=(
                    timedelta(milliseconds=request.budget.deadline_ms)
                    if request.budget.deadline_ms is not None
                    else None
                ),
            )
        existing = await self.get(request.task_id)
        return existing or _pending(request.task_id)

    def _handle(self, task_id: UUID) -> Any:
        return self._client.get_workflow_handle(str(task_id), result_type=AgentTaskResult)

    async def get(self, task_id: UUID) -> AgentTaskResult | None:
        handle = self._handle(task_id)
        try:
            desc = await handle.describe()
        except RPCError as err:
            if err.status == RPCStatusCode.NOT_FOUND:
                return None
            raise
        status = desc.status
        if status == WorkflowExecutionStatus.RUNNING:
            return _pending(task_id)
        if status == WorkflowExecutionStatus.COMPLETED:
            result: AgentTaskResult = await handle.result()
            return result
        if status == WorkflowExecutionStatus.CANCELED:
            return AgentTaskResult(
                task_id=task_id,
                status="canceled",
                error=TaskError(code="canceled", message="task canceled"),
            )
        try:
            await handle.result()
        except WorkflowFailureError as err:
            return AgentTaskResult(
                task_id=task_id,
                status="failed",
                error=TaskError(code="workflow_failed", message=str(err.cause or err)),
            )
        return AgentTaskResult(task_id=task_id, status="failed")

    async def cancel(self, task_id: UUID) -> AgentTaskResult | None:
        current = await self.get(task_id)
        if current is None:
            return None
        if current.status == "running":
            await self._handle(task_id).cancel()
        return await self.get(task_id)

    async def ready(self) -> bool:
        try:
            await self._client.service_client.check_health()
        except Exception:
            return False
        return True


def _pending(task_id: UUID) -> AgentTaskResult:
    return AgentTaskResult.model_validate({"task_id": task_id, "status": "running"})


def _error(rpc_id: JsonRpcId, code: int, message: str, status: int = 200) -> JSONResponse:
    return JSONResponse(
        {"jsonrpc": "2.0", "id": rpc_id, "error": {"code": code, "message": message}},
        status_code=status,
    )


def _ok(rpc_id: JsonRpcId, result: AgentTaskResult) -> JSONResponse:
    return JSONResponse({"jsonrpc": "2.0", "id": rpc_id, "result": result.model_dump(mode="json")})


def _task_id(params: JsonObject) -> UUID:
    return UUID(str(params["task_id"]))


def create_app(
    card: AgentCard, backend: TaskBackend, ready: Callable[[], Awaitable[bool]] | None = None
) -> Starlette:
    async def agent_card(_: Request) -> Response:
        return JSONResponse(card.model_dump(mode="json"))

    async def healthz(_: Request) -> Response:
        return JSONResponse({"status": "ok"})

    async def readyz(_: Request) -> Response:
        check = ready or backend.ready
        if await check():
            return JSONResponse({"status": "ready"})
        return JSONResponse({"status": "not_ready"}, status_code=503)

    async def lookup(
        rpc_id: JsonRpcId,
        params: JsonObject,
        fn: Callable[[UUID], Awaitable[AgentTaskResult | None]],
    ) -> JSONResponse:
        try:
            task_id = _task_id(params)
        except (KeyError, ValueError):
            return _error(rpc_id, INVALID_PARAMS, "params.task_id must be a UUID")
        result = await fn(task_id)
        if result is None:
            return _error(rpc_id, TASK_NOT_FOUND, f"task {task_id} not found")
        return _ok(rpc_id, result)

    async def a2a(request: Request) -> Response:
        try:
            body = await request.json()
        except ValueError:
            return _error(None, PARSE_ERROR, "invalid JSON", 400)
        if not isinstance(body, dict) or body.get("jsonrpc") != "2.0":
            return _error(None, INVALID_REQUEST, "expected JSON-RPC 2.0 request", 400)
        rpc_id = body.get("id")
        method = body.get("method")
        params = body.get("params") or {}
        if not isinstance(params, dict):
            return _error(rpc_id, INVALID_PARAMS, "params must be an object")
        if not isinstance(method, str) or method not in METHODS:
            return _error(rpc_id, METHOD_NOT_FOUND, f"unknown method {method!r}")
        with tel.tracer().start_as_current_span(
            f"a2a {method}", context=tel.extract_context(dict(request.headers))
        ) as span:
            span.set_attribute(tel.AGENT_NAME, card.name)
            if method == "tasks/send":
                try:
                    task = AgentTaskRequest.model_validate(params)
                except ValueError as err:
                    return _error(rpc_id, INVALID_PARAMS, str(err))
                span.set_attribute(tel.TEMPORAL_WORKFLOW_ID, str(task.task_id))
                return _ok(rpc_id, await backend.send(task))
            if method == "tasks/get":
                return await lookup(rpc_id, params, backend.get)
            if method == "tasks/cancel":
                return await lookup(rpc_id, params, backend.cancel)
            raise AssertionError(f"unreachable method {method!r}")

    return Starlette(
        routes=[
            Route("/.well-known/agent-card.json", agent_card, methods=["GET"]),
            Route("/a2a", a2a, methods=["POST"]),
            Route("/healthz", healthz, methods=["GET"]),
            Route("/readyz", readyz, methods=["GET"]),
        ]
    )


__all__ = ["TaskBackend", "TemporalTaskBackend", "create_app", "pydantic_data_converter"]
