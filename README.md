# agent-framework

Multi-agent framework (Temporal + A2A + MCP) for spudossity, written in .NET 10 (C#).

## Layout

- `src/AgentSdk/`: shared contracts, `AgentRunWorkflow` and activities, A2A server/client, MCP client, Microsoft Foundry model client, OTel wiring.
  - `Contracts/`: `AgentCard`, `AgentSkill`, `AgentTaskRequest`, `AgentTaskResult`, `TaskBudget`, `TaskUsage`, `ToolPolicy`, `ToolCall`, `Delegation`, typed exceptions, strict snake_case JSON defaults.
  - `Temporal/`: `AgentRunWorkflow` loops model -> tool/delegate -> observe and stops on `budget.max_turns`, `budget.max_tokens`, or cancellation. Activities: `InvokeModelActivity`, `InvokeToolActivity`, `DelegateAgentActivity`.
  - `A2A/`: `MapAgentA2A` serves `GET /.well-known/agent-card.json`, `POST /a2a` (`tasks/send`, `tasks/get`, `tasks/cancel`), `GET /healthz`, `GET /readyz`. Tasks map to `AgentRunWorkflow` on task queue `agent.<name>` with `workflow_id = agent:{agentName}:{task_id}` and `RejectDuplicate`, so a repeated `task_id` never starts a second run. Each run is indexed by the `Keyword` Search Attributes `AgentName`, `UserId`, `SessionId`, `ParentTaskId`, and `SkillId` (null or empty values are omitted). `deadline_ms` sets the workflow execution timeout.
  - `Mcp/`: official MCP C# SDK over Streamable HTTP, `ToolPolicy` enforced before any network call, bearer token from a provider or projected token file re-read per request.
  - `Model/`: Foundry chat completions with aliases `fast`, `reasoning`, `cheap` from `MODEL_ALIAS_*`, endpoint/key from `FOUNDRY_ENDPOINT` / `FOUNDRY_API_KEY`, `FOUNDRY_AUTH_MODE=bearer` for `Authorization: Bearer`.
  - `Observability/`: `ActivitySource("spudossity.agent_sdk")`, W3C `traceparent` helpers and GenAI span attributes. OTLP export is enabled when `OTEL_EXPORTER_OTLP_ENDPOINT` is set.
- `tests/AgentSdk.Tests/`: xUnit behavior tests.

## Develop

```sh
dotnet restore
dotnet format --verify-no-changes
dotnet build -c Release --no-restore
dotnet test -c Release --no-build
```
