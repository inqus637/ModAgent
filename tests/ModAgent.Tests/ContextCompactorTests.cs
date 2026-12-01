using System.Collections.Generic;
using System.Linq;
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
    }
}
