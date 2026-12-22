import asyncio
from collections.abc import Awaitable, Callable
from dataclasses import dataclass, field
from datetime import timedelta
from typing import Any

from temporalio import activity, workflow
from temporalio.common import RetryPolicy
from temporalio.exceptions import ActivityError
from temporalio.exceptions import CancelledError as TemporalCancelledError

with workflow.unsafe.imports_passed_through():
    from agent_sdk.a2a_client import A2AClient
    from agent_sdk.contracts import (
        AgentTaskRequest,
        AgentTaskResult,
        Delegation,
        JsonObject,
        ModelTurnResult,
        TaskError,
        TaskUsage,
        ToolCall,
        ToolResult,
    )
    from agent_sdk.mcp import McpClient
    from agent_sdk.model import ModelClient

ACTIVITY_TIMEOUT = timedelta(seconds=120)
RETRY = RetryPolicy(
    maximum_attempts=3,
    non_retryable_error_types=[
        "ModelNonRetryableError",
        "ToolNotAllowedError",
        "UnknownModelAliasError",
    ],
)


@dataclass
class ModelActivityInput:
    request: AgentTaskRequest
    messages: list[JsonObject] = field(default_factory=list)


@dataclass
class ToolActivityInput:
    call: ToolCall


class AgentActivities:
    def __init__(self, model: ModelClient, mcp: McpClient, a2a: A2AClient, agent_name: str) -> None:
        self._model = model
        self._mcp = mcp
        self._a2a = a2a
        self._agent_name = agent_name

    @activity.defn(name="InvokeModelActivity")
    async def invoke_model(self, inp: ModelActivityInput) -> ModelTurnResult:
        return await self._model.complete(
            inp.request.model, inp.messages, agent_name=self._agent_name
        )

    @activity.defn(name="InvokeToolActivity")
    async def invoke_tool(self, inp: ToolActivityInput) -> ToolResult:
        return await self._mcp.call_tool(inp.call.tool, inp.call.arguments)

    @activity.defn(name="DelegateAgentActivity")
    async def delegate_agent(self, delegation: Delegation) -> AgentTaskResult:
        activity.heartbeat()
        return await self._a2a.send_task(delegation.agent_url, delegation.request)

    def all(self) -> list[Callable[..., Awaitable[Any]]]:
        return [self.invoke_model, self.invoke_tool, self.delegate_agent]


def initial_messages(request: AgentTaskRequest) -> list[JsonObject]:
    import json

    return [{"role": "user", "content": json.dumps(request.input, sort_keys=True)}]


@workflow.defn(name="AgentRunWorkflow")
class AgentRunWorkflow:
    @workflow.run
    async def run(self, request: AgentTaskRequest) -> AgentTaskResult:
        started = workflow.now()
        usage = TaskUsage()
        turns = 0
        messages = initial_messages(request)
        budget = request.budget

        def done(
            status: str, output: JsonObject | None = None, error: TaskError | None = None
        ) -> AgentTaskResult:
            elapsed = int((workflow.now() - started).total_seconds() * 1000)
            return AgentTaskResult.model_validate(
                {
                    "task_id": request.task_id,
                    "status": status,
                    "output": output,
                    "error": error,
                    "usage": usage.model_copy(update={"duration_ms": max(elapsed, 0)}),
                }
            )

        try:
            while True:
                if turns >= budget.max_turns:
                    return done(
                        "failed",
                        error=TaskError(code="budget_max_turns", message="max_turns exhausted"),
                    )
                if usage.total_tokens >= budget.max_tokens:
                    return done(
                        "failed",
                        error=TaskError(code="budget_max_tokens", message="max_tokens exhausted"),
                    )
                turn: ModelTurnResult = await workflow.execute_activity(
                    "InvokeModelActivity",
                    ModelActivityInput(request=request, messages=messages),
                    result_type=ModelTurnResult,
                    start_to_close_timeout=ACTIVITY_TIMEOUT,
                    retry_policy=RETRY,
                )
                turns += 1
                usage = usage.add_model_turn(turn.input_tokens, turn.output_tokens)
                if usage.total_tokens > budget.max_tokens:
                    return done(
                        "failed",
                        error=TaskError(code="budget_max_tokens", message="max_tokens exceeded"),
                    )
                if turn.is_final:
                    return done("completed", output=turn.output or {"text": turn.text})

                for call in turn.tool_calls:
                    result: ToolResult = await workflow.execute_activity(
                        "InvokeToolActivity",
                        ToolActivityInput(call=call),
                        result_type=ToolResult,
                        start_to_close_timeout=ACTIVITY_TIMEOUT,
                        retry_policy=RETRY,
                    )
                    usage = usage.add_tool_call()
                    messages.append(
                        {"role": "tool", "name": call.tool, "content": str(result.content)}
                    )
                for delegation in turn.delegations:
                    sub: AgentTaskResult = await workflow.execute_activity(
                        "DelegateAgentActivity",
                        delegation,
                        result_type=AgentTaskResult,
                        start_to_close_timeout=ACTIVITY_TIMEOUT,
                        heartbeat_timeout=timedelta(seconds=30),
                        retry_policy=RETRY,
                    )
                    usage = usage.add_tool_call()
                    messages.append(
                        {"role": "tool", "name": "delegate_agent", "content": sub.model_dump_json()}
                    )
        except (asyncio.CancelledError, TemporalCancelledError):
            return done("canceled", error=TaskError(code="canceled", message="task canceled"))
        except ActivityError as err:
            if isinstance(err.cause, TemporalCancelledError):
                return done("canceled", error=TaskError(code="canceled", message="task canceled"))
            return done("failed", error=TaskError(code="activity_failed", message=str(err)))
