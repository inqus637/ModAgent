using System.Collections.Generic;
using ModAgent.Models;

namespace ModAgent.Models
{
    public enum AgentStopReason
    {
        Completed,
        MaxIterationsReached
    }

    public sealed class ToolInvocationRecord
    {
        public string ToolCallId { get; set; } = string.Empty;
        public string ToolName { get; set; } = string.Empty;
        public string ArgumentsJson { get; set; } = string.Empty;
        public string Result { get; set; } = string.Empty;
        public bool IsError { get; set; }
        public long DurationMs { get; set; }
    }

    public sealed class AgentTurnResult
    {
        public string FinalResponse { get; set; } = string.Empty;
        public string? FinishReason { get; set; }
        public AgentStopReason StopReason { get; set; }
        public int Iterations { get; set; }
        public int PromptTokens { get; set; }
        public int CompletionTokens { get; set; }
        public List<ToolInvocationRecord> ToolInvocations { get; } = new List<ToolInvocationRecord>();
        public bool CompactionTriggered { get; set; }
    }
}
