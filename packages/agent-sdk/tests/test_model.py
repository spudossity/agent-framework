import json
from typing import Any

import httpx
import pytest
from agent_sdk.model import (
    ModelClient,
    ModelConfig,
    ModelError,
    ModelNonRetryableError,
    ModelRetryableError,
    UnknownModelAliasError,
)
from opentelemetry.sdk.trace.export.in_memory_span_exporter import InMemorySpanExporter

CONFIG = ModelConfig(
    endpoint="https://foundry.example/openai/v1/",
    api_key="secret",
    deployments={"fast": "gpt-fast", "reasoning": "gpt-reason", "cheap": "gpt-mini"},
)


def completion(text: str = "hi", tool_calls: list[dict[str, Any]] | None = None) -> dict[str, Any]:
    message: dict[str, object] = {"role": "assistant", "content": text}
    if tool_calls:
        message["tool_calls"] = tool_calls
    return {
        "choices": [{"message": message}],
        "usage": {"prompt_tokens": 12, "completion_tokens": 7},
    }


@pytest.mark.parametrize(
    ("alias", "deployment"),
    [("fast", "gpt-fast"), ("reasoning", "gpt-reason"), ("cheap", "gpt-mini")],
)
async def test_alias_resolves_and_sends_api_key(alias: str, deployment: str) -> None:
    seen: list[httpx.Request] = []

    def handler(request: httpx.Request) -> httpx.Response:
        seen.append(request)
        return httpx.Response(200, json=completion())

    client = ModelClient(CONFIG, httpx.AsyncClient(transport=httpx.MockTransport(handler)))
    result = await client.complete(alias, [{"role": "user", "content": "x"}])  # type: ignore[arg-type]

    req = seen[0]
    assert str(req.url) == "https://foundry.example/openai/v1/chat/completions"
    assert req.headers["api-key"] == "secret"
    assert json.loads(req.content)["model"] == deployment
    assert (result.input_tokens, result.output_tokens) == (12, 7)
    assert result.is_final and result.output == {"text": "hi"}


async def test_bearer_auth_and_api_version() -> None:
    seen: list[httpx.Request] = []

    def handler(request: httpx.Request) -> httpx.Response:
        seen.append(request)
        return httpx.Response(200, json=completion())

    cfg = CONFIG.model_copy(update={"auth_mode": "bearer", "api_version": "2024-05-01"})
    client = ModelClient(cfg, httpx.AsyncClient(transport=httpx.MockTransport(handler)))
    await client.complete("fast", [])
    assert seen[0].headers["authorization"] == "Bearer secret"
    assert "api-key" not in seen[0].headers
    assert seen[0].url.params["api-version"] == "2024-05-01"


async def test_unconfigured_alias_fails_before_http() -> None:
    cfg = CONFIG.model_copy(update={"deployments": {"fast": "gpt-fast"}})
    client = ModelClient(
        cfg, httpx.AsyncClient(transport=httpx.MockTransport(lambda r: httpx.Response(500)))
    )
    with pytest.raises(UnknownModelAliasError):
        await client.complete("cheap", [])


async def test_tool_calls_parsed_and_genai_span_attributes(
    spans: InMemorySpanExporter,
) -> None:
    calls = [{"id": "1", "function": {"name": "search/query", "arguments": '{"q": "a"}'}}]

    def handler(_: httpx.Request) -> httpx.Response:
        return httpx.Response(200, json=completion("", calls))

    client = ModelClient(CONFIG, httpx.AsyncClient(transport=httpx.MockTransport(handler)))
    result = await client.complete("reasoning", [], agent_name="orchestrator")
    assert not result.is_final
    assert result.tool_calls[0].tool == "search/query"
    assert result.tool_calls[0].arguments == {"q": "a"}

    (span,) = spans.get_finished_spans()
    attrs = dict(span.attributes or {})
    assert attrs["gen_ai.system"] == "az.ai.inference"
    assert attrs["gen_ai.request.model"] == "gpt-reason"
    assert attrs["gen_ai.usage.input_tokens"] == 12
    assert attrs["gen_ai.usage.output_tokens"] == 7
    assert attrs["agent.name"] == "orchestrator"


def test_config_from_env() -> None:
    cfg = ModelConfig.from_env(
        {
            "FOUNDRY_ENDPOINT": "https://f",
            "FOUNDRY_API_KEY": "k",
            "MODEL_ALIAS_FAST": "a",
            "MODEL_ALIAS_CHEAP": "c",
        }
    )
    assert cfg.deployments == {"fast": "a", "cheap": "c"}
    assert cfg.auth_mode == "api-key"


@pytest.mark.parametrize(
    ("status", "error", "retryable"),
    [
        (400, ModelNonRetryableError, False),
        (401, ModelNonRetryableError, False),
        (404, ModelNonRetryableError, False),
        (408, ModelRetryableError, True),
        (429, ModelRetryableError, True),
        (503, ModelRetryableError, True),
    ],
)
async def test_error_status_maps_to_retry_class(
    status: int, error: type[ModelError], retryable: bool
) -> None:
    client = ModelClient(
        CONFIG, httpx.AsyncClient(transport=httpx.MockTransport(lambda r: httpx.Response(status)))
    )
    with pytest.raises(error) as err:
        await client.complete("fast", [])
    assert err.value.status_code == status
    assert err.value.retryable is retryable


def test_api_key_is_secret() -> None:
    assert "secret" not in repr(CONFIG)
