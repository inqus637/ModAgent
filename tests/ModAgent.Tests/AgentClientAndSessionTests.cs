using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using ModAgent.Abstractions;
using ModAgent.Compaction;
using ModAgent.Models;
using ModAgent.Providers;
using ModAgent.Skills;
using ModAgent.Tokens;
using ModAgent.Tools;
using Xunit;

namespace ModAgent.Tests
{
    public sealed class AgentClientAndSessionTests
    {
        private sealed class FakeContextProvider : IContextProvider
        {
            public string CurrentState { get; set; } = "Day 1, Steel=100";

            public Task<string?> GetLiveContextAsync(CancellationToken cancellationToken = default)
                => Task.FromResult<string?>(CurrentState);
        }

        private sealed class GameModTools
        {
            public bool ExecutedOnMainThread { get; private set; }

            [AgentTool("z_mine", "Orders mining", RunOnMainThread = true)]
            public string Mine(string target)
            {
                ExecutedOnMainThread = true;
                return $"Mined {target}";
            }

            [AgentTool("a_boom", "Throws error", RunOnMainThread = false)]
            public string Boom()
            {
                throw new InvalidOperationException("Target unreachable");
            }

            [AgentTool("b_huge", "Returns huge payload")]
            public string Huge()
            {
                return new string('X', 200);
            }
        }

        [Fact]
        public async Task RunTurnAsync_AssemblesKvCacheFriendlyRequest_AndExecutesLoopWithMainThreadAndSkills()
        {
            var tools = new GameModTools();
            var registry = new ToolRegistry();
            registry.RegisterFromObject(tools);

            var skills = new InMemorySkillProvider()
                .AddSkill("z_combat", "Combat tactics", "Take cover behind walls.")
                .AddSkill("a_farming", "Crop guide", "Grow rice in rich soil.");

            var contextProvider = new FakeContextProvider { CurrentState = "Day 4, Food=25" };
            var dispatcher = new FakeMainThreadDispatcher();
            var observer = new RecordingObserver();

            var llm = new FakeLlmProvider()
                // Step 1: load_skill("a_farming")
                .Enqueue(new LlmResponse
                {
                    FinishReason = "tool_calls",
                    ToolCalls = new List<ToolCall>
                    {
                        new ToolCall
                        {
                            Id = "call_1",
                            Function = new ToolCallFunction { Name = "load_skill", Arguments = "{\"name\":\"a_farming\"}" }
                        }
                    },
                    Usage = new TokenUsage { PromptTokens = 200, CompletionTokens = 20, TotalTokens = 220 }
                })
                // Step 2: z_mine (RunOnMainThread = true)
                .Enqueue(new LlmResponse
                {
                    FinishReason = "tool_calls",
                    ToolCalls = new List<ToolCall>
                    {
                        new ToolCall
                        {
                            Id = "call_2",
                            Function = new ToolCallFunction { Name = "z_mine", Arguments = "{\"target\":\"Gold\"}" }
                        }
                    },
                    Usage = new TokenUsage { PromptTokens = 260, CompletionTokens = 18, TotalTokens = 278 }
                })
                // Step 3: final answer
                .Enqueue(new LlmResponse
                {
                    FinishReason = "stop",
                    Content = "Farming skill loaded and Gold mined.",
                    Usage = new TokenUsage { PromptTokens = 300, CompletionTokens = 12, TotalTokens = 312 }
                });

            var client = new AgentClient(
                llm,
                new AgentClientOptions { SystemPrompt = "Base system prompt", MaxContextTokens = 4096 },
                registry,
                skills,
                contextProvider,
                mainThreadDispatcher: dispatcher,
                observer: observer);

            using var session = new AgentSession { Summary = "Previous day summary." };
            AgentTurnResult result = await client.RunTurnAsync(session, "Start farming and mine gold");

            Assert.Equal(AgentStopReason.Completed, result.StopReason);
            Assert.Equal(2, result.Iterations);
            Assert.Equal("Farming skill loaded and Gold mined.", result.FinalResponse);
            Assert.Equal(1, dispatcher.DispatchCount); // Only z_mine had RunOnMainThread = true
            Assert.True(tools.ExecutedOnMainThread);
            Assert.Contains("a_farming", session.ActivatedSkills);

            // Verify KV-cache ordering on first request
            LlmRequest req1 = llm.RecordedRequests[0];
            Assert.Equal(ChatRole.System, req1.Messages[0].Role);
            string sys = req1.Messages[0].Content!;
            Assert.StartsWith("Base system prompt", sys);
            int idxFarming = sys.IndexOf("- a_farming:", StringComparison.Ordinal);
            int idxCombat = sys.IndexOf("- z_combat:", StringComparison.Ordinal);
            Assert.True(idxFarming > 0 && idxCombat > idxFarming);

            // Block 2: Tools sorted alphabetically (a_boom, b_huge, load_skill, z_mine)
            Assert.NotNull(req1.Tools);
            Assert.Equal(
                new[] { "a_boom", "b_huge", "load_skill", "z_mine" },
                req1.Tools!.Select(t => t.Name).ToArray());

            // Block 3: Summary then User message
            Assert.Contains("Previous day summary.", req1.Messages[1].Content);
            Assert.Equal(ChatRole.User, req1.Messages[2].Role);
            Assert.Equal("Start farming and mine gold", req1.Messages[2].Content);

            // Block 4: Live context at very tail, NOT saved in session.History
            Assert.Contains("Day 4, Food=25", req1.Messages[req1.Messages.Count - 1].Content);
            Assert.DoesNotContain(session.History, m => m.Content != null && m.Content.Contains("Day 4, Food=25"));

            // Verify observer events
            Assert.Contains("RequestStarted", observer.Events);
            Assert.Contains("RequestCompleted", observer.Events);
            Assert.Contains("ToolExecuting:load_skill", observer.Events);
            Assert.Contains("ToolExecuted:z_mine:err=False", observer.Events);
            Assert.Contains("UsageUpdated:300/12/4096", observer.Events);
        }

        [Fact]
        public async Task RunTurnAsync_ReturnsErrorsAsData_AndEnforcesToolResultGuard()
        {
            var registry = new ToolRegistry();
            registry.RegisterFromObject(new GameModTools());

            var llm = new FakeLlmProvider()
                .Enqueue(new LlmResponse
                {
                    FinishReason = "tool_calls",
                    ToolCalls = new List<ToolCall>
                    {
                        new ToolCall { Id = "c1", Function = new ToolCallFunction { Name = "a_boom", Arguments = "{}" } },
                        new ToolCall { Id = "c2", Function = new ToolCallFunction { Name = "missing_tool", Arguments = "{}" } },
                        new ToolCall { Id = "c3", Function = new ToolCallFunction { Name = "b_huge", Arguments = "{}" } }
                    }
                })
                .Enqueue(new LlmResponse
                {
                    FinishReason = "stop",
                    Content = "Handled errors and truncated payload."
                });

            var client = new AgentClient(
                llm,
                new AgentClientOptions { MaxToolResultChars = 50 },
                registry);

            using var session = new AgentSession();
            AgentTurnResult result = await client.RunTurnAsync(session, "Run tools");

            Assert.Equal(3, result.ToolInvocations.Count);
            Assert.True(result.ToolInvocations[0].IsError);
            Assert.StartsWith("Error: Target unreachable", result.ToolInvocations[0].Result);
            Assert.True(result.ToolInvocations[1].IsError);
            Assert.Contains("not registered", result.ToolInvocations[1].Result);

            Assert.False(result.ToolInvocations[2].IsError);
            Assert.Contains("... [truncated: 150 chars omitted]", result.ToolInvocations[2].Result);
            Assert.StartsWith(new string('X', 50), result.ToolInvocations[2].Result);
        }

        [Fact]
        public async Task RunTurnAsync_EnforcesMaxToolIterationsWithForcedFinalResponse()
        {
            var registry = new ToolRegistry();
            registry.RegisterFromObject(new GameModTools());

            var llm = new FakeLlmProvider()
                .Enqueue(new LlmResponse
                {
                    FinishReason = "tool_calls",
                    ToolCalls = new List<ToolCall>
                    {
                        new ToolCall { Id = "c1", Function = new ToolCallFunction { Name = "z_mine", Arguments = "{\"target\":\"Iron\"}" } }
                    }
                })
                .Enqueue(new LlmResponse
                {
                    FinishReason = "tool_calls",
                    ToolCalls = new List<ToolCall>
                    {
                        new ToolCall { Id = "c2", Function = new ToolCallFunction { Name = "z_mine", Arguments = "{\"target\":\"Copper\"}" } }
                    }
                })
                .Enqueue(new LlmResponse
                {
                    FinishReason = "stop",
                    Content = "Forced summary after hitting limit."
                });

            var client = new AgentClient(
                llm,
                new AgentClientOptions { MaxToolIterations = 2, ForceFinalResponseOnMaxIterations = true },
                registry);

            using var session = new AgentSession();
            AgentTurnResult result = await client.RunTurnAsync(session, "Keep mining");

            Assert.Equal(AgentStopReason.MaxIterationsReached, result.StopReason);
            Assert.Equal(2, result.Iterations);
            Assert.Equal("Forced summary after hitting limit.", result.FinalResponse);
            Assert.Equal(3, llm.RecordedRequests.Count);
            Assert.Null(llm.RecordedRequests[2].Tools); // Final request has no tools
        }

        [Fact]
        public async Task RunTurnAsync_ParallelToolCalls_PreservesResultOrder()
        {
            var registry = new ToolRegistry();
            registry.Register(
                "slow",
                "Slow tool",
                new Func<string, Task<string>>(async id =>
                {
                    await Task.Delay(id == "1" ? 40 : 5);
                    return $"res:{id}";
                }));

            var llm = new FakeLlmProvider()
                .Enqueue(new LlmResponse
                {
                    FinishReason = "tool_calls",
                    ToolCalls = new List<ToolCall>
                    {
                        new ToolCall { Id = "c1", Function = new ToolCallFunction { Name = "slow", Arguments = "{\"id\":\"1\"}" } },
                        new ToolCall { Id = "c2", Function = new ToolCallFunction { Name = "slow", Arguments = "{\"id\":\"2\"}" } }
                    }
                })
                .Enqueue(new LlmResponse { FinishReason = "stop", Content = "Done" });

            var client = new AgentClient(llm, new AgentClientOptions { ParallelToolCalls = true }, registry);
            using var session = new AgentSession();
            AgentTurnResult result = await client.RunTurnAsync(session, "Run parallel");

            Assert.Equal(new[] { "c1", "c2" }, result.ToolInvocations.Select(r => r.ToolCallId).ToArray());
            Assert.Equal("res:1", result.ToolInvocations[0].Result);
            Assert.Equal("res:2", result.ToolInvocations[1].Result);
        }

        [Fact]
        public async Task AgentSession_SerializeAndDeserialize_PreservesFullStateAndThreadSafety()
        {
            using var session = new AgentSession
            {
                Summary = "Settled in temperate forest."
            };
            session.ActivatedSkills.Add("medical");
            session.Metadata["save_name"] = "Colony42";
            session.History.Add(ChatMessage.User("Build hospital"));
            session.History.Add(ChatMessage.Assistant("Building beds."));
            session.RecordUsage(new TokenUsage { PromptTokens = 150, CompletionTokens = 30, TotalTokens = 180 }, session.History.Count);

            string json = session.Serialize(indented: true);
            using AgentSession restored = AgentSession.Deserialize(json);

            Assert.Equal(session.SessionId, restored.SessionId);
            Assert.Equal("Settled in temperate forest.", restored.Summary);
            Assert.Contains("MEDICAL", restored.ActivatedSkills); // OrdinalIgnoreCase preserved!
            Assert.Equal("Colony42", restored.Metadata["save_name"]);
            Assert.Equal(2, restored.History.Count);
            Assert.Equal(150, restored.LastPromptTokens);
            Assert.Equal(30, restored.LastCompletionTokens);
            Assert.True(restored.HasActualUsage);

            // Verify SemaphoreSlim serializes concurrent turns without history corruption
            int activeCount = 0;
            int maxObservedConcurrent = 0;
            var llm = new FakeLlmProvider()
                .Enqueue(_ =>
                {
                    int current = Interlocked.Increment(ref activeCount);
                    if (current > maxObservedConcurrent) maxObservedConcurrent = current;
                    Thread.Sleep(25);
                    Interlocked.Decrement(ref activeCount);
                    return new LlmResponse { FinishReason = "stop", Content = "Reply 1" };
                })
                .Enqueue(_ =>
                {
                    int current = Interlocked.Increment(ref activeCount);
                    if (current > maxObservedConcurrent) maxObservedConcurrent = current;
                    Thread.Sleep(25);
                    Interlocked.Decrement(ref activeCount);
                    return new LlmResponse { FinishReason = "stop", Content = "Reply 2" };
                });

            var client = new AgentClient(llm);
            await Task.WhenAll(
                client.RunTurnAsync(restored, "Msg A"),
                client.RunTurnAsync(restored, "Msg B"));

            Assert.Equal(1, maxObservedConcurrent);
            Assert.Equal(6, restored.History.Count);
        }

        [Fact]
        public async Task RunTurnAsync_TriggersCompactionAndFiresCompactionEvents()
        {
            var observer = new RecordingObserver();
            var llm = new FakeLlmProvider()
                .Enqueue(new LlmResponse { FinishReason = "stop", Content = "Old reply", Usage = new TokenUsage { PromptTokens = 900, CompletionTokens = 50 } })
                .Enqueue(new LlmResponse { FinishReason = "stop", Content = "Compacted summary of earlier turns." })
                .Enqueue(new LlmResponse { FinishReason = "stop", Content = "Fresh reply", Usage = new TokenUsage { PromptTokens = 300, CompletionTokens = 20 } });

            var compactor = new ContextCompactor(new CompactionOptions
            {
                MaxContextTokens = 1000,
                CompactTriggerTokens = 800,
                CompactTargetTokens = 400,
                PreserveLastMessages = 2
            });

            var client = new AgentClient(
                llm,
                new AgentClientOptions { MaxContextTokens = 1000 },
                compactor: compactor,
                observer: observer);

            using var session = new AgentSession();
            session.History.Add(ChatMessage.User("Earlier 1"));
            session.History.Add(ChatMessage.Assistant("Earlier 2"));

            await client.RunTurnAsync(session, "Turn 1");
            Assert.Equal(950, session.EstimatedContextTokens);

            AgentTurnResult turn2 = await client.RunTurnAsync(session, "Turn 2 triggers compaction");
            Assert.True(turn2.CompactionTriggered);
            Assert.Equal("Compacted summary of earlier turns.", session.Summary);
            Assert.Contains("CompactionStarted", observer.Events);
            Assert.Contains(observer.Events, e => e.StartsWith("CompactionCompleted:"));
        }

        [Fact]
        public async Task RunTurnAsync_PropagatesFinishReason_Telemetry_AndCustomToolResultTruncator()
        {
            var registry = new ToolRegistry();
            registry.Register("big_json", "Returns long JSON", new Func<string>(() => "{\"items\":[1,2,3,4,5,6,7,8,9]}"));

            var observer = new RecordingObserver();
            var llm = new FakeLlmProvider()
                .Enqueue(new LlmResponse
                {
                    FinishReason = "tool_calls",
                    ToolCalls = new List<ToolCall>
                    {
                        new ToolCall { Id = "c1", Function = new ToolCallFunction { Name = "big_json", Arguments = "{}" } }
                    }
                })
                .Enqueue(new LlmResponse
                {
                    FinishReason = "length",
                    Content = "Partial output truncated at max_tokens"
                });

            var options = new AgentClientOptions
            {
                SystemPrompt = "Sys",
                MaxToolResultChars = 15,
                ToolResultTruncator = (raw, max) => $"{{\"truncated\":true,\"len\":{raw.Length},\"head\":\"{raw.Substring(0, Math.Min(max, raw.Length))}\"}}"
            };

            var client = new AgentClient(llm, options, registry, observer: observer);
            using var session = new AgentSession();

            AgentTurnResult result = await client.RunTurnAsync(session, "Inspect items");

            Assert.Equal("length", result.FinishReason);
            Assert.Contains("FinishReason:length", observer.Events);
            Assert.Equal(2, observer.PreparedTelemetries.Count);
            Assert.True(observer.PreparedTelemetries[0].MessagesChars > 0);
            Assert.True(observer.PreparedTelemetries[0].ToolsSchemaChars > 0);
            Assert.Equal(1, observer.PreparedTelemetries[0].ToolCount);

            Assert.Single(result.ToolInvocations);
            Assert.StartsWith("{\"truncated\":true,\"len\":", result.ToolInvocations[0].Result);
        }

        [Fact]
        public async Task AgentSession_TryAcquireLock_AndThrowIfSessionBusy_PreventConcurrentWait()
        {
            using var session = new AgentSession();
            Assert.False(session.IsBusy);

            Assert.True(session.TryAcquireLock(out IDisposable? heldLock));
            Assert.True(session.IsBusy);
            Assert.False(session.TryAcquireLock(out IDisposable? secondLock));
            Assert.Null(secondLock);

            var client = new AgentClient(
                new FakeLlmProvider().Enqueue(new LlmResponse { FinishReason = "stop", Content = "ok" }),
                new AgentClientOptions { ThrowIfSessionBusy = true });

            await Assert.ThrowsAsync<AgentSessionBusyException>(() => client.RunTurnAsync(session, "Concurrent call"));

            heldLock!.Dispose();
            Assert.False(session.IsBusy);

            AgentTurnResult ok = await client.RunTurnAsync(session, "Now free");
            Assert.Equal("ok", ok.FinalResponse);
        }

        private sealed class CountingContextProvider : IContextProvider
        {
            public int CallCount { get; private set; }
            public string Payload { get; set; } = new string('L', 200);

            public Task<string?> GetLiveContextAsync(CancellationToken cancellationToken = default)
            {
                CallCount++;
                return Task.FromResult<string?>(Payload);
            }
        }

        [Fact]
        public async Task RunTurnAsync_RecoversFromContextOverflow_ViaForcedCompactionAndRetry()
        {
            var observer = new RecordingObserver();
            var llm = new FakeLlmProvider()
                // Attempt 1 hits server n_ctx rejection
                .Enqueue(_ => throw new LlmException("request exceeds context length (n_ctx=1024)", HttpStatusCode.BadRequest))
                // Forced summarization inside ContextCompactor succeeds (or falls back deterministically)
                .Enqueue(new LlmResponse { Content = "Compact summary before retry." })
                // Retry succeeds with compacted session
                .Enqueue(new LlmResponse { FinishReason = "stop", Content = "Recovered after compaction." });

            var compactor = new ContextCompactor(new CompactionOptions
            {
                MaxContextTokens = 10000,
                PreserveLastMessages = 2,
                EnableDeterministicFallback = true
            });

            var options = new AgentClientOptions
            {
                SystemPrompt = "Sys",
                EnableOverflowRecovery = true
            };

            var client = new AgentClient(llm, options, compactor: compactor, observer: observer);
            using var session = new AgentSession();
            session.History.Add(ChatMessage.User("Old task 1"));
            session.History.Add(ChatMessage.Assistant("Old reply 1"));
            session.History.Add(ChatMessage.User("Old task 2"));
            session.History.Add(ChatMessage.Assistant("Old reply 2"));

            AgentTurnResult res = await client.RunTurnAsync(session, "Current question");
            Assert.True(res.CompactionTriggered);
            Assert.Equal("Recovered after compaction.", res.FinalResponse);
            Assert.Equal("Compact summary before retry.", session.Summary);
            Assert.Contains("CompactionStarted", observer.Events);
        }

        [Fact]
        public async Task RunTurnAsync_RollsBackDanglingToolCallTurn_OnFailure()
        {
            var registry = new ToolRegistry();
            registry.Register("ping", "Ping tool", new Func<string>(() => "pong"));

            var llm = new FakeLlmProvider()
                .Enqueue(new LlmResponse
                {
                    FinishReason = "tool_calls",
                    ToolCalls = new List<ToolCall>
                    {
                        new ToolCall { Id = "c1", Function = new ToolCallFunction { Name = "ping", Arguments = "{}" } }
                    }
                })
                .Enqueue(_ => throw new LlmException("upstream crash", HttpStatusCode.InternalServerError));

            var client = new AgentClient(llm, new AgentClientOptions
            {
                SystemPrompt = "Sys",
                RollbackIncompleteTurnOnFailure = true
            }, registry);

            using var session = new AgentSession();
            session.History.Add(ChatMessage.User("Healthy prior"));
            session.History.Add(ChatMessage.Assistant("Healthy answer"));

            await Assert.ThrowsAsync<LlmException>(() => client.RunTurnAsync(session, "Broken turn"));
            Assert.Equal(2, session.History.Count);
            Assert.Equal("Healthy answer", session.History[1].Content);
        }

        [Fact]
        public async Task RunTurnAsync_FetchesLiveContextOncePerIteration_EvenWhenPreTurnCompactionRuns()
        {
            var liveProvider = new CountingContextProvider { Payload = new string('S', 400) };
            var llm = new FakeLlmProvider()
                .Enqueue(new LlmResponse { Content = "Summary." })
                .Enqueue(new LlmResponse { FinishReason = "stop", Content = "Turn complete." });

            var compactor = new ContextCompactor(new CompactionOptions
            {
                MaxContextTokens = 300,
                CompactTriggerTokens = 200,
                CompactTargetTokens = 100,
                PreserveLastMessages = 2
            });

            var client = new AgentClient(
                llm,
                new AgentClientOptions { SystemPrompt = "Sys" },
                contextProvider: liveProvider,
                compactor: compactor);

            using var session = new AgentSession();
            session.History.Add(ChatMessage.User(new string('A', 200)));
            session.History.Add(ChatMessage.Assistant(new string('B', 200)));
            session.History.Add(ChatMessage.User(new string('C', 200)));
            session.History.Add(ChatMessage.Assistant(new string('D', 200)));

            AgentTurnResult res = await client.RunTurnAsync(session, "Check status");
            Assert.True(res.CompactionTriggered);
            Assert.Equal("Turn complete.", res.FinalResponse);
            Assert.Equal(1, liveProvider.CallCount);
        }
    }
}
