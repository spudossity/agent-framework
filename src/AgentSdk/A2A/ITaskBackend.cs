using AgentSdk.Contracts;

namespace AgentSdk.A2A;

public interface ITaskBackend
{
    Task<AgentTaskResult> SendAsync(AgentTaskRequest request, CancellationToken cancellationToken = default);

    Task<AgentTaskResult?> GetAsync(Guid taskId, CancellationToken cancellationToken = default);

    Task<AgentTaskResult?> CancelAsync(Guid taskId, CancellationToken cancellationToken = default);

    Task<bool> ReadyAsync(CancellationToken cancellationToken = default);
}
