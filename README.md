# ModAgent

Lightweight, engine-agnostic C# library (`netstandard2.0`) for embedding autonomous LLM agents with tool calling, Progressive Disclosure skills, and KV-cache friendly context management into game mods (RimWorld, Mount & Blade II: Bannerlord, and other Unity/Mono/.NET runtimes).

## Key Features

- **Zero DLL Hell (`netstandard2.0`)**: Only depends on `Newtonsoft.Json` (`13.0.3`) and built-in `System.Net.Http`. No `System.Text.Json`, `System.Memory`, `System.Buffers`, or game assembly references.
- **OpenAI-Compatible Provider**: `OpenAiCompatibleProvider` works with `llama.cpp`, Ollama, LM Studio, and OpenAI (`/v1/chat/completions`), with `ExtraBodyParameters` (e.g. `cache_prompt: true`), timeouts, and configurable retry/backoff on 429/5xx.
- **Declarative & Imperative Tools**: Register tools via `[AgentTool]` / `[ToolParam]` attributes, delegates, or `IAgentTool` with automatic JSON Schema generation (primitives, enums, arrays/collections, optional default values, `CancellationToken` injection).
- **Main-Thread Marshaling**: Optional `IMainThreadDispatcher` automatically dispatches tools marked `RunOnMainThread = true`.
- **Progressive Disclosure Skills**: `FileSkillProvider` (`SKILL.md` with YAML frontmatter) and `InMemorySkillProvider` expose only a sorted compact catalog in the system prompt, loading full instructions on demand via the built-in `load_skill` tool.
- **KV-Cache Friendly Prompt Layout**:
  1. **Block 1 (Static)**: System prompt + alphabetically sorted skill catalog
  2. **Block 2 (Static)**: Alphabetically sorted tool JSON schemas
  3. **Block 3 (Append-only)**: Summary + conversation history
  4. **Block 4 (Transient tail)**: Live game state from `IContextProvider` (never saved to session history)
- **Token Tracking & Hysteresis Compaction**: `HeuristicTokenCounter` and `LlamaCppTokenCounter` (`/tokenize` with heuristic fallback), actual API `usage` prioritization, and `ContextCompactor` with hysteresis thresholds that never split `assistant (tool_calls)` / `tool` pairs.
- **Save/Load & Observability**: `AgentSession` serializes cleanly to JSON with `SemaphoreSlim` concurrency protection; `AgentClient` exposes UI events and `IAgentObserver`.

## Quick Start

```csharp
using System;
using System.Threading.Tasks;
using ModAgent;
using ModAgent.Providers;
using ModAgent.Tools;

public sealed class ColonyTools
{
    [AgentTool("get_resources", "Returns current colony stockpiles", RunOnMainThread = true)]
    public string GetResources([ToolParam("Optional resource filter")] string filter = "all")
    {
        return $"Steel: 420, Wood: 850 (filter={filter})";
    }
}

var providerOptions = new OpenAiProviderOptions
{
    BaseUrl = "http://localhost:8080",
    Model = "default",
    Temperature = 0.2
};
providerOptions.ExtraBodyParameters["cache_prompt"] = true;

using var provider = new OpenAiCompatibleProvider(providerOptions);
var registry = new ToolRegistry();
registry.RegisterFromObject(new ColonyTools());

var client = new AgentClient(
    provider,
    new AgentClientOptions
    {
        SystemPrompt = "You are a colony logistics advisor.",
        MaxToolIterations = 8,
        MaxToolResultChars = 16000
    },
    toolRegistry: registry);

using var session = new AgentSession();
var result = await client.RunTurnAsync(session, "Check our current stockpiles.");
Console.WriteLine(result.FinalResponse);

// Persist session with game save
string savedJson = session.Serialize();
AgentSession restored = AgentSession.Deserialize(savedJson);
```

## Building and Testing

```bash
dotnet restore
dotnet build -c Release --no-restore
dotnet test -c Release --no-build
```

To run the optional live `llama.cpp` integration test:

```bash
MODAGENT_LLAMACPP_URL=http://localhost:8080 dotnet test -c Release --no-build
```

## License

[MIT](LICENSE)
