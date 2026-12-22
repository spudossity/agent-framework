from typing import Annotated, Any, Literal
from uuid import UUID

from pydantic import BaseModel, ConfigDict, Field

type JsonObject = dict[str, Any]
type ModelAlias = Literal["fast", "reasoning", "cheap"]

NonNegativeInt = Annotated[int, Field(ge=0)]
PositiveInt = Annotated[int, Field(gt=0)]


class Contract(BaseModel):
    model_config = ConfigDict(extra="forbid", frozen=True)


class AgentSkill(Contract):
    id: str
    name: str
    description: str = ""
    tags: list[str] = Field(default_factory=list)
    input_schema: JsonObject = Field(default_factory=dict)
    output_schema: JsonObject = Field(default_factory=dict)


class AgentCapabilities(Contract):
    streaming: bool = False
    push_notifications: bool = False


class AgentExtensions(Contract):
    task_queue: str


class AgentCard(Contract):
    name: str
    description: str = ""
    url: str
    version: str
    skills: list[AgentSkill] = Field(default_factory=list)
    capabilities: AgentCapabilities = Field(default_factory=AgentCapabilities)
    extensions: AgentExtensions


class TaskBudget(Contract):
    max_tokens: PositiveInt
    max_turns: PositiveInt
    deadline_ms: PositiveInt | None = None


class TaskUsage(Contract):
    input_tokens: NonNegativeInt = 0
    output_tokens: NonNegativeInt = 0
    tool_calls: NonNegativeInt = 0
    duration_ms: NonNegativeInt = 0

    @property
    def total_tokens(self) -> int:
        return self.input_tokens + self.output_tokens

    def add_model_turn(self, input_tokens: int, output_tokens: int) -> "TaskUsage":
        return self.model_copy(
            update={
                "input_tokens": self.input_tokens + input_tokens,
                "output_tokens": self.output_tokens + output_tokens,
            }
        )

    def add_tool_call(self) -> "TaskUsage":
        return self.model_copy(update={"tool_calls": self.tool_calls + 1})


class AgentTaskRequest(Contract):
    task_id: UUID
    parent_task_id: UUID | None = None
    caller_agent: str
    skill_id: str
    input: JsonObject = Field(default_factory=dict)
    budget: TaskBudget
    traceparent: str | None = None
    model: ModelAlias = "fast"


class TaskError(Contract):
    code: str
    message: str
    retryable: bool = False


type TaskStatus = Literal["running", "completed", "failed", "canceled", "waiting_approval"]


class AgentTaskResult(Contract):
    task_id: UUID
    status: TaskStatus
    output: JsonObject | None = None
    error: TaskError | None = None
    usage: TaskUsage = Field(default_factory=TaskUsage)


class AgentToolRules(Contract):
    allow_tools: list[str] = Field(default_factory=list)
    require_approval: list[str] = Field(default_factory=list)


class ToolPolicy(Contract):
    agents: dict[str, AgentToolRules] = Field(default_factory=dict)

    def is_allowed(self, agent: str, tool: str) -> bool:
        rules = self.agents.get(agent)
        return rules is not None and tool in rules.allow_tools

    def requires_approval(self, agent: str, tool: str) -> bool:
        rules = self.agents.get(agent)
        return rules is not None and tool in rules.require_approval


class ToolCall(Contract):
    call_id: str
    tool: str
    arguments: JsonObject = Field(default_factory=dict)


class Delegation(Contract):
    call_id: str
    peer: str
    request: AgentTaskRequest


class ToolResult(Contract):
    tool: str
    content: list[JsonObject] = Field(default_factory=list)
    is_error: bool = False


class ModelTurnResult(Contract):
    text: str | None = None
    tool_calls: list[ToolCall] = Field(default_factory=list)
    delegations: list[Delegation] = Field(default_factory=list)
    output: JsonObject | None = None
    input_tokens: NonNegativeInt = 0
    output_tokens: NonNegativeInt = 0

    @property
    def is_final(self) -> bool:
        return not self.tool_calls and not self.delegations
