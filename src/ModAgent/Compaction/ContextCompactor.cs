using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ModAgent.Abstractions;
using ModAgent.Models;
using ModAgent.Providers;
using ModAgent.Tokens;

namespace ModAgent.Compaction
{
    /// <summary>
    /// Batch context compactor with hysteresis that preserves <c>assistant (tool_calls)</c> / <c>tool (result)</c> groups.
    /// Supports configurable summarization parameters, automatic deterministic fallback, and forced overflow compaction.
    /// </summary>
    public sealed class ContextCompactor : IOverflowCompactor
    {
        private const string DefaultSummarizationSystemPrompt =
            "You are a precise conversation summarizer for an autonomous game agent. " +
            "Condense the provided conversation history (and any previous summary) into a concise, structured summary. " +
            "Preserve key facts, decisions, game state changes, tool outcomes, errors, and ongoing goals. " +
            "Do not invent information.";

        private readonly IAgentLogger _logger;

        public CompactionOptions Options { get; }

        public ContextCompactor(CompactionOptions? options = null, IAgentLogger? logger = null)
        {
            Options = options ?? new CompactionOptions();
            _logger = logger ?? NullAgentLogger.Instance;
        }

        public bool ShouldCompact(int currentContextTokens)
        {
            return currentContextTokens >= Options.EffectiveTriggerTokens;
        }

        public Task<CompactionResult> CompactAsync(
            AgentSession session,
            ILlmProvider defaultProvider,
            ITokenCounter tokenCounter,
            int staticPrefixTokens = 0,
            CancellationToken cancellationToken = default)
        {
            return CompactCoreAsync(session, defaultProvider, tokenCounter, staticPrefixTokens, force: false, cancellationToken);
        }

        public Task<CompactionResult> ForceCompactAsync(
            AgentSession session,
            ILlmProvider defaultProvider,
            ITokenCounter tokenCounter,
            int staticPrefixTokens = 0,
            CancellationToken cancellationToken = default)
        {
            return CompactCoreAsync(session, defaultProvider, tokenCounter, staticPrefixTokens, force: true, cancellationToken);
        }

        private async Task<CompactionResult> CompactCoreAsync(
            AgentSession session,
            ILlmProvider defaultProvider,
            ITokenCounter tokenCounter,
            int staticPrefixTokens,
            bool force,
            CancellationToken cancellationToken)
        {
            if (session == null)
            {
                throw new ArgumentNullException(nameof(session));
            }

            if (defaultProvider == null)
            {
                throw new ArgumentNullException(nameof(defaultProvider));
            }

            if (tokenCounter == null)
            {
                throw new ArgumentNullException(nameof(tokenCounter));
            }

            int tokensBefore = await EstimateTotalTokensAsync(session, tokenCounter, staticPrefixTokens, cancellationToken).ConfigureAwait(false);
            if (!force && !ShouldCompact(tokensBefore))
            {
                return new CompactionResult
                {
                    Compacted = false,
                    TokensBefore = tokensBefore,
                    TokensAfter = tokensBefore
                };
            }

            int prunedCount = 0;
            int tokensCurrent = tokensBefore;

            if (Options.EnableSoftToolPruning)
            {
                int pruneTargetTokens = force ? 0 : Options.EffectiveTargetTokens;
                (prunedCount, tokensCurrent) = await SoftPruneOldToolResultsAsync(
                    session,
                    tokenCounter,
                    tokensBefore,
                    pruneTargetTokens,
                    cancellationToken).ConfigureAwait(false);

                if (prunedCount > 0)
                {
                    ResetUsageTracking(session);
                    session.EstimatedContextTokens = tokensCurrent;

                    if (!force && !ShouldCompact(tokensCurrent))
                    {
                        _logger.Log(AgentLogLevel.Debug, $"Soft-pruned {prunedCount} old tool result(s) ({tokensBefore} -> {tokensCurrent} tokens), skipping LLM summarization.");
                        return new CompactionResult
                        {
                            Compacted = true,
                            PrunedToolResultsCount = prunedCount,
                            CompactedMessageCount = 0,
                            TokensBefore = tokensBefore,
                            TokensAfter = tokensCurrent
                        };
                    }
                }
            }

            int preserveCount = Math.Max(0, Options.PreserveLastMessages);
            if (session.History.Count <= 1 || (!force && session.History.Count <= preserveCount))
            {
                return new CompactionResult
                {
                    Compacted = prunedCount > 0,
                    PrunedToolResultsCount = prunedCount,
                    TokensBefore = tokensBefore,
                    TokensAfter = tokensCurrent
                };
            }

            var perMessageTokens = new int[session.History.Count];
            for (int i = 0; i < session.History.Count; i++)
            {
                perMessageTokens[i] = await tokenCounter.CountTokensAsync(new[] { session.History[i] }, cancellationToken).ConfigureAwait(false);
            }

            int maxEstimate = Math.Max(32, Options.SummaryBudgetEstimateTokens);
            int summaryBudgetEstimate = Math.Min(maxEstimate, Math.Max(32, Options.EffectiveTargetTokens / 4));
            int targetHistoryBudget = Math.Max(1, Options.EffectiveTargetTokens - staticPrefixTokens - summaryBudgetEstimate);

            int cutIndex = FindSafeCutIndex(session.History, perMessageTokens, preserveCount, targetHistoryBudget);
            if (cutIndex <= 0 && session.History.Count > Math.Max(1, preserveCount))
            {
                // Actual API usage exceeded trigger even though heuristic history tokens fit under targetHistoryBudget.
                // Compact everything prior to the preserved tail (respecting tool-call group boundaries).
                int fallbackCandidate = session.History.Count - Math.Max(1, preserveCount);
                cutIndex = AdjustCutIndexToSafeBoundary(session.History, fallbackCandidate);
            }

            if (force && cutIndex <= 0 && session.History.Count > 1)
            {
                // Under forced overflow recovery, relax preserveCount toward 1 while keeping tool groups intact.
                cutIndex = AdjustCutIndexToSafeBoundary(session.History, session.History.Count - 1);
            }

            if (cutIndex <= 0)
            {
                _logger.Log(AgentLogLevel.Debug, "Compaction skipped: no safe cut boundary before preserved messages.");
                return new CompactionResult
                {
                    Compacted = prunedCount > 0,
                    PrunedToolResultsCount = prunedCount,
                    TokensBefore = tokensBefore,
                    TokensAfter = tokensCurrent
                };
            }

            string transcript = BuildTranscriptForSummarization(session.Summary, session.History, cutIndex);
            ILlmProvider provider = Options.SummarizationProvider ?? defaultProvider;

            var summaryRequest = new LlmRequest
            {
                Model = Options.SummarizationModel,
                Temperature = Options.SummarizationTemperature,
                MaxTokens = Options.SummarizationMaxTokens,
                ExtraBodyParameters = BuildSummaryExtraBodyParameters(),
                Messages = new[]
                {
                    ChatMessage.System(Options.SummarizationPrompt ?? DefaultSummarizationSystemPrompt),
                    ChatMessage.User(transcript)
                }
            };

            string? newSummary = null;
            try
            {
                LlmResponse summaryResponse = await provider.CompleteAsync(summaryRequest, cancellationToken).ConfigureAwait(false);
                newSummary = summaryResponse.Content?.Trim();
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (Options.EnableDeterministicFallback)
            {
                _logger.Log(AgentLogLevel.Warning, $"LLM summarization failed ({ex.Message}); falling back to deterministic compaction.");
            }

            if (string.IsNullOrWhiteSpace(newSummary))
            {
                if (!Options.EnableDeterministicFallback)
                {
                    _logger.Log(AgentLogLevel.Warning, "Summarizer returned an empty summary; aborting LLM summarization.");
                    return new CompactionResult
                    {
                        Compacted = prunedCount > 0,
                        PrunedToolResultsCount = prunedCount,
                        TokensBefore = tokensBefore,
                        TokensAfter = tokensCurrent
                    };
                }

                newSummary = BuildDeterministicSummary(
                    session.Summary,
                    session.History,
                    cutIndex,
                    Options.MaxFallbackSummaryChars,
                    Options.DeterministicFallbackSnippetChars);
            }

            session.History.RemoveRange(0, cutIndex);
            session.Summary = string.IsNullOrWhiteSpace(newSummary) ? session.Summary : newSummary;
            ResetUsageTracking(session);

            int tokensAfter = await EstimateTotalTokensAsync(session, tokenCounter, staticPrefixTokens, cancellationToken).ConfigureAwait(false);
            session.EstimatedContextTokens = tokensAfter;

            return new CompactionResult
            {
                Compacted = true,
                PrunedToolResultsCount = prunedCount,
                CompactedMessageCount = cutIndex,
                TokensBefore = tokensBefore,
                TokensAfter = tokensAfter,
                Summary = session.Summary
            };
        }

        /// <summary>
        /// Replaces oldest <c>role="tool"</c> message bodies with <see cref="CompactionOptions.SoftPruningPlaceholder"/>
        /// until tokens reach <paramref name="targetTokens"/>, never touching the most recent
        /// <see cref="CompactionOptions.PreserveRecentToolGroups"/> tool-call group(s).
        /// </summary>
        public async Task<(int PrunedCount, int EstimatedTokensAfter)> SoftPruneOldToolResultsAsync(
            AgentSession session,
            ITokenCounter tokenCounter,
            int currentTokens,
            int targetTokens,
            CancellationToken cancellationToken = default)
        {
            if (session == null)
            {
                throw new ArgumentNullException(nameof(session));
            }

            if (tokenCounter == null)
            {
                throw new ArgumentNullException(nameof(tokenCounter));
            }

            int protectedStart = FindSoftPruningProtectedStartIndex(
                session.History,
                Options.PreserveRecentToolGroups,
                Options.PreserveLastMessages);

            if (protectedStart <= 0)
            {
                return (0, currentTokens);
            }

            string placeholder = string.IsNullOrEmpty(Options.SoftPruningPlaceholder)
                ? "[pruned old tool output]"
                : Options.SoftPruningPlaceholder;
            int placeholderTokens = await tokenCounter.CountTokensAsync(placeholder, cancellationToken).ConfigureAwait(false);

            int prunedCount = 0;
            int runningTokens = currentTokens;

            for (int i = 0; i < protectedStart; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                ChatMessage msg = session.History[i];
                if (msg.Role != ChatRole.Tool || string.IsNullOrEmpty(msg.Content))
                {
                    continue;
                }

                if (string.Equals(msg.Content, placeholder, StringComparison.Ordinal) ||
                    msg.Content!.Length <= placeholder.Length)
                {
                    continue;
                }

                int originalTokens = await tokenCounter.CountTokensAsync(msg.Content!, cancellationToken).ConfigureAwait(false);
                int saved = Math.Max(0, originalTokens - placeholderTokens);
                if (saved == 0)
                {
                    continue;
                }

                msg.Content = placeholder;
                prunedCount++;
                runningTokens = Math.Max(0, runningTokens - saved);

                if (runningTokens <= targetTokens)
                {
                    break;
                }
            }

            return (prunedCount, runningTokens);
        }

        public static int FindSoftPruningProtectedStartIndex(
            IReadOnlyList<ChatMessage> history,
            int preserveRecentToolGroups,
            int preserveLastMessages)
        {
            if (history.Count == 0)
            {
                return 0;
            }

            int protectedStart = history.Count - Math.Max(0, preserveLastMessages);
            if (protectedStart < 0)
            {
                protectedStart = 0;
            }

            int groupsRemaining = Math.Max(0, preserveRecentToolGroups);
            if (groupsRemaining > 0)
            {
                for (int i = history.Count - 1; i >= 0; i--)
                {
                    ChatMessage msg = history[i];
                    if (msg.Role == ChatRole.Assistant && msg.ToolCalls != null && msg.ToolCalls.Count > 0)
                    {
                        groupsRemaining--;
                        if (i < protectedStart)
                        {
                            protectedStart = i;
                        }

                        if (groupsRemaining == 0)
                        {
                            break;
                        }
                    }
                }
            }

            return protectedStart;
        }

        /// <summary>
        /// Computes a safe split index in <paramref name="history"/> so that <c>history[0..cutIndex)</c> can be summarized
        /// and <c>history[cutIndex..]</c> is preserved without ever splitting an <c>assistant (tool_calls)</c> + <c>tool</c> group.
        /// </summary>
        public static int FindSafeCutIndex(
            IReadOnlyList<ChatMessage> history,
            IReadOnlyList<int> perMessageTokens,
            int preserveLastMessages,
            int targetHistoryBudgetTokens)
        {
            if (history.Count <= 1 || history.Count <= preserveLastMessages)
            {
                return 0;
            }

            int maxCutIndex = history.Count - Math.Max(1, preserveLastMessages);
            if (maxCutIndex <= 0)
            {
                return 0;
            }

            int keptTokens = 0;
            int keptCount = 0;
            int candidateCut = history.Count;

            for (int i = history.Count - 1; i >= 0; i--)
            {
                int msgTokens = i < perMessageTokens.Count ? perMessageTokens[i] : 0;
                if (keptCount >= preserveLastMessages && keptTokens + msgTokens > targetHistoryBudgetTokens)
                {
                    break;
                }

                keptTokens += msgTokens;
                keptCount++;
                candidateCut = i;
            }

            if (candidateCut > maxCutIndex)
            {
                candidateCut = maxCutIndex;
            }

            if (candidateCut <= 0)
            {
                return 0;
            }

            return AdjustCutIndexToSafeBoundary(history, candidateCut);
        }

        public static int AdjustCutIndexToSafeBoundary(IReadOnlyList<ChatMessage> history, int candidateCut)
        {
            int cut = candidateCut;

            // Never leave an orphaned Tool message at the start of the kept tail.
            // Move backward to include the owning Assistant(tool_calls) message.
            while (cut > 0 && history[cut].Role == ChatRole.Tool)
            {
                cut--;
            }

            // If we landed on an Assistant message right after a Tool message (normal), or User message, that's safe.
            // Ensure we never end up cutting at index 0 (which would mean compacting nothing).
            return cut <= 0 ? 0 : cut;
        }

        private static async Task<int> EstimateTotalTokensAsync(
            AgentSession session,
            ITokenCounter tokenCounter,
            int staticPrefixTokens,
            CancellationToken cancellationToken)
        {
            if (session.HasActualUsage && session.LastPromptTokens > 0)
            {
                int tracked = session.LastPromptTokens + session.LastCompletionTokens;
                if (session.History.Count > session.HistoryCountAtLastUsage && session.HistoryCountAtLastUsage >= 0)
                {
                    var delta = new List<ChatMessage>();
                    for (int i = session.HistoryCountAtLastUsage; i < session.History.Count; i++)
                    {
                        delta.Add(session.History[i]);
                    }

                    tracked += await tokenCounter.CountTokensAsync(delta, cancellationToken).ConfigureAwait(false);
                }

                return tracked;
            }

            int summaryTokens = string.IsNullOrEmpty(session.Summary)
                ? 0
                : await tokenCounter.CountTokensAsync(session.Summary!, cancellationToken).ConfigureAwait(false) + 6;

            int historyTokens = await tokenCounter.CountTokensAsync(session.History, cancellationToken).ConfigureAwait(false);
            return staticPrefixTokens + summaryTokens + historyTokens;
        }

        private static string BuildTranscriptForSummarization(
            string? existingSummary,
            IReadOnlyList<ChatMessage> history,
            int cutIndex)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(existingSummary))
            {
                sb.AppendLine("## Previous Summary");
                sb.AppendLine(existingSummary);
                sb.AppendLine();
            }

            sb.AppendLine("## Conversation Segment to Summarize");
            for (int i = 0; i < cutIndex; i++)
            {
                ChatMessage msg = history[i];
                sb.Append('[').Append(msg.Role.ToString().ToLowerInvariant());
                if (!string.IsNullOrWhiteSpace(msg.Name))
                {
                    sb.Append(':').Append(msg.Name);
                }

                sb.Append("] ");
                if (!string.IsNullOrEmpty(msg.Content))
                {
                    sb.AppendLine(msg.Content);
                }
                else
                {
                    sb.AppendLine();
                }

                if (msg.ToolCalls != null && msg.ToolCalls.Count > 0)
                {
                    foreach (ToolCall tc in msg.ToolCalls)
                    {
                        sb.Append("  -> tool_call ")
                          .Append(tc.Function?.Name)
                          .Append('(')
                          .Append(tc.Function?.Arguments)
                          .AppendLine(")");
                    }
                }
            }

            return sb.ToString();
        }

        /// <summary>
        /// Deterministically folds the oldest safe prefix of <paramref name="session"/> into <c>session.Summary</c>
        /// without invoking an LLM, preserving <c>assistant(tool_calls)</c>/<c>tool</c> boundaries.
        /// </summary>
        public static bool TryDeterministicCompact(
            AgentSession session,
            int preserveLastMessages = 4,
            int maxSummaryChars = 2400,
            int snippetChars = 140)
        {
            if (session == null || session.History.Count <= 1)
            {
                return false;
            }

            int keep = Math.Max(1, preserveLastMessages);
            int candidate = Math.Max(1, session.History.Count - keep);
            int cutIndex = AdjustCutIndexToSafeBoundary(session.History, candidate);
            if (cutIndex <= 0)
            {
                return false;
            }

            session.Summary = BuildDeterministicSummary(session.Summary, session.History, cutIndex, maxSummaryChars, snippetChars);
            session.History.RemoveRange(0, cutIndex);
            ResetUsageTracking(session);
            return true;
        }

        internal static string BuildDeterministicSummary(
            string? existingSummary,
            IReadOnlyList<ChatMessage> history,
            int cutIndex,
            int maxSummaryChars,
            int snippetChars)
        {
            var lines = new List<string>();
            if (!string.IsNullOrWhiteSpace(existingSummary))
            {
                lines.Add(existingSummary!.Trim());
            }

            int maxSnippet = Math.Max(40, snippetChars);
            for (int i = 0; i < cutIndex; i++)
            {
                ChatMessage msg = history[i];
                if (msg == null)
                {
                    continue;
                }

                if (msg.Role == ChatRole.Assistant)
                {
                    var line = new StringBuilder();
                    if (msg.ToolCalls != null && msg.ToolCalls.Count > 0)
                    {
                        var names = new List<string>(msg.ToolCalls.Count);
                        for (int j = 0; j < msg.ToolCalls.Count; j++)
                        {
                            string? fn = msg.ToolCalls[j]?.Function?.Name;
                            if (!string.IsNullOrEmpty(fn))
                            {
                                names.Add(fn!);
                            }
                        }

                        if (names.Count > 0)
                        {
                            line.Append("[tools: ").Append(string.Join(", ", names)).Append(']');
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(msg.Content))
                    {
                        if (line.Length > 0)
                        {
                            line.Append(' ');
                        }

                        line.Append(ClipSnippet(msg.Content!, maxSnippet));
                    }

                    if (line.Length > 0)
                    {
                        lines.Add(line.ToString());
                    }
                }
                else if (msg.Role == ChatRole.User && !string.IsNullOrWhiteSpace(msg.Content))
                {
                    lines.Add("U: " + ClipSnippet(msg.Content!, maxSnippet));
                }
            }

            if (lines.Count == 0)
            {
                return existingSummary ?? string.Empty;
            }

            int cap = Math.Max(200, maxSummaryChars);
            var kept = new List<string>();
            int total = 0;
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                string line = lines[i];
                int add = line.Length + (kept.Count > 0 ? 1 : 0);
                if (total + add > cap)
                {
                    if (kept.Count == 0)
                    {
                        kept.Add(line.Substring(Math.Max(0, line.Length - cap)));
                    }

                    break;
                }

                kept.Add(line);
                total += add;
            }

            kept.Reverse();
            return string.Join("\n", kept);
        }

        private IDictionary<string, object>? BuildSummaryExtraBodyParameters()
        {
            Dictionary<string, object>? extra = null;
            if (Options.SummarizationExtraBodyParameters != null && Options.SummarizationExtraBodyParameters.Count > 0)
            {
                extra = new Dictionary<string, object>(Options.SummarizationExtraBodyParameters, StringComparer.Ordinal);
            }

            if (!string.IsNullOrWhiteSpace(Options.SummarizationReasoningEffort))
            {
                extra ??= new Dictionary<string, object>(StringComparer.Ordinal);
                if (!extra.ContainsKey("reasoning_effort"))
                {
                    extra["reasoning_effort"] = Options.SummarizationReasoningEffort!;
                }
            }

            return extra;
        }

        private static void ResetUsageTracking(AgentSession session)
        {
            session.HasActualUsage = false;
            session.LastPromptTokens = 0;
            session.LastCompletionTokens = 0;
            session.HistoryCountAtLastUsage = 0;
        }

        private static string ClipSnippet(string text, int maxLen)
        {
            string flat = text.Replace("\r", " ").Replace("\n", " ").Trim();
            return flat.Length <= maxLen ? flat : flat.Substring(0, maxLen) + "...";
        }
    }
}
