"""Shared SDK for spudossity agents: contracts, Temporal workflow, A2A, MCP, Foundry, OTel."""

from typing import TYPE_CHECKING, Any

if TYPE_CHECKING:
    from agent_sdk.mcp import ToolNotAllowedError
    from agent_sdk.model import (
        ModelError,
        ModelNonRetryableError,
        ModelRetryableError,
        UnknownModelAliasError,
    )

__all__ = [
    "ModelError",
    "ModelNonRetryableError",
    "ModelRetryableError",
    "ToolNotAllowedError",
    "UnknownModelAliasError",
]

_EXPORTS = {
    "ToolNotAllowedError": "agent_sdk.mcp",
    "ModelError": "agent_sdk.model",
    "ModelNonRetryableError": "agent_sdk.model",
    "ModelRetryableError": "agent_sdk.model",
    "UnknownModelAliasError": "agent_sdk.model",
}


def __getattr__(name: str) -> Any:
    module = _EXPORTS.get(name)
    if module is None:
        raise AttributeError(f"module 'agent_sdk' has no attribute {name!r}")
    from importlib import import_module

    return getattr(import_module(module), name)
