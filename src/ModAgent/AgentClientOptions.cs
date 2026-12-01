using ModAgent.Models;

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
    }
}
