from uuid import UUID

from agent_sdk.contracts import AgentTaskRequest, AgentTaskResult, TaskError


class FakeBackend:
    def __init__(self) -> None:
        self.tasks: dict[UUID, AgentTaskResult] = {}
        self.starts = 0
        self.finish_immediately = False

    async def send(self, request: AgentTaskRequest) -> AgentTaskResult:
        if request.task_id not in self.tasks:
            self.starts += 1
            status = "completed" if self.finish_immediately else "running"
            self.tasks[request.task_id] = AgentTaskResult.model_validate(
                {"task_id": request.task_id, "status": status}
            )
        return self.tasks[request.task_id]

    async def get(self, task_id: UUID) -> AgentTaskResult | None:
        return self.tasks.get(task_id)

    async def cancel(self, task_id: UUID) -> AgentTaskResult | None:
        current = self.tasks.get(task_id)
        if current is None:
            return None
        if current.status == "running":
            current = AgentTaskResult(
                task_id=task_id,
                status="canceled",
                error=TaskError(code="canceled", message="task canceled"),
            )
            self.tasks[task_id] = current
        return current

    async def ready(self) -> bool:
        return True
