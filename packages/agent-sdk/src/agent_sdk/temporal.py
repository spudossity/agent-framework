import asyncio
import json
from collections.abc import Awaitable, Callable, Mapping
from dataclasses import dataclass, field
from datetime import timedelta
from typing import Any

from temporalio import activity, workflow
from temporalio.common import RetryPolicy
from temporalio.exceptions import ActivityError, ApplicationError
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
        ToolPolicy,
        ToolResult,
    )
    from agent_sdk.mcp import McpClient, ToolApprovalRequiredError, ToolNotAllowedError
    from agent_sdk.model import ModelClient

ACTIVITY_TIMEOUT = timedelta(seconds=120)
DELEGATE_TOOL = "delegate_agent"
TERMINAL_STATUSES = frozenset({"completed", "failed", "canceled"})
RETRY = RetryPolicy(
    maximum_attempts=3,
    non_retryable_error_types=[
        "ModelNonRetryableError",
        "ToolNotAllowedError",
        "ToolApprovalRequiredError",
        "UnknownModelAliasError",
        "UnknownPeerError",
    ],
)


class UnknownPeerError(LookupError):
    def __init__(self, peer: str) -> None:
        super().__init__(f"peer {peer!r} is not in the delegation allowlist")
        self.peer = peer


@dataclass
class ModelActivityInput:
    request: AgentTaskRequest
    messages: list[JsonObject] = field(default_factory=list)
    max_completion_tokens: int | None = None


@dataclass
class ToolActivityInput:
    call: ToolCall


@dataclass
class DelegateActivityInput:
    delegation: Delegation
    remaining_tokens: int
    remaining_turns: int


class AgentActivities:
    def __init__(
        self,
        model: ModelClient,
        mcp: McpClient,
        a2a: A2AClient,
        agent_name: str,
        *,
        policy: ToolPolicy,
        peers: Mapping[str, str] | None = None,
        poll_interval_s: float = 1.0,
    ) -> None:
        self._model = model
        self._mcp = mcp
        self._a2a = a2a
        self._agent_name = agent_name
        self._policy = policy
        self._peers = dict(peers or {})
        self._poll_interval_s = poll_interval_s

    @activity.defn(name="InvokeModelActivity")
    async def invoke_model(self, inp: ModelActivityInput) -> ModelTurnResult:
        return await self._model.complete(
            inp.request.model,
            inp.messages,
            agent_name=self._agent_name,
            max_completion_tokens=inp.max_completion_tokens,
        )

    @activity.defn(name="InvokeToolActivity")
    async def invoke_tool(self, inp: ToolActivityInput) -> ToolResult:
        return await self._mcp.call_tool(inp.call.tool, inp.call.arguments)

    @activity.defn(name="DelegateAgentActivity")
    async def delegate_agent(self, inp: DelegateActivityInput) -> AgentTaskResult:
        peer = inp.delegation.peer
        url = self._peers.get(peer)
        if url is None:
            raise UnknownPeerError(peer)
        if not self._policy.is_allowed(self._agent_name, DELEGATE_TOOL):
            raise ToolNotAllowedError(self._agent_name, DELEGATE_TOOL)
        if self._policy.requires_approval(self._agent_name, DELEGATE_TOOL):
            raise ToolApprovalRequiredError(self._agent_name, DELEGATE_TOOL)
        if inp.remaining_tokens < 1 or inp.remaining_turns < 1:
            raise ApplicationError(
                "parent budget exhausted before delegation",
                type="DelegationBudgetExhaustedError",
                non_retryable=True,
            )
        request = inp.delegation.request
        budget = request.budget
        request = request.model_copy(
            update={
                "budget": budget.model_copy(
                    update={
                        "max_tokens": min(budget.max_tokens, inp.remaining_tokens),
                        "max_turns": min(budget.max_turns, inp.remaining_turns),
                    }
                )
            }
        )
        result = await self._a2a.send_task(url, request)
        while result.status not in TERMINAL_STATUSES:
            if activity.in_activity():
                activity.heartbeat(result.status)
            await asyncio.sleep(self._poll_interval_s)
            result = await self._a2a.get_task(url, request.task_id)
        return result

    def all(self) -> list[Callable[..., Awaitable[Any]]]:
        return [self.invoke_model, self.invoke_tool, self.delegate_agent]


def initial_messages(request: AgentTaskRequest) -> list[JsonObject]:
    return [{"role": "user", "content": json.dumps(request.input, sort_keys=True)}]


def assistant_message(turn: ModelTurnResult) -> JsonObject:
    calls = [(c.call_id, c.tool, c.arguments) for c in turn.tool_calls] + [
        (d.call_id, DELEGATE_TOOL, {"peer": d.peer, "request": d.request.model_dump(mode="json")})
        for d in turn.delegations
    ]
    return {
        "role": "assistant",
        "content": turn.text,
        "tool_calls": [
            {
                "id": call_id,
                "type": "function",
                "function": {"name": name, "arguments": json.dumps(arguments, sort_keys=True)},
            }
            for call_id, name, arguments in calls
        ],
    }


def tool_message(call_id: str, content: Any) -> JsonObject:
    return {"role": "tool", "tool_call_id": call_id, "content": json.dumps(content, sort_keys=True)}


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
                    ModelActivityInput(
                        request=request,
                        messages=messages,
                        max_completion_tokens=budget.max_tokens - usage.total_tokens,
                    ),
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

                messages.append(assistant_message(turn))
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
                        tool_message(
                            call.call_id,
                            {"content": result.content, "is_error": result.is_error},
                        )
                    )
                for delegation in turn.delegations:
                    sub: AgentTaskResult = await workflow.execute_activity(
                        "DelegateAgentActivity",
                        DelegateActivityInput(
                            delegation=delegation,
                            remaining_tokens=budget.max_tokens - usage.total_tokens,
                            remaining_turns=budget.max_turns - turns,
                        ),
                        result_type=AgentTaskResult,
                        start_to_close_timeout=ACTIVITY_TIMEOUT,
                        heartbeat_timeout=timedelta(seconds=30),
                        retry_policy=RETRY,
                    )
                    usage = usage.add_tool_call().add_model_turn(
                        sub.usage.input_tokens, sub.usage.output_tokens
                    )
                    messages.append(tool_message(delegation.call_id, sub.model_dump(mode="json")))
        except (asyncio.CancelledError, TemporalCancelledError):
            return done("canceled", error=TaskError(code="canceled", message="task canceled"))
        except ActivityError as err:
            if isinstance(err.cause, TemporalCancelledError):
                return done("canceled", error=TaskError(code="canceled", message="task canceled"))
            return done("failed", error=TaskError(code="activity_failed", message=str(err)))
