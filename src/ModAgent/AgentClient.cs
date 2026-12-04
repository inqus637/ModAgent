using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ModAgent.Abstractions;
using ModAgent.Compaction;
using ModAgent.Models;
using ModAgent.Providers;
using ModAgent.Skills;
using ModAgent.Tokens;
using ModAgent.Tools;

namespace ModAgent
{
    /// <summary>
    /// Main orchestrator executing the KV-cache friendly LLM agent loop with tools, skills, live context, and compaction.
    /// </summary>
    public sealed class AgentClient
    {
        private readonly ILlmProvider _llmProvider;
        private readonly AgentClientOptions _options;
        private readonly IToolRegistry _toolRegistry;
        private readonly ISkillProvider? _skillProvider;
        private readonly IContextProvider? _contextProvider;
        private readonly ITokenCounter _tokenCounter;
        private readonly IContextCompactor? _compactor;
        private readonly IMainThreadDispatcher? _mainThreadDispatcher;
        private readonly IAgentLogger _logger;
        private readonly List<IAgentObserver> _observers = new List<IAgentObserver>();
        private readonly object _observersLock = new object();

        public event Action<LlmRequestTelemetry>? OnRequestPrepared;
        public event Action? OnRequestStarted;
        public event Action<string?>? OnResponseFinishReason;
        public event Action? OnRequestCompleted;
        public event Action<string, string>? OnToolExecuting;
        public event Action<string, string, long, bool>? OnToolExecuted;
        public event Action? OnCompactionStarted;
        public event Action<int, int>? OnCompactionCompleted;
        public event Action<int, int, int>? OnUsageUpdated;

        public AgentClient(
            ILlmProvider llmProvider,
            AgentClientOptions? options = null,
            IToolRegistry? toolRegistry = null,
            ISkillProvider? skillProvider = null,
            IContextProvider? contextProvider = null,
            ITokenCounter? tokenCounter = null,
            IContextCompactor? compactor = null,
            IMainThreadDispatcher? mainThreadDispatcher = null,
            IAgentLogger? logger = null,
            IAgentObserver? observer = null)
        {
            _llmProvider = llmProvider ?? throw new ArgumentNullException(nameof(llmProvider));
            _options = options ?? new AgentClientOptions();
            _toolRegistry = toolRegistry ?? new ToolRegistry();
            _skillProvider = skillProvider;
            _contextProvider = contextProvider;
            _tokenCounter = tokenCounter ?? new HeuristicTokenCounter();
            _compactor = compactor;
            _mainThreadDispatcher = mainThreadDispatcher;
            _logger = logger ?? NullAgentLogger.Instance;

            if (observer != null)
            {
                _observers.Add(observer);
            }
        }

        public void AddObserver(IAgentObserver observer)
        {
            if (observer == null)
            {
                throw new ArgumentNullException(nameof(observer));
            }

            lock (_observersLock)
            {
                if (!_observers.Contains(observer))
                {
                    _observers.Add(observer);
                }
            }
        }

        public bool RemoveObserver(IAgentObserver observer)
        {
            if (observer == null)
            {
                return false;
            }

            lock (_observersLock)
            {
                return _observers.Remove(observer);
            }
        }

        public async Task<AgentTurnResult> RunTurnAsync(
            AgentSession session,
            string userMessage,
            CancellationToken cancellationToken = default)
        {
            if (session == null)
            {
                throw new ArgumentNullException(nameof(session));
            }

            if (userMessage == null)
            {
                throw new ArgumentNullException(nameof(userMessage));
            }

            IDisposable sessionLock;
            if (_options.ThrowIfSessionBusy)
            {
                if (!session.TryAcquireLock(out IDisposable? tryLock) || tryLock == null)
                {
                    throw new AgentSessionBusyException(session.SessionId);
                }

                sessionLock = tryLock;
            }
            else
            {
                sessionLock = await session.AcquireLockAsync(cancellationToken).ConfigureAwait(false);
            }

            using (sessionLock)
            {
                int preTurnHistoryCount = session.History.Count;
                string? preTurnSummary = session.Summary;

                try
                {
                    session.History.Add(ChatMessage.User(userMessage));

                    var turnResult = new AgentTurnResult();
                    var skillLock = new object();
                    LoadSkillTool? builtInLoadSkill = CreateBuiltInLoadSkillTool(session, skillLock);

                    int iterations = 0;

                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        string? liveContext = await FetchLiveContextAsync(cancellationToken).ConfigureAwait(false);
                        int staticTokens = await CountStaticPrefixTokensAsync(builtInLoadSkill, includeTools: true, cancellationToken).ConfigureAwait(false);
                        int liveTokens = await CountLiveContextTokensAsync(liveContext, cancellationToken).ConfigureAwait(false);

                        bool compactedNow = await TryCompactSessionAsync(session, staticTokens, liveTokens, cancellationToken).ConfigureAwait(false);
                        if (compactedNow)
                        {
                            turnResult.CompactionTriggered = true;
                        }

                        LlmResponse response = await SendWithOverflowRecoveryAsync(
                            session,
                            builtInLoadSkill,
                            includeTools: true,
                            liveContext,
                            staticTokens,
                            liveTokens,
                            turnResult,
                            cancellationToken).ConfigureAwait(false);

                        session.History.Add(ChatMessage.Assistant(response.Content, response.ToolCalls));
                        if (response.Usage != null)
                        {
                            session.HistoryCountAtLastUsage = session.History.Count;
                        }

                        if (response.ToolCalls == null || response.ToolCalls.Count == 0)
                        {
                            if (_options.EnableOverflowRecovery &&
                                _compactor != null &&
                                string.Equals(response.FinishReason, "length", StringComparison.OrdinalIgnoreCase))
                            {
                                bool trimmed = await TryForceCompactSessionAsync(session, staticTokens, liveTokens, cancellationToken).ConfigureAwait(false);
                                if (trimmed)
                                {
                                    turnResult.CompactionTriggered = true;
                                }
                            }

                            turnResult.FinalResponse = response.Content ?? string.Empty;
                            turnResult.FinishReason = response.FinishReason;
                            turnResult.StopReason = AgentStopReason.Completed;
                            turnResult.Iterations = iterations;
                            return turnResult;
                        }

                        if (iterations >= _options.MaxToolIterations)
                        {
                            return await HandleMaxIterationsReachedAsync(
                                session,
                                builtInLoadSkill,
                                turnResult,
                                iterations,
                                response.Content,
                                cancellationToken).ConfigureAwait(false);
                        }

                        iterations++;

                        List<ToolInvocationRecord> records = await ExecuteToolCallsAsync(
                            response.ToolCalls,
                            builtInLoadSkill,
                            cancellationToken).ConfigureAwait(false);

                        foreach (ToolInvocationRecord record in records)
                        {
                            turnResult.ToolInvocations.Add(record);
                            session.History.Add(ChatMessage.Tool(record.ToolCallId, record.ToolName, record.Result));
                        }

                        if (iterations >= _options.MaxToolIterations)
                        {
                            return await HandleMaxIterationsReachedAsync(
                                session,
                                builtInLoadSkill,
                                turnResult,
                                iterations,
                                null,
                                cancellationToken).ConfigureAwait(false);
                        }
                    }
                }
                catch
                {
                    if (_options.RollbackIncompleteTurnOnFailure)
                    {
                        RestoreCleanSessionTail(session, preTurnHistoryCount, preTurnSummary);
                    }

                    throw;
                }
            }
        }

        private async Task<AgentTurnResult> HandleMaxIterationsReachedAsync(
            AgentSession session,
            LoadSkillTool? builtInLoadSkill,
            AgentTurnResult turnResult,
            int iterations,
            string? fallbackContent,
            CancellationToken cancellationToken)
        {
            turnResult.Iterations = iterations;
            turnResult.StopReason = AgentStopReason.MaxIterationsReached;

            if (_options.ForceFinalResponseOnMaxIterations)
            {
                string? liveContext = await FetchLiveContextAsync(cancellationToken).ConfigureAwait(false);
                int staticTokens = await CountStaticPrefixTokensAsync(builtInLoadSkill, includeTools: false, cancellationToken).ConfigureAwait(false);
                int liveTokens = await CountLiveContextTokensAsync(liveContext, cancellationToken).ConfigureAwait(false);

                LlmResponse finalResponse = await SendWithOverflowRecoveryAsync(
                    session,
                    builtInLoadSkill,
                    includeTools: false,
                    liveContext,
                    staticTokens,
                    liveTokens,
                    turnResult,
                    cancellationToken).ConfigureAwait(false);

                session.History.Add(ChatMessage.Assistant(finalResponse.Content));
                if (finalResponse.Usage != null)
                {
                    session.HistoryCountAtLastUsage = session.History.Count;
                }

                turnResult.FinalResponse = finalResponse.Content ?? string.Empty;
                turnResult.FinishReason = finalResponse.FinishReason;
            }
            else
            {
                turnResult.FinalResponse = fallbackContent ?? string.Empty;
            }

            return turnResult;
        }

        private async Task<LlmResponse> SendLlmRequestAsync(
            LlmRequest request,
            AgentSession session,
            AgentTurnResult turnResult,
            CancellationToken cancellationToken)
        {
            LlmRequestTelemetry telemetry = ComputeRequestTelemetry(request);
            NotifyRequestPrepared(telemetry);

            NotifyRequestStarted();
            LlmResponse response;
            try
            {
                response = await _llmProvider.CompleteAsync(request, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                NotifyRequestCompleted();
            }

            turnResult.FinishReason = response.FinishReason;
            NotifyResponseFinishReason(response.FinishReason);

            if (response.Usage != null)
            {
                turnResult.PromptTokens = response.Usage.PromptTokens;
                turnResult.CompletionTokens += response.Usage.CompletionTokens;
                session.RecordUsage(response.Usage, session.History.Count);

                int maxCtx = _compactor?.Options.MaxContextTokens ?? _options.MaxContextTokens;
                NotifyUsageUpdated(response.Usage.PromptTokens, response.Usage.CompletionTokens, maxCtx);
            }

            return response;
        }

        private async Task<string?> FetchLiveContextAsync(CancellationToken cancellationToken)
        {
            if (_contextProvider == null)
            {
                return null;
            }

            return await _contextProvider.GetLiveContextAsync(cancellationToken).ConfigureAwait(false);
        }

        private async Task<int> CountStaticPrefixTokensAsync(
            LoadSkillTool? builtInLoadSkill,
            bool includeTools,
            CancellationToken cancellationToken)
        {
            string staticSystemPrompt = BuildStaticSystemPrompt();
            int staticTokens = string.IsNullOrEmpty(staticSystemPrompt)
                ? 0
                : await _tokenCounter.CountTokensAsync(staticSystemPrompt, cancellationToken).ConfigureAwait(false);

            if (includeTools)
            {
                List<LlmToolDefinition> tools = BuildSortedToolDefinitions(builtInLoadSkill);
                for (int i = 0; i < tools.Count; i++)
                {
                    LlmToolDefinition tool = tools[i];
                    staticTokens += await _tokenCounter.CountTokensAsync(
                        tool.Name + " " + tool.Description + " " + tool.ParametersSchema.ToString(Newtonsoft.Json.Formatting.None),
                        cancellationToken).ConfigureAwait(false);
                }
            }

            return staticTokens;
        }

        private async Task<int> CountLiveContextTokensAsync(string? liveContext, CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(liveContext))
            {
                return 0;
            }

            string formatted = (_options.LiveContextMessagePrefix ?? string.Empty) + liveContext;
            return await _tokenCounter.CountTokensAsync(formatted, cancellationToken).ConfigureAwait(false) + 4;
        }

        private async Task<LlmResponse> SendWithOverflowRecoveryAsync(
            AgentSession session,
            LoadSkillTool? builtInLoadSkill,
            bool includeTools,
            string? liveContext,
            int staticTokens,
            int liveTokens,
            AgentTurnResult turnResult,
            CancellationToken cancellationToken)
        {
            const int maxRecoveryAttempts = 2;
            for (int attempt = 0; ; attempt++)
            {
                LlmRequest request = await BuildLlmRequestInternalAsync(
                    session,
                    builtInLoadSkill,
                    includeTools,
                    hasPreloadedLiveContext: true,
                    preloadedLiveContext: liveContext,
                    cancellationToken).ConfigureAwait(false);

                try
                {
                    return await SendLlmRequestAsync(request, session, turnResult, cancellationToken).ConfigureAwait(false);
                }
                catch (LlmException ex) when (_options.EnableOverflowRecovery &&
                                              _compactor != null &&
                                              attempt < maxRecoveryAttempts &&
                                              IsContextOverflowException(ex))
                {
                    bool recovered = await TryForceCompactSessionAsync(session, staticTokens, liveTokens, cancellationToken).ConfigureAwait(false);
                    if (!recovered)
                    {
                        throw;
                    }

                    turnResult.CompactionTriggered = true;
                }
            }
        }

        private async Task<bool> TryCompactSessionAsync(
            AgentSession session,
            int staticTokens,
            int liveTokens,
            CancellationToken cancellationToken)
        {
            if (_compactor == null)
            {
                return false;
            }

            int currentTokens = await EstimateCurrentContextTokensAsync(session, staticTokens, liveTokens, cancellationToken).ConfigureAwait(false);
            if (!_compactor.ShouldCompact(currentTokens))
            {
                return false;
            }

            NotifyCompactionStarted();
            CompactionResult result = await _compactor.CompactAsync(
                session,
                _llmProvider,
                _tokenCounter,
                staticTokens + liveTokens,
                cancellationToken).ConfigureAwait(false);

            if (result.Compacted)
            {
                NotifyCompactionCompleted(result.TokensBefore, result.TokensAfter);
            }

            return result.Compacted;
        }

        private async Task<bool> TryForceCompactSessionAsync(
            AgentSession session,
            int staticTokens,
            int liveTokens,
            CancellationToken cancellationToken)
        {
            if (_compactor == null)
            {
                return false;
            }

            NotifyCompactionStarted();
            CompactionResult result;
            if (_compactor is IOverflowCompactor overflowCompactor)
            {
                result = await overflowCompactor.ForceCompactAsync(
                    session,
                    _llmProvider,
                    _tokenCounter,
                    staticTokens + liveTokens,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                session.HasActualUsage = false;
                session.LastPromptTokens = 0;
                session.LastCompletionTokens = 0;
                session.HistoryCountAtLastUsage = 0;
                result = await _compactor.CompactAsync(
                    session,
                    _llmProvider,
                    _tokenCounter,
                    staticTokens + liveTokens,
                    cancellationToken).ConfigureAwait(false);
            }

            if (result.Compacted)
            {
                NotifyCompactionCompleted(result.TokensBefore, result.TokensAfter);
            }

            return result.Compacted;
        }

        private async Task<int> EstimateCurrentContextTokensAsync(
            AgentSession session,
            int staticPrefixTokens,
            int liveContextTokens,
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

                    tracked += await _tokenCounter.CountTokensAsync(delta, cancellationToken).ConfigureAwait(false);
                }

                return tracked;
            }

            int summaryTokens = string.IsNullOrEmpty(session.Summary)
                ? 0
                : await _tokenCounter.CountTokensAsync(session.Summary!, cancellationToken).ConfigureAwait(false) + 6;

            int historyTokens = await _tokenCounter.CountTokensAsync(session.History, cancellationToken).ConfigureAwait(false);
            return staticPrefixTokens + liveContextTokens + summaryTokens + historyTokens;
        }

        internal static bool IsContextOverflowException(Exception ex)
        {
            for (Exception? cur = ex; cur != null; cur = cur.InnerException)
            {
                if (cur is LlmException llmEx)
                {
                    if (llmEx.StatusCode == HttpStatusCode.RequestEntityTooLarge)
                    {
                        return true;
                    }

                    if ((llmEx.StatusCode == HttpStatusCode.BadRequest || llmEx.StatusCode == null) &&
                        (ContainsContextOverflowKeyword(llmEx.Message) || ContainsContextOverflowKeyword(llmEx.ResponseBody)))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        private static bool ContainsContextOverflowKeyword(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            return text!.IndexOf("n_ctx", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf("context length", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf("context_length", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf("exceeds context", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf("maximum context", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf("too many tokens", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   text.IndexOf("prompt is too long", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void RestoreCleanSessionTail(AgentSession session, int preTurnHistoryCount, string? preTurnSummary)
        {
            if (string.Equals(session.Summary, preTurnSummary, StringComparison.Ordinal) &&
                session.History.Count >= preTurnHistoryCount)
            {
                while (session.History.Count > preTurnHistoryCount)
                {
                    session.History.RemoveAt(session.History.Count - 1);
                }

                return;
            }

            while (session.History.Count > 0)
            {
                ChatMessage last = session.History[session.History.Count - 1];
                if (last.Role == ChatRole.Assistant && last.ToolCalls != null && last.ToolCalls.Count > 0)
                {
                    session.History.RemoveAt(session.History.Count - 1);
                    continue;
                }

                break;
            }
        }

        /// <summary>
        /// Builds a KV-cache friendly <see cref="LlmRequest"/> with strict static-to-dynamic ordering:
        /// Block 1 (System + sorted skills catalog) -> Block 2 (sorted tools) -> Block 3 (Summary + History) -> Block 4 (Transient Live Context).
        /// </summary>
        internal Task<LlmRequest> BuildLlmRequestAsync(
            AgentSession session,
            LoadSkillTool? builtInLoadSkill,
            bool includeTools,
            CancellationToken cancellationToken)
        {
            return BuildLlmRequestInternalAsync(
                session,
                builtInLoadSkill,
                includeTools,
                hasPreloadedLiveContext: false,
                preloadedLiveContext: null,
                cancellationToken);
        }

        private async Task<LlmRequest> BuildLlmRequestInternalAsync(
            AgentSession session,
            LoadSkillTool? builtInLoadSkill,
            bool includeTools,
            bool hasPreloadedLiveContext,
            string? preloadedLiveContext,
            CancellationToken cancellationToken)
        {
            var messages = new List<ChatMessage>();

            // Block 1 (static): System prompt + alphabetically sorted skills catalog
            string systemContent = BuildStaticSystemPrompt();
            if (!string.IsNullOrWhiteSpace(systemContent))
            {
                messages.Add(ChatMessage.System(systemContent));
            }

            // Block 2 (static): Alphabetically sorted tool schemas
            List<LlmToolDefinition>? tools = includeTools ? BuildSortedToolDefinitions(builtInLoadSkill) : null;

            // Block 3 (append-only): Summary + session history
            if (!string.IsNullOrWhiteSpace(session.Summary))
            {
                messages.Add(new ChatMessage
                {
                    Role = _options.SummaryMessageRole,
                    Content = (_options.SummaryMessagePrefix ?? string.Empty) + session.Summary
                });
            }

            for (int i = 0; i < session.History.Count; i++)
            {
                messages.Add(session.History[i]);
            }

            // Block 4 (dynamic, transient): Live game state at the tail (never saved to session history)
            string? liveContext = hasPreloadedLiveContext
                ? preloadedLiveContext
                : await FetchLiveContextAsync(cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(liveContext))
            {
                messages.Add(new ChatMessage
                {
                    Role = _options.LiveContextMessageRole,
                    Content = (_options.LiveContextMessagePrefix ?? string.Empty) + liveContext
                });
            }

            return new LlmRequest
            {
                Messages = messages,
                Tools = tools != null && tools.Count > 0 ? tools : null,
                ToolChoice = tools != null && tools.Count > 0 ? _options.ToolChoice : null
            };
        }

        internal string BuildStaticSystemPrompt()
        {
            string basePrompt = _options.SystemPrompt?.Trim() ?? string.Empty;
            if (_skillProvider == null)
            {
                return basePrompt;
            }

            IReadOnlyList<SkillDefinition> skills = _skillProvider.GetSkills();
            if (skills == null || skills.Count == 0)
            {
                return basePrompt;
            }

            var sb = new StringBuilder();
            if (!string.IsNullOrEmpty(basePrompt))
            {
                sb.AppendLine(basePrompt);
                sb.AppendLine();
            }

            sb.AppendLine("Available skills (call `load_skill` with the skill name when you need detailed instructions):");
            foreach (SkillDefinition skill in skills.OrderBy(s => s.Name, StringComparer.Ordinal))
            {
                sb.Append("- ").Append(skill.Name);
                if (!string.IsNullOrWhiteSpace(skill.Description))
                {
                    sb.Append(": ").Append(skill.Description);
                }

                sb.AppendLine();
            }

            return sb.ToString().TrimEnd();
        }

        internal List<LlmToolDefinition> BuildSortedToolDefinitions(LoadSkillTool? builtInLoadSkill)
        {
            var allTools = new List<IAgentTool>(_toolRegistry.GetAllTools());

            if (builtInLoadSkill != null && !_toolRegistry.TryGetTool(LoadSkillTool.ToolName, out _))
            {
                allTools.Add(builtInLoadSkill);
            }

            return allTools
                .OrderBy(t => t.Name, StringComparer.Ordinal)
                .Select(t => new LlmToolDefinition
                {
                    Name = t.Name,
                    Description = t.Description,
                    ParametersSchema = t.ParametersSchema
                })
                .ToList();
        }

        private LoadSkillTool? CreateBuiltInLoadSkillTool(AgentSession session, object skillLock)
        {
            if (_skillProvider == null)
            {
                return null;
            }

            IReadOnlyList<SkillDefinition> skills = _skillProvider.GetSkills();
            if (skills == null || skills.Count == 0)
            {
                return null;
            }

            return new LoadSkillTool(_skillProvider, skillName =>
            {
                lock (skillLock)
                {
                    session.ActivatedSkills.Add(skillName);
                }
            });
        }

        private async Task<List<ToolInvocationRecord>> ExecuteToolCallsAsync(
            IReadOnlyList<ToolCall> toolCalls,
            LoadSkillTool? builtInLoadSkill,
            CancellationToken cancellationToken)
        {
            if (_options.ParallelToolCalls && toolCalls.Count > 1)
            {
                var tasks = new Task<ToolInvocationRecord>[toolCalls.Count];
                for (int i = 0; i < toolCalls.Count; i++)
                {
                    ToolCall tc = toolCalls[i];
                    tasks[i] = ExecuteSingleToolCallAsync(tc, builtInLoadSkill, cancellationToken);
                }

                ToolInvocationRecord[] results = await Task.WhenAll(tasks).ConfigureAwait(false);
                return results.ToList();
            }

            var records = new List<ToolInvocationRecord>(toolCalls.Count);
            foreach (ToolCall tc in toolCalls)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ToolInvocationRecord record = await ExecuteSingleToolCallAsync(tc, builtInLoadSkill, cancellationToken).ConfigureAwait(false);
                records.Add(record);
            }

            return records;
        }

        private async Task<ToolInvocationRecord> ExecuteSingleToolCallAsync(
            ToolCall toolCall,
            LoadSkillTool? builtInLoadSkill,
            CancellationToken cancellationToken)
        {
            string toolName = toolCall.Function?.Name ?? string.Empty;
            string argsJson = toolCall.Function?.Arguments ?? "{}";
            string callId = string.IsNullOrWhiteSpace(toolCall.Id) ? Guid.NewGuid().ToString("N") : toolCall.Id;

            NotifyToolExecuting(toolName, argsJson);

            var sw = Stopwatch.StartNew();
            string result;
            bool isError = false;

            try
            {
                IAgentTool? tool = null;
                if (!_toolRegistry.TryGetTool(toolName, out tool) &&
                    builtInLoadSkill != null &&
                    string.Equals(toolName, LoadSkillTool.ToolName, StringComparison.Ordinal))
                {
                    tool = builtInLoadSkill;
                }

                if (tool == null)
                {
                    isError = true;
                    result = $"Error: Tool '{toolName}' is not registered.";
                }
                else
                {
                    if (tool.RunOnMainThread && _mainThreadDispatcher != null)
                    {
                        Task<string> dispatchedTask = await _mainThreadDispatcher
                            .InvokeAsync(() => tool.ExecuteAsync(argsJson, cancellationToken), cancellationToken)
                            .ConfigureAwait(false);
                        result = await dispatchedTask.ConfigureAwait(false) ?? string.Empty;
                    }
                    else
                    {
                        result = await tool.ExecuteAsync(argsJson, cancellationToken).ConfigureAwait(false) ?? string.Empty;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                isError = true;
                result = $"Error: {ex.Message}";
                _logger.Log(AgentLogLevel.Warning, $"Tool '{toolName}' threw an exception: {ex.Message}", ex);
            }

            sw.Stop();
            result = ApplyToolResultGuard(result, _options.MaxToolResultChars, _options.ToolResultTruncator);

            NotifyToolExecuted(toolName, result, sw.ElapsedMilliseconds, isError);

            return new ToolInvocationRecord
            {
                ToolCallId = callId,
                ToolName = toolName,
                ArgumentsJson = argsJson,
                Result = result,
                IsError = isError,
                DurationMs = sw.ElapsedMilliseconds
            };
        }

        internal static string ApplyToolResultGuard(
            string result,
            int maxChars,
            Func<string, int, string>? customTruncator = null)
        {
            if (maxChars <= 0 || string.IsNullOrEmpty(result) || result.Length <= maxChars)
            {
                return result ?? string.Empty;
            }

            if (customTruncator != null)
            {
                return customTruncator(result, maxChars) ?? string.Empty;
            }

            int cutLength = maxChars;
            if (cutLength > 0 && cutLength < result.Length && char.IsHighSurrogate(result[cutLength - 1]))
            {
                cutLength--;
            }

            int omitted = result.Length - cutLength;
            return result.Substring(0, cutLength) + $"\n... [truncated: {omitted} chars omitted]";
        }

        internal static LlmRequestTelemetry ComputeRequestTelemetry(LlmRequest request)
        {
            int messageChars = 0;
            int messageCount = request.Messages?.Count ?? 0;

            if (request.Messages != null)
            {
                for (int i = 0; i < request.Messages.Count; i++)
                {
                    ChatMessage msg = request.Messages[i];
                    if (msg == null)
                    {
                        continue;
                    }

                    messageChars += msg.Content?.Length ?? 0;
                    messageChars += msg.Name?.Length ?? 0;

                    if (msg.ToolCalls != null)
                    {
                        for (int j = 0; j < msg.ToolCalls.Count; j++)
                        {
                            ToolCall tc = msg.ToolCalls[j];
                            messageChars += tc.Function?.Name?.Length ?? 0;
                            messageChars += tc.Function?.Arguments?.Length ?? 0;
                        }
                    }
                }
            }

            int toolsSchemaChars = 0;
            int toolCount = request.Tools?.Count ?? 0;
            if (request.Tools != null)
            {
                for (int i = 0; i < request.Tools.Count; i++)
                {
                    LlmToolDefinition tool = request.Tools[i];
                    if (tool == null)
                    {
                        continue;
                    }

                    toolsSchemaChars += tool.Name?.Length ?? 0;
                    toolsSchemaChars += tool.Description?.Length ?? 0;
                    if (tool.ParametersSchema != null)
                    {
                        toolsSchemaChars += tool.ParametersSchema.ToString(Newtonsoft.Json.Formatting.None).Length;
                    }
                }
            }

            return new LlmRequestTelemetry
            {
                MessageCount = messageCount,
                MessagesChars = messageChars,
                ToolCount = toolCount,
                ToolsSchemaChars = toolsSchemaChars
            };
        }

        private IAgentObserver[] SnapshotObservers()
        {
            lock (_observersLock)
            {
                return _observers.ToArray();
            }
        }

        private void NotifyRequestPrepared(LlmRequestTelemetry telemetry)
        {
            InvokeSafe(() => OnRequestPrepared?.Invoke(telemetry));
            foreach (IAgentObserver obs in SnapshotObservers())
            {
                InvokeSafe(() => obs.OnRequestPrepared(telemetry));
            }
        }

        private void NotifyRequestStarted()
        {
            InvokeSafe(() => OnRequestStarted?.Invoke());
            foreach (IAgentObserver obs in SnapshotObservers())
            {
                InvokeSafe(() => obs.OnRequestStarted());
            }
        }

        private void NotifyResponseFinishReason(string? finishReason)
        {
            InvokeSafe(() => OnResponseFinishReason?.Invoke(finishReason));
            foreach (IAgentObserver obs in SnapshotObservers())
            {
                InvokeSafe(() => obs.OnResponseFinishReason(finishReason));
            }
        }

        private void NotifyRequestCompleted()
        {
            InvokeSafe(() => OnRequestCompleted?.Invoke());
            foreach (IAgentObserver obs in SnapshotObservers())
            {
                InvokeSafe(() => obs.OnRequestCompleted());
            }
        }

        private void NotifyToolExecuting(string toolName, string argsJson)
        {
            InvokeSafe(() => OnToolExecuting?.Invoke(toolName, argsJson));
            foreach (IAgentObserver obs in SnapshotObservers())
            {
                InvokeSafe(() => obs.OnToolExecuting(toolName, argsJson));
            }
        }

        private void NotifyToolExecuted(string toolName, string result, long durationMs, bool isError)
        {
            InvokeSafe(() => OnToolExecuted?.Invoke(toolName, result, durationMs, isError));
            foreach (IAgentObserver obs in SnapshotObservers())
            {
                InvokeSafe(() => obs.OnToolExecuted(toolName, result, durationMs, isError));
            }
        }

        private void NotifyCompactionStarted()
        {
            InvokeSafe(() => OnCompactionStarted?.Invoke());
            foreach (IAgentObserver obs in SnapshotObservers())
            {
                InvokeSafe(() => obs.OnCompactionStarted());
            }
        }

        private void NotifyCompactionCompleted(int tokensBefore, int tokensAfter)
        {
            InvokeSafe(() => OnCompactionCompleted?.Invoke(tokensBefore, tokensAfter));
            foreach (IAgentObserver obs in SnapshotObservers())
            {
                InvokeSafe(() => obs.OnCompactionCompleted(tokensBefore, tokensAfter));
            }
        }

        private void NotifyUsageUpdated(int promptTokens, int completionTokens, int maxContextTokens)
        {
            InvokeSafe(() => OnUsageUpdated?.Invoke(promptTokens, completionTokens, maxContextTokens));
            foreach (IAgentObserver obs in SnapshotObservers())
            {
                InvokeSafe(() => obs.OnUsageUpdated(promptTokens, completionTokens, maxContextTokens));
            }
        }

        private void InvokeSafe(Action action)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                _logger.Log(AgentLogLevel.Warning, $"Observer/event callback threw an exception: {ex.Message}", ex);
            }
        }
    }
}
