using System.Collections.Generic;
using ModAgent.Providers;

namespace ModAgent.Compaction
{
    public sealed class CompactionOptions
    {
        public int MaxContextTokens { get; set; } = 8192;

        /// <summary>
        /// Explicit token threshold to trigger compaction. If null, defaults to 80% of <see cref="MaxContextTokens"/>.
        /// </summary>
        public int? CompactTriggerTokens { get; set; }

        /// <summary>
        /// Target token count for kept history + summary after compaction. If null, defaults to 40% of <see cref="MaxContextTokens"/>.
        /// </summary>
        public int? CompactTargetTokens { get; set; }

        /// <summary>
        /// Minimum number of recent messages to always keep uncompacted at the tail of history.
        /// </summary>
        public int PreserveLastMessages { get; set; } = 4;

        /// <summary>
        /// When true, <see cref="ContextCompactor"/> first attempts soft pruning of oldest <c>tool</c> result bodies
        /// (replacing them with <see cref="SoftPruningPlaceholder"/>) before falling back to LLM summarization.
        /// </summary>
        public bool EnableSoftToolPruning { get; set; } = true;

        /// <summary>
        /// Replacement text used when soft-pruning old tool results.
        /// </summary>
        public string SoftPruningPlaceholder { get; set; } = "[pruned old tool output]";

        /// <summary>
        /// Number of most recent <c>assistant (tool_calls)</c> groups protected from soft tool pruning.
        /// </summary>
        public int PreserveRecentToolGroups { get; set; } = 1;

        /// <summary>
        /// Optional dedicated (lighter/faster) provider for summarization. If null, uses the main provider.
        /// </summary>
        public ILlmProvider? SummarizationProvider { get; set; }

        /// <summary>
        /// Optional model override used for summarization requests.
        /// </summary>
        public string? SummarizationModel { get; set; }

        /// <summary>
        /// Optional temperature for summarization requests.
        /// </summary>
        public double? SummarizationTemperature { get; set; } = 0.2;

        /// <summary>
        /// Optional max tokens for the generated summary.
        /// </summary>
        public int? SummarizationMaxTokens { get; set; } = 1536;

        /// <summary>
        /// Optional custom system prompt for the summarizer.
        /// </summary>
        public string? SummarizationPrompt { get; set; }

        /// <summary>
        /// Optional <c>reasoning_effort</c> override sent on summarization requests so thinking tokens do not
        /// exhaust <see cref="SummarizationMaxTokens"/>. Defaults to <c>"none"</c>; set to <c>null</c> or empty to omit.
        /// </summary>
        public string? SummarizationReasoningEffort { get; set; } = "none";

        /// <summary>
        /// Optional extra JSON body parameters merged into summarization requests (takes precedence over provider defaults).
        /// </summary>
        public IDictionary<string, object>? SummarizationExtraBodyParameters { get; set; }

        /// <summary>
        /// Estimated token size reserved for the generated summary when computing split cut boundaries.
        /// </summary>
        public int SummaryBudgetEstimateTokens { get; set; } = 600;

        /// <summary>
        /// When true, falls back to deterministic local history folding into <c>session.Summary</c>
        /// if LLM summarization throws or returns an empty response.
        /// </summary>
        public bool EnableDeterministicFallback { get; set; } = true;

        /// <summary>
        /// Maximum character length preserved when deterministic fallback updates <c>session.Summary</c>.
        /// </summary>
        public int MaxFallbackSummaryChars { get; set; } = 2400;

        /// <summary>
        /// Maximum snippet length extracted per assistant/user message during deterministic fallback compaction.
        /// </summary>
        public int DeterministicFallbackSnippetChars { get; set; } = 140;

        public int EffectiveTriggerTokens =>
            CompactTriggerTokens ?? (int)(MaxContextTokens * 0.80);

        public int EffectiveTargetTokens =>
            CompactTargetTokens ?? (int)(MaxContextTokens * 0.40);
    }

    public sealed class CompactionResult
    {
        public bool Compacted { get; set; }
        public int PrunedToolResultsCount { get; set; }
        public int CompactedMessageCount { get; set; }
        public int TokensBefore { get; set; }
        public int TokensAfter { get; set; }
        public string? Summary { get; set; }
    }
}
