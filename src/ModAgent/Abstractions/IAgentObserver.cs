namespace ModAgent.Abstractions
{
    /// <summary>
    /// Character-level size telemetry measured immediately before sending an <c>LlmRequest</c>.
    /// </summary>
    public sealed class LlmRequestTelemetry
    {
        public int MessageCount { get; set; }
        public int MessagesChars { get; set; }
        public int ToolCount { get; set; }
        public int ToolsSchemaChars { get; set; }
        public int TotalChars => MessagesChars + ToolsSchemaChars;
    }

    /// <summary>
    /// Observability callbacks for driving in-game UI indicators, progress logs, or telemetry.
    /// </summary>
    public interface IAgentObserver
    {
        void OnRequestPrepared(LlmRequestTelemetry telemetry);
        void OnRequestStarted();
        void OnResponseFinishReason(string? finishReason);
        void OnRequestCompleted();
        void OnToolExecuting(string toolName, string argsJson);
        void OnToolExecuted(string toolName, string result, long durationMs, bool isError);
        void OnCompactionStarted();
        void OnCompactionCompleted(int tokensBefore, int tokensAfter);
        void OnUsageUpdated(int promptTokens, int completionTokens, int maxContextTokens);
    }

    /// <summary>
    /// Convenience base class with no-op virtual implementations of <see cref="IAgentObserver"/>.
    /// </summary>
    public abstract class AgentObserverBase : IAgentObserver
    {
        public virtual void OnRequestPrepared(LlmRequestTelemetry telemetry) { }
        public virtual void OnRequestStarted() { }
        public virtual void OnResponseFinishReason(string? finishReason) { }
        public virtual void OnRequestCompleted() { }
        public virtual void OnToolExecuting(string toolName, string argsJson) { }
        public virtual void OnToolExecuted(string toolName, string result, long durationMs, bool isError) { }
        public virtual void OnCompactionStarted() { }
        public virtual void OnCompactionCompleted(int tokensBefore, int tokensAfter) { }
        public virtual void OnUsageUpdated(int promptTokens, int completionTokens, int maxContextTokens) { }
    }
}
