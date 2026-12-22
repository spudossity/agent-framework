from uuid import uuid4

import httpx
import pytest
from agent_sdk.a2a_client import A2AClient
from agent_sdk.contracts import AgentTaskRequest, AgentTaskResult
from agent_sdk.mcp import McpClient
from agent_sdk.model import ModelClient, ModelConfig
from agent_sdk.temporal import AgentActivities, AgentRunWorkflow
from conftest import make_request
from temporalio.contrib.pydantic import pydantic_data_converter
from temporalio.testing import WorkflowEnvironment
from temporalio.worker import Worker
from test_mcp import POLICY

CONFIG = ModelConfig(
    endpoint="https://foundry.example/v1",
    api_key="secret",
    deployments={"fast": "gpt-fast"},
)

OK = {
    "choices": [{"message": {"role": "assistant", "content": "done"}}],
    "usage": {"prompt_tokens": 3, "completion_tokens": 2},
}


async def run_with_statuses(statuses: list[int]) -> tuple[AgentTaskResult, int]:
    calls = 0

    def handler(_: httpx.Request) -> httpx.Response:
        nonlocal calls
        status = statuses[min(calls, len(statuses) - 1)]
        calls += 1
        if status == 200:
            return httpx.Response(200, json=OK)
        return httpx.Response(status, json={"error": "boom"})

    http = httpx.AsyncClient(transport=httpx.MockTransport(handler))
    mcp = McpClient({"search": "http://search.svc/mcp"}, POLICY, "orchestrator", http)
    acts = AgentActivities(
        ModelClient(CONFIG, http), mcp, A2AClient(http), "orchestrator", policy=POLICY
    )
    request: AgentTaskRequest = make_request(task_id=uuid4())
    queue = f"q-{uuid4()}"
    async with (
        await WorkflowEnvironment.start_time_skipping(
            data_converter=pydantic_data_converter
        ) as env,
        Worker(
            env.client,
            task_queue=queue,
            workflows=[AgentRunWorkflow],
            activities=acts.all(),
        ),
    ):
        result = await env.client.execute_workflow(
            AgentRunWorkflow.run, request, id=str(request.task_id), task_queue=queue
        )
    return result, calls


@pytest.mark.parametrize("status", [400, 401, 403, 404])
async def test_non_retryable_model_errors_fail_on_first_attempt(status: int) -> None:
    result, calls = await run_with_statuses([status])
    assert calls == 1
    assert result.status == "failed"
    assert result.error is not None and result.error.code == "activity_failed"


@pytest.mark.parametrize("status", [408, 429, 500, 503])
async def test_retryable_model_errors_retry_and_succeed(status: int) -> None:
    result, calls = await run_with_statuses([status, 200])
    assert calls == 2
    assert result.status == "completed"


async def test_retryable_model_error_gives_up_after_max_attempts() -> None:
    result, calls = await run_with_statuses([503])
    assert calls == 3
    assert result.status == "failed"
