using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using ModAgent.Compaction;
using ModAgent.Models;
using ModAgent.Providers;
using ModAgent.Tokens;
using Xunit;

namespace ModAgent.Tests
{
    public sealed class ContextCompactorTests
    {
        [Fact]
        public void FindSafeCutIndex_NeverSplitsAssistantToolCallsFromToolResults()
        {
            var history = new List<ChatMessage>
            {
                ChatMessage.User("Turn 1"),
                ChatMessage.Assistant("Reply 1"),
                ChatMessage.User("Turn 2"),
                ChatMessage.Assistant(null, new List<ToolCall>
                {
                    new ToolCall { Id = "c1", Function = new ToolCallFunction { Name = "scan", Arguments = "{}" } },
                    new ToolCall { Id = "c2", Function = new ToolCallFunction { Name = "read", Arguments = "{}" } }
                }),
                ChatMessage.Tool("c1", "scan", "ok1"),
                ChatMessage.Tool("c2", "read", "ok2"),
                ChatMessage.Assistant("Turn 2 done"),
                ChatMessage.User("Turn 3")
            };

            // Even if PreserveLastMessages = 4 lands on index 4 (Tool c1),
            // safe cut must move backward to index 3 (Assistant tool_calls) so c1 & c2 keep their parent!
            int[] tokenCounts = Enumerable.Repeat(100, history.Count).ToArray();
            int cutIndex = ContextCompactor.FindSafeCutIndex(history, tokenCounts, preserveLastMessages: 4, targetHistoryBudgetTokens: 250);

            Assert.Equal(3, cutIndex);
            Assert.Equal(ChatRole.Assistant, history[cutIndex].Role);
            Assert.NotNull(history[cutIndex].ToolCalls);
        }

        [Fact]
        public void FindSafeCutIndex_ReturnsZeroWhenEntireHistoryIsSingleToolChain()
        {
            var history = new List<ChatMessage>
            {
                ChatMessage.Assistant(null, new List<ToolCall>
                {
                    new ToolCall { Id = "c1", Function = new ToolCallFunction { Name = "scan", Arguments = "{}" } }
                }),
                ChatMessage.Tool("c1", "scan", "ok1"),
                ChatMessage.Tool("c2", "scan", "ok2")
            };

            int[] tokenCounts = { 100, 100, 100 };
            int cutIndex = ContextCompactor.FindSafeCutIndex(history, tokenCounts, preserveLastMessages: 1, targetHistoryBudgetTokens: 50);

            Assert.Equal(0, cutIndex);
        }

        [Fact]
        public async Task CompactAsync_RespectsHysteresisAndUsesDedicatedSummarizationProvider()
        {
            var mainProvider = new FakeLlmProvider();
            var summaryProvider = new FakeLlmProvider()
                .Enqueue(new LlmResponse { Content = "Summary: Colonists built a wall and mined 50 steel." });

            var options = new CompactionOptions
            {
                MaxContextTokens = 1000,
                CompactTriggerTokens = 800,
                CompactTargetTokens = 400,
                PreserveLastMessages = 2,
                SummarizationProvider = summaryProvider,
                SummarizationModel = "tiny-summarizer"
            };

            var compactor = new ContextCompactor(options);
            var counter = new HeuristicTokenCounter();
            var session = new AgentSession();

            // Below threshold -> should not compact
            session.History.Add(ChatMessage.User("Hi"));
            session.History.Add(ChatMessage.Assistant("Hello"));
            CompactionResult skipped = await compactor.CompactAsync(session, mainProvider, counter);
            Assert.False(skipped.Compacted);
            Assert.Empty(summaryProvider.RecordedRequests);

            // Push above threshold
            for (int i = 0; i < 6; i++)
            {
                session.History.Add(ChatMessage.User(new string('A', 400)));
                session.History.Add(ChatMessage.Assistant(new string('B', 400)));
            }

            CompactionResult compacted = await compactor.CompactAsync(session, mainProvider, counter);
            Assert.True(compacted.Compacted);
            Assert.True(compacted.CompactedMessageCount > 0);
            Assert.True(compacted.TokensAfter < compacted.TokensBefore);
            Assert.Equal("Summary: Colonists built a wall and mined 50 steel.", session.Summary);
            Assert.True(session.History.Count >= 2);
            Assert.Single(summaryProvider.RecordedRequests);
            Assert.Equal("tiny-summarizer", summaryProvider.RecordedRequests[0].Model);
            Assert.Empty(mainProvider.RecordedRequests);
        }

        [Fact]
        public async Task CompactAsync_SoftPrunesOldestToolResultsFirst_WithoutCallingLlm_AndProtectsLatestToolGroup()
        {
            var llmProvider = new FakeLlmProvider(); // Should NOT be called!
            var compactor = new ContextCompactor(new CompactionOptions
            {
                MaxContextTokens = 1000,
                CompactTriggerTokens = 500,
                CompactTargetTokens = 200,
                PreserveLastMessages = 2,
                EnableSoftToolPruning = true,
                PreserveRecentToolGroups = 1,
                SoftPruningPlaceholder = "[pruned]"
            });

            var session = new AgentSession();
            // Old tool group #1 (should be pruned)
            session.History.Add(ChatMessage.User("Turn 1"));
            session.History.Add(ChatMessage.Assistant(null, new List<ToolCall>
            {
                new ToolCall { Id = "c1", Function = new ToolCallFunction { Name = "scan", Arguments = "{}" } }
            }));
            session.History.Add(ChatMessage.Tool("c1", "scan", new string('R', 1600)));

            // Recent tool group #2 (must NOT be pruned!)
            string recentPayload = new string('L', 200);
            session.History.Add(ChatMessage.Assistant(null, new List<ToolCall>
            {
                new ToolCall { Id = "c2", Function = new ToolCallFunction { Name = "scan", Arguments = "{}" } }
            }));
            session.History.Add(ChatMessage.Tool("c2", "scan", recentPayload));
            session.History.Add(ChatMessage.Assistant("Done."));

            CompactionResult result = await compactor.CompactAsync(session, llmProvider, new HeuristicTokenCounter());

            Assert.True(result.Compacted);
            Assert.Equal(1, result.PrunedToolResultsCount);
            Assert.Equal(0, result.CompactedMessageCount);
            Assert.Equal("[pruned]", session.History[2].Content);
            Assert.Equal(recentPayload, session.History[4].Content);
            Assert.Empty(llmProvider.RecordedRequests);
        }

        [Fact]
        public async Task CompactAsync_ConfiguresReasoningEffortAndExtraBodyParameters()
        {
            var provider = new FakeLlmProvider()
                .Enqueue(new LlmResponse { Content = "Compact summary." })
                .Enqueue(new LlmResponse { Content = "Custom summary." });

            var compactor = new ContextCompactor(new CompactionOptions
            {
                MaxContextTokens = 1000,
                CompactTriggerTokens = 100,
                CompactTargetTokens = 50,
                PreserveLastMessages = 2
            });

            var session = new AgentSession();
            session.History.Add(ChatMessage.User(new string('U', 400)));
            session.History.Add(ChatMessage.Assistant(new string('A', 400)));
            session.History.Add(ChatMessage.User("Keep 1"));
            session.History.Add(ChatMessage.Assistant("Keep 2"));

            CompactionResult first = await compactor.CompactAsync(session, provider, new HeuristicTokenCounter());
            Assert.True(first.Compacted);
            Assert.Equal(1536, provider.RecordedRequests[0].MaxTokens);
            Assert.Equal("none", provider.RecordedRequests[0].ExtraBodyParameters!["reasoning_effort"]);

            var customCompactor = new ContextCompactor(new CompactionOptions
            {
                MaxContextTokens = 1000,
                CompactTriggerTokens = 100,
                CompactTargetTokens = 50,
                PreserveLastMessages = 2,
                SummarizationReasoningEffort = null,
                SummarizationMaxTokens = 2048,
                SummarizationExtraBodyParameters = new Dictionary<string, object>
                {
                    ["thinking"] = false
                }
            });

            session.History.Insert(0, ChatMessage.Assistant(new string('B', 400)));
            session.History.Insert(0, ChatMessage.User(new string('C', 400)));
            CompactionResult second = await customCompactor.CompactAsync(session, provider, new HeuristicTokenCounter());
            Assert.True(second.Compacted);
            Assert.Equal(2048, provider.RecordedRequests[1].MaxTokens);
            Assert.False(provider.RecordedRequests[1].ExtraBodyParameters!.ContainsKey("reasoning_effort"));
            Assert.Equal(false, provider.RecordedRequests[1].ExtraBodyParameters!["thinking"]);
        }

        [Fact]
        public async Task CompactAsync_FallsBackToDeterministicSummary_WhenLlmSummarizerFails()
        {
            var failingProvider = new FakeLlmProvider()
                .Enqueue(_ => throw new LlmException("summarizer failed", HttpStatusCode.BadRequest));

            var compactor = new ContextCompactor(new CompactionOptions
            {
                MaxContextTokens = 1000,
                CompactTriggerTokens = 20,
                CompactTargetTokens = 10,
                PreserveLastMessages = 2,
                EnableSoftToolPruning = false,
                EnableDeterministicFallback = true,
                MaxFallbackSummaryChars = 1200
            });

            var session = new AgentSession();
            session.History.Add(ChatMessage.User("Build kitchen"));
            session.History.Add(ChatMessage.Assistant(null, new List<ToolCall>
            {
                new ToolCall { Id = "c1", Function = new ToolCallFunction { Name = "build_room", Arguments = "{}" } }
            }));
            session.History.Add(ChatMessage.Tool("c1", "build_room", "{\"ok\":true}"));
            session.History.Add(ChatMessage.Assistant("Kitchen queued."));
            session.History.Add(ChatMessage.User("Latest turn"));
            session.History.Add(ChatMessage.Assistant("Latest reply"));

            CompactionResult res = await compactor.CompactAsync(session, failingProvider, new HeuristicTokenCounter());
            Assert.True(res.Compacted);
            Assert.Contains("build_room", session.Summary);
            Assert.Contains("Kitchen queued.", session.Summary);
            Assert.Equal(2, session.History.Count);
        }

        [Fact]
        public void TryDeterministicCompact_PreservesToolCallGroupBoundaries()
        {
            using var session = new AgentSession();
            session.History.Add(ChatMessage.User("Turn 1"));
            session.History.Add(ChatMessage.Assistant("Reply 1"));
            session.History.Add(ChatMessage.Assistant(null, new List<ToolCall>
            {
                new ToolCall { Id = "c1", Function = new ToolCallFunction { Name = "scan", Arguments = "{}" } }
            }));
            session.History.Add(ChatMessage.Tool("c1", "scan", "ok"));
            session.History.Add(ChatMessage.Assistant("Done"));

            bool compacted = ContextCompactor.TryDeterministicCompact(session, preserveLastMessages: 2);
            Assert.True(compacted);
            Assert.Equal(ChatRole.Assistant, session.History[0].Role);
            Assert.Equal(3, session.History.Count);
            Assert.Contains("Reply 1", session.Summary);
        }
    }
}
