import os
from collections.abc import Mapping, Sequence
from typing import Any, Literal

import httpx
from opentelemetry.trace import SpanKind
from pydantic import BaseModel, SecretStr

from agent_sdk import telemetry as tel
from agent_sdk.contracts import Delegation, JsonObject, ModelAlias, ModelTurnResult, ToolCall

type AuthMode = Literal["api-key", "bearer"]

_ALIAS_ENV: dict[ModelAlias, str] = {
    "fast": "MODEL_ALIAS_FAST",
    "reasoning": "MODEL_ALIAS_REASONING",
    "cheap": "MODEL_ALIAS_CHEAP",
}


class ModelConfig(BaseModel):
    endpoint: str
    api_key: SecretStr
    deployments: dict[ModelAlias, str]
    auth_mode: AuthMode = "api-key"
    api_version: str | None = None
    timeout_s: float = 60.0

    @classmethod
    def from_env(cls, env: Mapping[str, str] | None = None) -> "ModelConfig":
        env = os.environ if env is None else env
        deployments: dict[ModelAlias, str] = {
            alias: env[var] for alias, var in _ALIAS_ENV.items() if var in env
        }
        auth_mode: AuthMode = "bearer" if env.get("FOUNDRY_AUTH_MODE") == "bearer" else "api-key"
        return cls(
            endpoint=env["FOUNDRY_ENDPOINT"],
            api_key=env["FOUNDRY_API_KEY"],
            deployments=deployments,
            auth_mode=auth_mode,
            api_version=env.get("FOUNDRY_API_VERSION"),
        )


class UnknownModelAliasError(ValueError):
    pass


class ModelError(Exception):
    retryable: bool

    def __init__(self, status_code: int, message: str) -> None:
        super().__init__(f"Foundry returned HTTP {status_code}: {message}")
        self.status_code = status_code


class ModelNonRetryableError(ModelError):
    retryable = False


class ModelRetryableError(ModelError):
    retryable = True


def raise_for_model_status(response: httpx.Response) -> None:
    status = response.status_code
    if status < 400:
        return
    retryable = status in (408, 429) or status >= 500
    cls = ModelRetryableError if retryable else ModelNonRetryableError
    raise cls(status, response.reason_phrase)


class ModelClient:
    """OpenAI-compatible chat completions client for Microsoft Foundry."""

    def __init__(self, config: ModelConfig, http: httpx.AsyncClient | None = None) -> None:
        self._config = config
        self._http = http or httpx.AsyncClient(timeout=config.timeout_s)

    def resolve(self, alias: ModelAlias) -> str:
        try:
            return self._config.deployments[alias]
        except KeyError:
            raise UnknownModelAliasError(f"no deployment configured for alias {alias!r}") from None

    def _headers(self) -> dict[str, str]:
        key = self._config.api_key.get_secret_value()
        if self._config.auth_mode == "bearer":
            return {"Authorization": f"Bearer {key}"}
        return {"api-key": key}

    async def complete(
        self,
        alias: ModelAlias,
        messages: Sequence[JsonObject],
        *,
        tools: Sequence[JsonObject] | None = None,
        agent_name: str | None = None,
        max_completion_tokens: int | None = None,
    ) -> ModelTurnResult:
        deployment = self.resolve(alias)
        body: dict[str, Any] = {"model": deployment, "messages": list(messages)}
        if tools:
            body["tools"] = list(tools)
        if max_completion_tokens is not None:
            body["max_completion_tokens"] = max_completion_tokens
        params = {"api-version": self._config.api_version} if self._config.api_version else None
        url = self._config.endpoint.rstrip("/") + "/chat/completions"
        with tel.tracer().start_as_current_span("chat", kind=SpanKind.CLIENT) as span:
            span.set_attribute(tel.GEN_AI_SYSTEM, "az.ai.inference")
            span.set_attribute(tel.GEN_AI_OPERATION_NAME, "chat")
            span.set_attribute(tel.GEN_AI_REQUEST_MODEL, deployment)
            if agent_name:
                span.set_attribute(tel.AGENT_NAME, agent_name)
            response = await self._http.post(
                url,
                params=params,
                json=body,
                headers=tel.inject_traceparent(self._headers()),
            )
            raise_for_model_status(response)
            result = parse_completion(response.json())
            span.set_attribute(tel.GEN_AI_USAGE_INPUT_TOKENS, result.input_tokens)
            span.set_attribute(tel.GEN_AI_USAGE_OUTPUT_TOKENS, result.output_tokens)
            return result


def parse_completion(payload: JsonObject) -> ModelTurnResult:
    import json

    choice = payload["choices"][0]
    message: JsonObject = choice.get("message") or {}
    tool_calls: list[ToolCall] = []
    delegations: list[Delegation] = []
    for raw in message.get("tool_calls") or []:
        fn = raw["function"]
        args = json.loads(fn.get("arguments") or "{}")
        if fn["name"] == "delegate_agent":
            delegations.append(Delegation.model_validate({**args, "call_id": raw["id"]}))
        else:
            tool_calls.append(ToolCall(call_id=raw["id"], tool=fn["name"], arguments=args))
    usage: JsonObject = payload.get("usage") or {}
    text = message.get("content")
    return ModelTurnResult(
        text=text,
        tool_calls=tool_calls,
        delegations=delegations,
        output={"text": text} if text is not None and not tool_calls and not delegations else None,
        input_tokens=int(usage.get("prompt_tokens", 0)),
        output_tokens=int(usage.get("completion_tokens", 0)),
    )
