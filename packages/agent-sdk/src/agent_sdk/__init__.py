"""Shared SDK for spudossity agents: contracts, Temporal workflow, A2A, MCP, Foundry, OTel."""

from typing import TYPE_CHECKING, Any

if TYPE_CHECKING:
    from agent_sdk.mcp import ToolApprovalRequiredError, ToolNotAllowedError
    from agent_sdk.model import (
        ModelError,
        ModelNonRetryableError,
        ModelRetryableError,
        UnknownModelAliasError,
    )
    from agent_sdk.temporal import UnknownPeerError

__all__ = [
    "ToolApprovalRequiredError",
    "ModelError",
    "ModelNonRetryableError",
    "ModelRetryableError",
    "ToolNotAllowedError",
    "UnknownModelAliasError",
    "UnknownPeerError",
]

_EXPORTS = {
    "ToolApprovalRequiredError": "agent_sdk.mcp",
    "ToolNotAllowedError": "agent_sdk.mcp",
    "ModelError": "agent_sdk.model",
    "ModelNonRetryableError": "agent_sdk.model",
    "ModelRetryableError": "agent_sdk.model",
    "UnknownModelAliasError": "agent_sdk.model",
    "UnknownPeerError": "agent_sdk.temporal",
}


def __getattr__(name: str) -> Any:
    module = _EXPORTS.get(name)
    if module is None:
        raise AttributeError(f"module 'agent_sdk' has no attribute {name!r}")
    from importlib import import_module

    return getattr(import_module(module), name)
