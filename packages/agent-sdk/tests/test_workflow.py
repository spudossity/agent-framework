import asyncio
from collections.abc import AsyncIterator, Callable
from typing import Any
from uuid import uuid4

import pytest
from agent_sdk.contracts import (
    AgentTaskRequest,
    AgentTaskResult,
    ModelTurnResult,
    TaskUsage,
    ToolCall,
    ToolResult,
)
from agent_sdk.server import TemporalTaskBackend, task_queue_for
from agent_sdk.temporal import (
    AgentRunWorkflow,
    DelegateActivityInput,
    ModelActivityInput,
    ToolActivityInput,
)
from conftest import make_request
from temporalio import activity
from temporalio.client import Client, WorkflowFailureError
from temporalio.contrib.pydantic import pydantic_data_converter
from temporalio.testing import WorkflowEnvironment
from temporalio.worker import Worker

AGENT = "specialist"


class ScriptedActivities:
    def __init__(
        self,
        turns: list[ModelTurnResult],
        on_model: Callable[[], Any] | None = None,
    ) -> None:
        self.turns = turns
        self.model_calls = 0
        self.tool_calls: list[str] = []
        self.delegations: list[DelegateActivityInput] = []
        self.messages: list[list[dict[str, Any]]] = []
        self.model_inputs: list[ModelActivityInput] = []
        self._on_model = on_model

    @activity.defn(name="InvokeModelActivity")
    async def invoke_model(self, inp: ModelActivityInput) -> ModelTurnResult:
        self.model_calls += 1
        self.messages.append(inp.messages)
        self.model_inputs.append(inp)
        if self._on_model is not None:
            await self._on_model()
        return self.turns[min(self.model_calls - 1, len(self.turns) - 1)]

    @activity.defn(name="InvokeToolActivity")
    async def invoke_tool(self, inp: ToolActivityInput) -> ToolResult:
        self.tool_calls.append(inp.call.tool)
        return ToolResult(tool=inp.call.tool, content=[{"text": "42"}])

    @activity.defn(name="DelegateAgentActivity")
    async def delegate_agent(self, inp: DelegateActivityInput) -> AgentTaskResult:
        self.delegations.append(inp)
        return AgentTaskResult(
            task_id=inp.delegation.request.task_id,
            status="completed",
            usage=TaskUsage(input_tokens=7, output_tokens=3, tool_calls=2),
        )


@pytest.fixture
async def env() -> AsyncIterator[WorkflowEnvironment]:
    async with await WorkflowEnvironment.start_time_skipping(
        data_converter=pydantic_data_converter
    ) as e:
        yield e


async def run(
    env: WorkflowEnvironment, acts: ScriptedActivities, request: AgentTaskRequest
) -> AgentTaskResult:
    queue = f"q-{uuid4()}"
    async with Worker(
        env.client,
        task_queue=queue,
        workflows=[AgentRunWorkflow],
        activities=[acts.invoke_model, acts.invoke_tool, acts.delegate_agent],
    ):
        return await env.client.execute_workflow(
            AgentRunWorkflow.run, request, id=str(request.task_id) + str(uuid4()), task_queue=queue
        )


FINAL = ModelTurnResult(text="done", output={"text": "done"}, input_tokens=10, output_tokens=5)
TOOL_TURN = ModelTurnResult(
    tool_calls=[ToolCall(call_id="call_t1", tool="search/query", arguments={"q": "x"})],
    input_tokens=10,
    output_tokens=5,
)


async def test_completes_after_tool_round_trip(env: WorkflowEnvironment) -> None:
    acts = ScriptedActivities([TOOL_TURN, FINAL])
    result = await run(env, acts, make_request())
    assert result.status == "completed"
    assert result.output == {"text": "done"}
    assert acts.tool_calls == ["search/query"]
    assert result.usage.tool_calls == 1
    assert (result.usage.input_tokens, result.usage.output_tokens) == (20, 10)


async def test_stops_at_max_turns(env: WorkflowEnvironment) -> None:
    acts = ScriptedActivities([TOOL_TURN])
    result = await run(env, acts, make_request(max_turns=3, max_tokens=10_000))
    assert result.status == "failed"
    assert result.error is not None and result.error.code == "budget_max_turns"
    assert acts.model_calls == 3


async def test_stops_when_max_tokens_exceeded(env: WorkflowEnvironment) -> None:
    acts = ScriptedActivities([TOOL_TURN])
    result = await run(env, acts, make_request(max_turns=100, max_tokens=40))
    assert result.status == "failed"
    assert result.error is not None and result.error.code == "budget_max_tokens"
    assert acts.model_calls == 3
    assert result.usage.total_tokens == 45


async def test_cancellation_returns_canceled(env: WorkflowEnvironment) -> None:
    started = asyncio.Event()

    async def block() -> None:
        started.set()
        await asyncio.sleep(3600)

    acts = ScriptedActivities([FINAL], on_model=block)
    queue = f"q-{uuid4()}"
    request = make_request(task_id=uuid4())
    async with Worker(
        env.client,
        task_queue=queue,
        workflows=[AgentRunWorkflow],
        activities=[acts.invoke_model, acts.invoke_tool, acts.delegate_agent],
    ):
        handle = await env.client.start_workflow(
            AgentRunWorkflow.run, request, id=str(request.task_id), task_queue=queue
        )
        await asyncio.wait_for(started.wait(), 30)
        await handle.cancel()
        try:
            result = await handle.result()
        except WorkflowFailureError as err:
            pytest.fail(f"workflow failed instead of returning canceled: {err.cause}")
    assert result.status == "canceled"


async def test_a2a_backend_maps_task_id_to_workflow_id(env: WorkflowEnvironment) -> None:
    acts = ScriptedActivities([FINAL])
    backend = TemporalTaskBackend(env.client, AGENT)
    request = make_request(task_id=uuid4())
    async with Worker(
        env.client,
        task_queue=task_queue_for(AGENT),
        workflows=[AgentRunWorkflow],
        activities=[acts.invoke_model, acts.invoke_tool, acts.delegate_agent],
    ):
        await backend.send(request)
        await backend.send(request)
        for _ in range(100):
            got = await backend.get(request.task_id)
            if got is not None and got.status != "running":
                break
            await asyncio.sleep(0.1)
        again = await backend.send(request)
    assert got is not None and got.status == "completed"
    assert again.status == "completed"
    assert acts.model_calls == 1
    desc = await env.client.get_workflow_handle(str(request.task_id)).describe()
    assert desc.id == str(request.task_id)
    assert await backend.get(uuid4()) is None
    assert await backend.cancel(uuid4()) is None


async def test_client_uses_pydantic_converter(env: WorkflowEnvironment) -> None:
    client: Client = env.client
    assert client.data_converter is pydantic_data_converter
