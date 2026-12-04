using System;
using ModAgent.Models;
using ModAgent.Providers;

namespace ModAgent
{
    public sealed class AgentClientOptions
    {
        public string SystemPrompt { get; set; } = "You are a helpful autonomous assistant.";

        /// <summary>
        /// Maximum number of tool-calling iterations per turn before stopping or forcing a final answer.
        /// </summary>
        public int MaxToolIterations { get; set; } = 10;

        /// <summary>
        /// When true and <see cref="MaxToolIterations"/> is reached, sends one final request without tools to produce a summary answer.
        /// </summary>
        public bool ForceFinalResponseOnMaxIterations { get; set; } = true;

        /// <summary>
        /// When true, multiple tool calls returned in a single assistant message are executed concurrently via <c>Task.WhenAll</c>.
        /// </summary>
        public bool ParallelToolCalls { get; set; } = false;

        /// <summary>
        /// Maximum character length for a single tool result before truncation. Set to 0 or negative to disable truncation.
        /// </summary>
        public int MaxToolResultChars { get; set; } = 16000;

        /// <summary>
        /// Optional custom truncator invoked instead of default substring truncation when a tool result exceeds
        /// <see cref="MaxToolResultChars"/>. Receives <c>(result, maxChars)</c> and returns the truncated string.
        /// </summary>
        public Func<string, int, string>? ToolResultTruncator { get; set; }

        /// <summary>
        /// When true, concurrent <c>RunTurnAsync</c> calls on a busy session immediately throw <see cref="AgentSessionBusyException"/>
        /// instead of waiting in queue on the session lock.
        /// </summary>
        public bool ThrowIfSessionBusy { get; set; } = false;

        /// <summary>
        /// Optional <c>tool_choice</c> passed on requests that include tools. If null, the provider's default applies.
        /// </summary>
        public LlmToolChoice? ToolChoice { get; set; }

        /// <summary>
        /// Maximum context window size in tokens (used for usage reporting and default compaction threshold).
        /// </summary>
        public int MaxContextTokens { get; set; } = 8192;

        /// <summary>
        /// Role used when injecting compacted conversation summary into the LLM request.
        /// Defaults to <see cref="ChatRole.User"/> for broad compatibility across llama.cpp Jinja templates.
        /// </summary>
        public ChatRole SummaryMessageRole { get; set; } = ChatRole.User;

        public string SummaryMessagePrefix { get; set; } = "[Conversation Summary]\n";

        /// <summary>
        /// Role used when injecting transient live state (<c>IContextProvider</c>) at the tail of the request.
        /// Defaults to <see cref="ChatRole.User"/> for broad compatibility across llama.cpp Jinja templates.
        /// </summary>
        public ChatRole LiveContextMessageRole { get; set; } = ChatRole.User;

        public string LiveContextMessagePrefix { get; set; } = "[Live State]\n";

        /// <summary>
        /// When true and an <c>IContextCompactor</c> is configured, automatically runs forced compaction and
        /// retries when the provider rejects a request for context overflow (HTTP 400/413 context error) or
        /// returns <c>finish_reason == "length"</c>.
        /// </summary>
        public bool EnableOverflowRecovery { get; set; } = true;

        /// <summary>
        /// When true, cancels or exceptions mid-turn roll back incomplete trailing history mutations
        /// (preventing orphaned <c>assistant(tool_calls)</c> messages without matching <c>tool</c> results).
        /// </summary>
        public bool RollbackIncompleteTurnOnFailure { get; set; } = true;
    }
}
