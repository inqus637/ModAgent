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
    /// </summary>
    public sealed class ContextCompactor : IContextCompactor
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

        public async Task<CompactionResult> CompactAsync(
            AgentSession session,
            ILlmProvider defaultProvider,
            ITokenCounter tokenCounter,
            int staticPrefixTokens = 0,
            CancellationToken cancellationToken = default)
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
            if (!ShouldCompact(tokensBefore))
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
                (prunedCount, tokensCurrent) = await SoftPruneOldToolResultsAsync(
                    session,
                    tokenCounter,
                    tokensBefore,
                    Options.EffectiveTargetTokens,
                    cancellationToken).ConfigureAwait(false);

                if (prunedCount > 0)
                {
                    session.HasActualUsage = false;
                    session.HistoryCountAtLastUsage = 0;
                    session.EstimatedContextTokens = tokensCurrent;

                    if (!ShouldCompact(tokensCurrent))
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
            if (session.History.Count <= preserveCount || session.History.Count <= 1)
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

            int summaryBudgetEstimate = Math.Min(350, Math.Max(32, Options.EffectiveTargetTokens / 4));
            int targetHistoryBudget = Math.Max(1, Options.EffectiveTargetTokens - staticPrefixTokens - summaryBudgetEstimate);

            int cutIndex = FindSafeCutIndex(session.History, perMessageTokens, preserveCount, targetHistoryBudget);
            if (cutIndex <= 0 && session.History.Count > Math.Max(1, preserveCount))
            {
                // Actual API usage exceeded trigger even though heuristic history tokens fit under targetHistoryBudget.
                // Compact everything prior to the preserved tail (respecting tool-call group boundaries).
                int fallbackCandidate = session.History.Count - Math.Max(1, preserveCount);
                cutIndex = AdjustCutIndexToSafeBoundary(session.History, fallbackCandidate);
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
                Messages = new[]
                {
                    ChatMessage.System(Options.SummarizationPrompt ?? DefaultSummarizationSystemPrompt),
                    ChatMessage.User(transcript)
                }
            };

            LlmResponse summaryResponse = await provider.CompleteAsync(summaryRequest, cancellationToken).ConfigureAwait(false);
            string newSummary = summaryResponse.Content?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(newSummary))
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

            session.History.RemoveRange(0, cutIndex);
            session.Summary = newSummary;
            session.HasActualUsage = false;
            session.HistoryCountAtLastUsage = 0;

            int tokensAfter = await EstimateTotalTokensAsync(session, tokenCounter, staticPrefixTokens, cancellationToken).ConfigureAwait(false);
            session.EstimatedContextTokens = tokensAfter;

            return new CompactionResult
            {
                Compacted = true,
                PrunedToolResultsCount = prunedCount,
                CompactedMessageCount = cutIndex,
                TokensBefore = tokensBefore,
                TokensAfter = tokensAfter,
                Summary = newSummary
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
    }
}
