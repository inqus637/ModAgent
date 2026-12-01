namespace ModAgent.Abstractions
{
    /// <summary>
    /// Observability callbacks for driving in-game UI indicators, progress logs, or telemetry.
    /// </summary>
    public interface IAgentObserver
    {
        void OnRequestStarted();
        void OnRequestCompleted();
        void OnToolExecuting(string toolName, string argsJson);
        void OnToolExecuted(string toolName, string result, long durationMs, bool isError);
        void OnCompactionStarted();
        void OnCompactionCompleted(int tokensBefore, int tokensAfter);
        void OnUsageUpdated(int promptTokens, int completionTokens, int maxContextTokens);
    }
}
