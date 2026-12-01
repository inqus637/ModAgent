# AGENTS.md

## Commands (Verified)
- Build (`Release`, `TreatWarningsAsErrors=true`):
  - `/home/inqus/.dotnet/dotnet build -c Release --no-restore`
- Format check (`.editorconfig` compliance):
  - `/home/inqus/.dotnet/dotnet format --verify-no-changes --no-restore`
- Single test (prefer during iteration instead of full suite):
  - `/home/inqus/.dotnet/dotnet test -c Release --no-build --filter "FullyQualifiedName=ModAgent.Tests.<ClassName>.<MethodName>"`
- Full test suite (`35` unit tests; live `llama.cpp` test is a no-op unless `MODAGENT_LLAMACPP_URL` is set):
  - `/home/inqus/.dotnet/dotnet test -c Release --no-build`
- NuGet package check:
  - `/home/inqus/.dotnet/dotnet pack src/ModAgent/ModAgent.csproj -c Release --no-build -o /tmp/modagent_pack`
- Shell note:
  - If `dotnet` is already on `PATH`, use `dotnet` instead of `/home/inqus/.dotnet/dotnet`.
  - In offline/sandboxed shells, always pass `--no-restore`; run `dotnet restore` outside the sandbox only when dependencies change.

## Architecture & Boundaries
- `src/ModAgent` targets `netstandard2.0` (`LangVersion` 9.0, `Nullable` enabled) for `.NET Framework 4.7.2`, Unity Mono (RimWorld, Bannerlord), and `.NET 8+`.
- `AgentClient` (`src/ModAgent/AgentClient.cs`):
  - Orchestrates the tool-calling loop, session lock acquisition, `LlmRequestTelemetry`, `ToolResultTruncator`, `load_skill`, and compaction.
- `OpenAiCompatibleProvider` (`src/ModAgent/Providers/OpenAiCompatibleProvider.cs`):
  - Owns `/v1/chat/completions` serialization (`tool_choice`, `ExtraBodyParameters`), cancellable HTTP stream reading, and retry handling.
- `ToolRegistry` (`src/ModAgent/Tools/ToolRegistry.cs`) & `JsonSchemaGenerator`:
  - Own `[AgentTool]` / `[ToolParam]` reflection, delegate/`IAgentTool` registration, schema generation, and parameter binding.
- `ContextCompactor` (`src/ModAgent/Compaction/ContextCompactor.cs`):
  - Owns two-stage compaction: oldest-first soft pruning of `role="tool"` bodies, then hysteresis LLM summarization.
- `ISkillProvider` & `LoadSkillTool` (`src/ModAgent/Skills/`):
  - Own Progressive Disclosure (`SKILL.md` YAML frontmatter + on-demand `load_skill`).
- `ITokenCounter` (`src/ModAgent/Tokens/`) & `AgentSession` (`src/ModAgent/AgentSession.cs`):
  - Own heuristic + `/tokenize` counting, API `usage` tracking, and thread-safe JSON Save/Load.
- `tests/ModAgent.Tests` targets `net8.0` and uses HTTP/provider/dispatcher fakes (`TestDoubles.cs`) with no network calls.

## Rules & Gotchas
- **Zero dependency bloat:**
  - `src/ModAgent/ModAgent.csproj` MUST reference only `Newtonsoft.Json` (`13.0.3`) and built-in `System.Net.Http`.
  - NEVER add `System.Text.Json`, `System.Memory`, `System.Buffers`, `Microsoft.Bcl.AsyncInterfaces`, or polyfill packages.
- **Zero engine coupling:**
  - NEVER reference `UnityEngine`, `Verse`, `TaleWorlds`, or any game assemblies inside `src/ModAgent`.
  - Communicate with host games exclusively via `IMainThreadDispatcher`, `IContextProvider`, `IAgentObserver`, and `IAgentLogger`.
- **`netstandard2.0` C# surface only:**
  - NEVER use `init`, `required`, `record`, `Index`/`Range`, `IAsyncEnumerable`, `Random.Shared`, `HashCode.Combine`, or default interface implementations (DIMs) in `src/ModAgent`.
- **Mono / `net472` HTTP cancellation:**
  - Always send with `HttpCompletionOption.ResponseHeadersRead` and read bodies via `ReadAsStreamAsync()` + `CopyToAsync(..., cancellationToken)` with `HttpContent` disposal registered on cancellation.
  - NEVER revert to `ReadAsStringAsync()` without a `CancellationToken`.
  - Preserve separate handling for caller `cancellationToken` (`OperationCanceledException`, never retried) vs `timeoutCts` (`LlmException` with `HttpStatusCode.RequestTimeout`), including `ObjectDisposedException` and `IOException` on Mono socket aborts.
- **Timeout retry separation:**
  - Keep `RetryPolicy.RetryOnTimeout = false` by default and exclude HTTP `408` from default `RetryableStatusCodes` so long LLM timeouts do not multiply across `MaxRetries + 1` attempts.
- **Explicit `tool_choice`:**
  - `OpenAiCompatibleProvider.BuildRequestJson` emits `tool_choice` (`request.ToolChoice ?? options.DefaultToolChoice`) only when `request.Tools` is non-empty; NEVER emit `tool_choice` when `tools` is omitted.
- **KV-cache prompt ordering:**
  - Never reorder the 4 request blocks in `AgentClient.BuildLlmRequestAsync`:
    1. Static `SystemPrompt` + alphabetically sorted skills catalog.
    2. Alphabetically sorted tool schemas + `tool_choice`.
    3. `Summary` + append-only `History`.
    4. Transient `IContextProvider` live state at the tail (never saved to `AgentSession.History`).
- **Two-stage compaction safety:**
  - Soft pruning (`SoftPruneOldToolResultsAsync`) must walk oldest-first and protect the latest `PreserveRecentToolGroups` group(s).
  - LLM summarization (`FindSafeCutIndex`) must NEVER split an `assistant (tool_calls)` message from its `tool` results.
- **Session concurrency & serialization:**
  - Guard all `AgentSession` mutations with `AcquireLockAsync` or non-blocking `TryAcquireLock` (`ThrowIfSessionBusy` throws `AgentSessionBusyException` instead of queuing on `SemaphoreSlim`).
  - Preserve `[OnDeserialized]` `OrdinalIgnoreCase` restoration for `ActivatedSkills`.
- **Tool execution & guardrails:**
  - Omit `CancellationToken` from generated JSON schemas and inject it at invocation; unwrap `TargetInvocationException`.
  - Dispatch `RunOnMainThread = true` via `IMainThreadDispatcher`, convert tool exceptions to `"Error: ..."` data, and honor `ToolResultTruncator` before default truncation (`... [truncated: X chars omitted]`).
- **Observer compatibility:**
  - Because `netstandard2.0` lacks DIMs, adding a callback to `IAgentObserver` requires a matching no-op `virtual` method on `AgentObserverBase` and `InvokeSafe` dispatch in `AgentClient`.
- **Git & artifacts hygiene:**
  - Never commit `bin/`, `obj/`, `TestResults/`, or `.nupkg` artifacts.
  - Keep `main` <- `develop` <- feature branches (`feat/*`, `fix/*`, `docs/*`, `test/*`, `chore/*`) with Conventional Commits; update `CHANGELOG.md` and `ModAgent.csproj` `<Version>` on releases.

## Domain Docs (Progressive Disclosure)
- Changing public APIs, quick-start examples, or live `llama.cpp` test env vars: read `README.md`.
- Preparing a release or checking past API changes: read `CHANGELOG.md`.
- Creating branches, commits, or PRs: read `CONTRIBUTING.md`.
- Modifying compiler flags, nullable, warning-as-error policy, or NuGet metadata: read `Directory.Build.props` and `src/ModAgent/ModAgent.csproj`.
- Changing CI matrix or build/test steps: read `.github/workflows/ci.yml`.
