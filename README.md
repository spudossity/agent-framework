# agent-framework

Multi-agent framework (Temporal + A2A + MCP) for spudossity.

## Layout

- `packages/agent-sdk/`: shared contracts, `AgentRunWorkflow` and activities, A2A server/client, MCP Streamable HTTP client, Microsoft Foundry `ModelClient`, OTel wiring.

## Develop

```sh
uv sync
uv run ruff check . && uv run ruff format --check .
uv run mypy packages/agent-sdk/src packages/agent-sdk/tests
uv run pytest
```

## agent-sdk

- Contracts (`agent_sdk.contracts`): `AgentCard`, `AgentSkill`, `AgentTaskRequest`, `AgentTaskResult`, `TaskBudget`, `TaskUsage`, `ToolPolicy`.
- Workflow (`agent_sdk.temporal`): `AgentRunWorkflow` loops model -> tool/delegate -> observe and stops on `budget.max_turns`, `budget.max_tokens`, or cancellation. Activities: `InvokeModelActivity`, `InvokeToolActivity`, `DelegateAgentActivity`.
- A2A server (`agent_sdk.server`): `GET /.well-known/agent-card.json`, `POST /a2a` (`tasks/send`, `tasks/get`, `tasks/cancel`), `GET /healthz`, `GET /readyz`. Tasks map to `AgentRunWorkflow` on task queue `agent.<name>` with `workflow_id = task_id` and `REJECT_DUPLICATE`, so a repeated `task_id` never starts a second run.
- Model (`agent_sdk.model`): Foundry chat completions with aliases `fast`, `reasoning`, `cheap` from `MODEL_ALIAS_*`, endpoint/key from `FOUNDRY_ENDPOINT` / `FOUNDRY_API_KEY` (ESO-synced), `FOUNDRY_AUTH_MODE=bearer` for `Authorization: Bearer`.
- Telemetry (`agent_sdk.telemetry`): W3C `traceparent` helpers and GenAI span attributes. OTLP gRPC export is enabled when `OTEL_EXPORTER_OTLP_ENDPOINT` is set.
