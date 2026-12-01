using System;
using System.Collections.Generic;
using System.Runtime.Serialization;
using System.Threading;
using System.Threading.Tasks;
using ModAgent.Models;
using Newtonsoft.Json;

namespace ModAgent
{
    /// <summary>
    /// Thrown when a turn is started on an <see cref="AgentSession"/> that is already executing another request
    /// while <see cref="AgentClientOptions.ThrowIfSessionBusy"/> is enabled.
    /// </summary>
    public sealed class AgentSessionBusyException : InvalidOperationException
    {
        public string SessionId { get; }

        public AgentSessionBusyException(string sessionId)
            : base($"AgentSession '{sessionId}' is already busy with an active request.")
        {
            SessionId = sessionId;
        }
    }

    /// <summary>
    /// Persistent, thread-safe conversation state (history, summary, activated skills, token usage) with JSON Save/Load.
    /// </summary>
    public sealed class AgentSession : IDisposable
    {
        [JsonIgnore]
        private readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

        [JsonProperty("session_id")]
        public string SessionId { get; set; } = Guid.NewGuid().ToString("N");

        [JsonProperty("history")]
        public List<ChatMessage> History { get; set; } = new List<ChatMessage>();

        [JsonProperty("summary")]
        public string? Summary { get; set; }

        [JsonProperty("activated_skills")]
        public HashSet<string> ActivatedSkills { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        [JsonProperty("last_prompt_tokens")]
        public int LastPromptTokens { get; set; }

        [JsonProperty("last_completion_tokens")]
        public int LastCompletionTokens { get; set; }

        [JsonProperty("total_prompt_tokens")]
        public long TotalPromptTokens { get; set; }

        [JsonProperty("total_completion_tokens")]
        public long TotalCompletionTokens { get; set; }

        [JsonProperty("has_actual_usage")]
        public bool HasActualUsage { get; set; }

        [JsonProperty("estimated_context_tokens")]
        public int EstimatedContextTokens { get; set; }

        [JsonProperty("history_count_at_last_usage")]
        public int HistoryCountAtLastUsage { get; set; }

        [JsonProperty("metadata")]
        public Dictionary<string, string> Metadata { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);

        [JsonIgnore]
        public bool IsBusy => _lock.CurrentCount == 0;

        public bool TryAcquireLock(out IDisposable? lockHandle)
        {
            if (!_lock.Wait(0))
            {
                lockHandle = null;
                return false;
            }

            lockHandle = new LockReleaser(_lock);
            return true;
        }

        public async Task<IDisposable> AcquireLockAsync(CancellationToken cancellationToken = default)
        {
            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new LockReleaser(_lock);
        }

        public void RecordUsage(TokenUsage usage, int currentHistoryCount)
        {
            if (usage == null)
            {
                return;
            }

            if (usage.PromptTokens > 0 || usage.CompletionTokens > 0)
            {
                LastPromptTokens = usage.PromptTokens;
                LastCompletionTokens = usage.CompletionTokens;
                TotalPromptTokens += usage.PromptTokens;
                TotalCompletionTokens += usage.CompletionTokens;
                HasActualUsage = true;
                EstimatedContextTokens = usage.PromptTokens + usage.CompletionTokens;
                HistoryCountAtLastUsage = currentHistoryCount;
            }
        }

        public string Serialize(bool indented = false)
        {
            _lock.Wait();
            try
            {
                return JsonConvert.SerializeObject(this, indented ? Formatting.Indented : Formatting.None);
            }
            finally
            {
                _lock.Release();
            }
        }

        public static AgentSession Deserialize(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                throw new ArgumentException("Session JSON must not be empty.", nameof(json));
            }

            AgentSession? session = JsonConvert.DeserializeObject<AgentSession>(json);
            if (session == null)
            {
                throw new JsonSerializationException("Failed to deserialize AgentSession from JSON.");
            }

            return session;
        }

        [OnDeserialized]
        private void OnDeserializedMethod(StreamingContext context)
        {
            History ??= new List<ChatMessage>();
            Metadata ??= new Dictionary<string, string>(StringComparer.Ordinal);
            ActivatedSkills = ActivatedSkills == null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(ActivatedSkills, StringComparer.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(SessionId))
            {
                SessionId = Guid.NewGuid().ToString("N");
            }
        }

        public void Dispose()
        {
            _lock.Dispose();
        }

        private sealed class LockReleaser : IDisposable
        {
            private SemaphoreSlim? _semaphore;

            public LockReleaser(SemaphoreSlim semaphore)
            {
                _semaphore = semaphore;
            }

            public void Dispose()
            {
                SemaphoreSlim? sem = Interlocked.Exchange(ref _semaphore, null);
                sem?.Release();
            }
        }
    }
}
