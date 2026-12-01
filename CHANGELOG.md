# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [0.1.0] - 2026-12-01

### Added
- `OpenAiCompatibleProvider` with `ExtraBodyParameters`, timeout handling, and exponential-backoff `RetryPolicy` (408/429/5xx + `Retry-After`).
- `ToolRegistry` and `JsonSchemaGenerator` supporting `[AgentTool]`, `[ToolParam]`, delegates, `IAgentTool`, sync/async execution, enums, collections, defaults, and `CancellationToken` injection.
- `AgentClient` autonomous tool-calling loop with `MaxToolIterations`, `Tool Result Guard`, errors-as-data handling, `IMainThreadDispatcher` marshaling, and KV-cache friendly 4-block request assembly.
- `AgentSession` with `SemaphoreSlim` thread-safety and JSON `Serialize()` / `Deserialize()`.
- `ISkillProvider` (`FileSkillProvider` for `SKILL.md` YAML frontmatter, `InMemorySkillProvider`, `CompositeSkillProvider`) and built-in `load_skill` tool.
- `IContextProvider` for transient live state injection at the tail of each LLM request.
- `ITokenCounter` (`HeuristicTokenCounter`, `LlamaCppTokenCounter` using `/tokenize` with automatic fallback) and API `usage` prioritization.
- `ContextCompactor` with hysteresis thresholds, optional dedicated `SummarizationProvider`, and safe boundary detection that preserves `assistant (tool_calls)` / `tool` pairs.
- Observability via `IAgentObserver` and `AgentClient` events, plus `IAgentLogger` adapter.
- Unit tests and optional live `llama.cpp` integration test in `ModAgent.Tests`.
