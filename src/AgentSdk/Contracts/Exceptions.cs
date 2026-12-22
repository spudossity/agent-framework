namespace AgentSdk.Contracts;

public class ModelException : Exception
{
    public ModelException(int statusCode, string message)
        : base($"Foundry returned HTTP {statusCode}: {message}")
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }

    public virtual bool Retryable => false;
}

public sealed class ModelNonRetryableException : ModelException
{
    public ModelNonRetryableException(int statusCode, string message)
        : base(statusCode, message)
    {
    }
}

public sealed class ModelRetryableException : ModelException
{
    public ModelRetryableException(int statusCode, string message)
        : base(statusCode, message)
    {
    }

    public override bool Retryable => true;
}

public sealed class UnknownModelAliasException : Exception
{
    public UnknownModelAliasException(ModelAlias alias)
        : base($"no deployment configured for alias '{alias}'")
    {
        Alias = alias;
    }
    public ModelAlias Alias { get; }
}

public class ToolAccessException : Exception
{
    public ToolAccessException(string agent, string tool, string message)
        : base(message)
    {
        Agent = agent;
        Tool = tool;
    }

    public string Agent { get; }

    public string Tool { get; }
}

public sealed class ToolNotAllowedException : ToolAccessException
{
    public ToolNotAllowedException(string agent, string tool)
        : base(agent, tool, $"agent '{agent}' is not allowed to call tool '{tool}'")
    {
    }
}

public sealed class ToolApprovalRequiredException : ToolAccessException
{
    public ToolApprovalRequiredException(string agent, string tool)
        : base(agent, tool, $"agent '{agent}' needs approval to call tool '{tool}'")
    {
    }
}

public sealed class UnknownPeerException : Exception
{
    public UnknownPeerException(string peer)
        : base($"peer '{peer}' is not in the delegation allowlist")
    {
        Peer = peer;
    }

    public string Peer { get; }
}

public sealed class DelegationBudgetExhaustedException : Exception
{
    public DelegationBudgetExhaustedException()
        : base("parent budget exhausted before delegation")
    {
    }
}

public sealed class McpException : Exception
{
    public McpException(string message)
        : base(message)
    {
    }

    public McpException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

public sealed class A2AException : Exception
{
    public A2AException(int code, string message)
        : base($"A2A error {code}: {message}")
    {
        Code = code;
    }

    public int Code { get; }
}

public sealed class SessionConflictException : Exception
{
    public SessionConflictException(long expectedVersion, long actualVersion)
        : base($"session version conflict: expected {expectedVersion}, found {actualVersion}")
    {
        ExpectedVersion = expectedVersion;
        ActualVersion = actualVersion;
    }

    public long ExpectedVersion { get; }

    public long ActualVersion { get; }
}

public sealed class SessionStoreNotConfiguredException : Exception
{
    public SessionStoreNotConfiguredException()
        : base("session store is not configured")
    {
    }
}
