import json
from datetime import timedelta
from typing import Any
from uuid import UUID, uuid4

import httpx
import pytest
from agent_sdk.a2a_client import A2AClient
from agent_sdk.contracts import (
    AgentTaskResult,
    AgentToolRules,
    Delegation,
    JsonObject,
    ModelTurnResult,
    TaskBudget,
    TaskUsage,
    ToolCall,
    ToolPolicy,
    ToolResult,
)
from agent_sdk.mcp import McpClient, ToolApprovalRequiredError, ToolNotAllowedError
from agent_sdk.model import ModelClient, parse_completion
from agent_sdk.server import TemporalTaskBackend
from agent_sdk.temporal import (
    RETRY,
    AgentActivities,
    AgentRunWorkflow,
    DelegateActivityInput,
    ModelActivityInput,
    ToolActivityInput,
    UnknownPeerError,
)
from conftest import make_request
from temporalio import activity
from temporalio.api.enums.v1 import RetryState
from temporalio.client import WorkflowHandle
from temporalio.contrib.pydantic import pydantic_data_converter
from temporalio.testing import ActivityEnvironment, WorkflowEnvironment
from temporalio.worker import Worker
from test_model import CONFIG, completion
from test_workflow import FINAL

RETRY_STATE_NON_RETRYABLE_FAILURE = RetryState.RETRY_STATE_NON_RETRYABLE_FAILURE
PEER_URL = "http://specialist.specialist-dev.svc:8080"
CHILD_ID = UUID("22222222-2222-2222-2222-222222222222")

POLICY = ToolPolicy(
    agents={
        "orchestrator": AgentToolRules(
            allow_tools=["search/query", "search/write", "delegate_agent"],
            require_approval=["search/write"],
        )
    }
)


def child_request(max_tokens: int = 5000, max_turns: int = 50) -> JsonObject:
    return {
        "task_id": str(CHILD_ID),
        "caller_agent": "orchestrator",
        "skill_id": "answer",
        "input": {"q": "sub"},
        "budget": {"max_tokens": max_tokens, "max_turns": max_turns},
    }


def raw_call(call_id: str, name: str, arguments: JsonObject) -> JsonObject:
    return {
        "id": call_id,
        "type": "function",
        "function": {"name": name, "arguments": json.dumps(arguments)},
    }


def test_parse_completion_keeps_call_ids() -> None:
    payload = completion(
        "",
        [
            raw_call("call_a", "search/query", {"q": "a"}),
            raw_call(
                "call_b", "delegate_agent", {"peer": "specialist", "request": child_request()}
            ),
        ],
    )
    result = parse_completion(payload)
    assert result.tool_calls[0].call_id == "call_a"
    assert result.delegations[0].call_id == "call_b"
    assert result.delegations[0].peer == "specialist"


def test_delegation_rejects_model_supplied_url() -> None:
    payload = completion(
        "",
        [
            raw_call(
                "call_b", "delegate_agent", {"agent_url": "http://evil", "request": child_request()}
            )
        ],
    )
    with pytest.raises(ValueError):
        parse_completion(payload)


class RecordingModel:
    def __init__(self, turns: list[ModelTurnResult]) -> None:
        self.turns = turns
        self.inputs: list[ModelActivityInput] = []

    @activity.defn(name="InvokeModelActivity")
    async def invoke_model(self, inp: ModelActivityInput) -> ModelTurnResult:
        self.inputs.append(inp)
        return self.turns[min(len(self.inputs) - 1, len(self.turns) - 1)]


class RecordingTools:
    @activity.defn(name="InvokeToolActivity")
    async def invoke_tool(self, inp: ToolActivityInput) -> ToolResult:
        return ToolResult(tool=inp.call.tool, content=[{"type": "text", "text": "42"}])

    @activity.defn(name="DelegateAgentActivity")
    async def delegate_agent(self, inp: DelegateActivityInput) -> AgentTaskResult:
        self.delegated = inp
        return AgentTaskResult(
            task_id=inp.delegation.request.task_id,
            status="completed",
            output={"text": "sub done"},
            usage=TaskUsage(input_tokens=30, output_tokens=20),
        )


TOOL_TURN = ModelTurnResult(
    tool_calls=[ToolCall(call_id="call_a", tool="search/query", arguments={"q": "x"})],
    input_tokens=10,
    output_tokens=5,
)
DELEGATE_TURN = ModelTurnResult(
    delegations=[
        Delegation.model_validate(
            {"call_id": "call_b", "peer": "specialist", "request": child_request()}
        )
    ],
    input_tokens=10,
    output_tokens=5,
)


async def run_workflow(
    turns: list[ModelTurnResult], **budget: int
) -> tuple[AgentTaskResult, RecordingModel, RecordingTools]:
    model, tools = RecordingModel(turns), RecordingTools()
    queue = f"q-{uuid4()}"
    request = make_request(task_id=uuid4(), **budget)
    async with (
        await WorkflowEnvironment.start_time_skipping(
            data_converter=pydantic_data_converter
        ) as wf_env,
        Worker(
            wf_env.client,
            task_queue=queue,
            workflows=[AgentRunWorkflow],
            activities=[model.invoke_model, tools.invoke_tool, tools.delegate_agent],
        ),
    ):
        result = await wf_env.client.execute_workflow(
            AgentRunWorkflow.run, request, id=str(request.task_id), task_queue=queue
        )
    return result, model, tools


def assert_tool_exchange(messages: list[JsonObject], index: int, call_id: str, name: str) -> Any:
    assistant, tool = messages[index], messages[index + 1]
    assert assistant["role"] == "assistant"
    (call,) = [c for c in assistant["tool_calls"] if c["id"] == call_id]
    assert call["type"] == "function" and call["function"]["name"] == name
    assert isinstance(json.loads(call["function"]["arguments"]), dict)
    assert tool["role"] == "tool" and tool["tool_call_id"] == call_id
    assert isinstance(tool["content"], str)
    return json.loads(tool["content"])


async def test_tool_and_delegation_history_follows_openai_format() -> None:
    result, model, _ = await run_workflow([TOOL_TURN, DELEGATE_TURN, FINAL])
    assert result.status == "completed"
    third = model.inputs[2].messages
    assert third[0]["role"] == "user"
    assert assert_tool_exchange(third, 1, "call_a", "search/query") == {
        "content": [{"type": "text", "text": "42"}],
        "is_error": False,
    }
    sub = assert_tool_exchange(third, 3, "call_b", "delegate_agent")
    assert sub["status"] == "completed" and sub["output"] == {"text": "sub done"}
    assert json.loads(third[3]["tool_calls"][0]["function"]["arguments"])["peer"] == "specialist"


async def test_model_calls_get_remaining_token_budget() -> None:
    _, model, _ = await run_workflow([TOOL_TURN, FINAL], max_tokens=1000)
    assert [i.max_completion_tokens for i in model.inputs] == [1000, 985]


async def test_delegation_gets_remaining_parent_budget_and_usage_rolls_up() -> None:
    result, _, tools = await run_workflow([TOOL_TURN, DELEGATE_TURN, FINAL], max_turns=5)
    assert result.status == "completed"
    assert tools.delegated.remaining_tokens == 1000 - 30
    assert tools.delegated.remaining_turns == 5 - 2
    assert (result.usage.input_tokens, result.usage.output_tokens) == (30 + 30, 15 + 20)
    assert result.usage.tool_calls == 2


class FakeA2A:
    def __init__(self, statuses: list[str]) -> None:
        self.statuses = statuses
        self.sent: list[tuple[str, JsonObject]] = []
        self.gets = 0

    async def send_task(self, url: str, request: Any) -> AgentTaskResult:
        self.sent.append((url, request.budget.model_dump()))
        return self._next(request.task_id)

    async def get_task(self, url: str, task_id: UUID) -> AgentTaskResult:
        self.gets += 1
        return self._next(task_id)

    def _next(self, task_id: UUID) -> AgentTaskResult:
        status = self.statuses.pop(0) if len(self.statuses) > 1 else self.statuses[0]
        return AgentTaskResult.model_validate({"task_id": task_id, "status": status})


def activities_with(a2a: FakeA2A, policy: ToolPolicy = POLICY) -> AgentActivities:
    return AgentActivities(
        None,  # type: ignore[arg-type]
        None,  # type: ignore[arg-type]
        a2a,  # type: ignore[arg-type]
        "orchestrator",
        policy=policy,
        peers={"specialist": PEER_URL},
        poll_interval_s=0,
    )


def delegate_input(
    peer: str = "specialist", remaining_tokens: int = 100, remaining_turns: int = 3
) -> DelegateActivityInput:
    return DelegateActivityInput(
        delegation=Delegation.model_validate(
            {"call_id": "call_b", "peer": peer, "request": child_request()}
        ),
        remaining_tokens=remaining_tokens,
        remaining_turns=remaining_turns,
    )


@pytest.mark.parametrize("terminal", ["completed", "failed", "canceled"])
async def test_delegate_polls_until_terminal_and_heartbeats(terminal: str) -> None:
    a2a = FakeA2A(["running", "running", "waiting_approval", terminal])
    beats: list[Any] = []
    act_env = ActivityEnvironment()
    act_env.on_heartbeat = lambda *args: beats.append(args)
    result = await act_env.run(activities_with(a2a).delegate_agent, delegate_input())
    assert result.status == terminal
    assert a2a.gets == 3
    assert [b[0] for b in beats] == ["running", "running", "waiting_approval"]
    assert a2a.sent[0][0] == PEER_URL


async def test_delegate_clamps_child_budget_to_remaining_parent_budget() -> None:
    a2a = FakeA2A(["completed"])
    await ActivityEnvironment().run(
        activities_with(a2a).delegate_agent, delegate_input(remaining_tokens=40, remaining_turns=2)
    )
    assert a2a.sent[0][1]["max_tokens"] == 40
    assert a2a.sent[0][1]["max_turns"] == 2

    a2a = FakeA2A(["completed"])
    await ActivityEnvironment().run(
        activities_with(a2a).delegate_agent,
        delegate_input(remaining_tokens=9000, remaining_turns=90),
    )
    assert a2a.sent[0][1]["max_tokens"] == 5000
    assert a2a.sent[0][1]["max_turns"] == 50


@pytest.mark.parametrize(("tokens", "turns"), [(0, 3), (100, 0)])
async def test_delegate_fails_closed_when_parent_budget_exhausted(tokens: int, turns: int) -> None:
    a2a = FakeA2A(["completed"])
    with pytest.raises(Exception, match="budget exhausted"):
        await ActivityEnvironment().run(
            activities_with(a2a).delegate_agent,
            delegate_input(remaining_tokens=tokens, remaining_turns=turns),
        )
    assert a2a.sent == []


async def test_unknown_peer_rejected_without_network() -> None:
    a2a = FakeA2A(["completed"])
    with pytest.raises(UnknownPeerError):
        await ActivityEnvironment().run(
            activities_with(a2a).delegate_agent, delegate_input(peer="http://evil")
        )
    assert a2a.sent == []


@pytest.mark.parametrize(
    ("rules", "error"),
    [
        (AgentToolRules(allow_tools=["search/query"]), ToolNotAllowedError),
        (
            AgentToolRules(allow_tools=["delegate_agent"], require_approval=["delegate_agent"]),
            ToolApprovalRequiredError,
        ),
    ],
)
async def test_policy_blocks_delegation(rules: AgentToolRules, error: type[Exception]) -> None:
    a2a = FakeA2A(["completed"])
    acts = activities_with(a2a, ToolPolicy(agents={"orchestrator": rules}))
    with pytest.raises(error):
        await ActivityEnvironment().run(acts.delegate_agent, delegate_input())
    assert a2a.sent == []


async def activity_failures(handle: WorkflowHandle[Any, Any]) -> list[tuple[int, str]]:
    failures: list[tuple[int, str]] = []
    async for event in handle.fetch_history_events():
        if event.HasField("activity_task_failed_event_attributes"):
            attrs = event.activity_task_failed_event_attributes
            failure = attrs.failure
            info = failure.application_failure_info
            if not info.type and failure.HasField("cause"):
                info = failure.cause.application_failure_info
            failures.append((attrs.retry_state, info.type))
    return failures


async def run_real_activities(
    acts: AgentActivities,
) -> tuple[AgentTaskResult, list[tuple[int, str]]]:
    queue = f"q-{uuid4()}"
    request = make_request(task_id=uuid4())
    async with (
        await WorkflowEnvironment.start_time_skipping(
            data_converter=pydantic_data_converter
        ) as wf_env,
        Worker(
            wf_env.client,
            task_queue=queue,
            workflows=[AgentRunWorkflow],
            activities=acts.all(),
        ),
    ):
        handle = await wf_env.client.start_workflow(
            AgentRunWorkflow.run, request, id=str(request.task_id), task_queue=queue
        )
        result = await handle.result()
        failures = await activity_failures(handle)
    return result, failures


class CountingHandler:
    def __init__(self, respond: Any) -> None:
        self.respond = respond
        self.calls = 0

    def __call__(self, request: httpx.Request) -> httpx.Response:
        self.calls += 1
        response: httpx.Response = self.respond(request)
        return response


def model_returning(tool_call: JsonObject) -> Any:
    state = {"n": 0}

    def respond(_: httpx.Request) -> httpx.Response:
        state["n"] += 1
        if state["n"] == 1:
            return httpx.Response(200, json=completion("", [tool_call]))
        return httpx.Response(200, json=completion("done"))

    return respond


async def test_unknown_peer_fails_workflow_on_first_attempt() -> None:
    model = CountingHandler(
        model_returning(
            raw_call("call_b", "delegate_agent", {"peer": "stranger", "request": child_request()})
        )
    )
    http = httpx.AsyncClient(transport=httpx.MockTransport(model))
    peer_calls = CountingHandler(lambda r: httpx.Response(500))
    a2a = A2AClient(httpx.AsyncClient(transport=httpx.MockTransport(peer_calls)))
    mcp = McpClient({}, POLICY, "orchestrator", http)
    acts = AgentActivities(
        ModelClient(CONFIG, http), mcp, a2a, "orchestrator", policy=POLICY, peers={}
    )
    result, failures = await run_real_activities(acts)
    assert result.status == "failed"
    assert failures == [(RETRY_STATE_NON_RETRYABLE_FAILURE, "UnknownPeerError")]
    assert peer_calls.calls == 0


def mcp_client(policy: ToolPolicy, handler: Any) -> McpClient:
    return McpClient(
        {"search": "http://search.svc/mcp"},
        policy,
        "orchestrator",
        httpx.AsyncClient(transport=httpx.MockTransport(handler)),
    )


async def test_tool_requiring_approval_fails_closed_before_network() -> None:
    def handler(_: httpx.Request) -> httpx.Response:
        raise AssertionError("network must not be reached")

    with pytest.raises(ToolApprovalRequiredError):
        await mcp_client(POLICY, handler).call_tool("search/write", {})


async def test_approval_required_tool_fails_workflow_on_first_attempt() -> None:
    model = CountingHandler(model_returning(raw_call("call_w", "search/write", {"x": 1})))
    http = httpx.AsyncClient(transport=httpx.MockTransport(model))
    tool_calls = CountingHandler(lambda r: httpx.Response(500))
    mcp = McpClient(
        {"search": "http://search.svc/mcp"},
        POLICY,
        "orchestrator",
        httpx.AsyncClient(transport=httpx.MockTransport(tool_calls)),
    )
    acts = AgentActivities(
        ModelClient(CONFIG, http), mcp, A2AClient(http), "orchestrator", policy=POLICY
    )
    result, failures = await run_real_activities(acts)
    assert result.status == "failed"
    assert failures == [(RETRY_STATE_NON_RETRYABLE_FAILURE, "ToolApprovalRequiredError")]
    assert tool_calls.calls == 0


def test_new_errors_are_non_retryable_and_exported() -> None:
    import agent_sdk

    non_retryable = RETRY.non_retryable_error_types or []
    assert "ToolApprovalRequiredError" in non_retryable
    assert "UnknownPeerError" in non_retryable
    assert agent_sdk.ToolApprovalRequiredError is ToolApprovalRequiredError
    assert agent_sdk.UnknownPeerError is UnknownPeerError


class FakeHandle:
    async def describe(self) -> Any:
        raise LookupError


class FakeTemporalClient:
    def __init__(self) -> None:
        self.kwargs: dict[str, Any] = {}

    async def start_workflow(self, *args: Any, **kwargs: Any) -> None:
        self.kwargs = kwargs

    def get_workflow_handle(self, *args: Any, **kwargs: Any) -> Any:
        raise AssertionError


async def test_deadline_sets_workflow_execution_timeout(monkeypatch: pytest.MonkeyPatch) -> None:
    async def not_found(self: Any, task_id: UUID) -> None:
        return None

    monkeypatch.setattr(TemporalTaskBackend, "get", not_found)
    client = FakeTemporalClient()
    backend = TemporalTaskBackend(client, "orchestrator")  # type: ignore[arg-type]

    request = make_request()
    await backend.send(request)
    assert client.kwargs["execution_timeout"] is None

    request = request.model_copy(
        update={"budget": TaskBudget(max_tokens=10, max_turns=2, deadline_ms=1500)}
    )
    await backend.send(request)
    assert client.kwargs["execution_timeout"] == timedelta(milliseconds=1500)


async def test_max_completion_tokens_sent_only_when_given() -> None:
    seen: list[JsonObject] = []

    def handler(request: httpx.Request) -> httpx.Response:
        seen.append(json.loads(request.content))
        return httpx.Response(200, json=completion())

    client = ModelClient(CONFIG, httpx.AsyncClient(transport=httpx.MockTransport(handler)))
    await client.complete("fast", [], max_completion_tokens=123)
    await client.complete("fast", [])
    assert seen[0]["max_completion_tokens"] == 123
    assert "max_completion_tokens" not in seen[1]
