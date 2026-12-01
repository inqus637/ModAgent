using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ModAgent.Abstractions;
using ModAgent.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ModAgent.Tokens
{
    /// <summary>
    /// Exact token counter using llama.cpp's <c>POST /tokenize</c> endpoint with automatic fallback to <see cref="HeuristicTokenCounter"/>.
    /// </summary>
    public sealed class LlamaCppTokenCounter : ITokenCounter, IDisposable
    {
        private readonly string _tokenizeUrl;
        private readonly string? _apiKey;
        private readonly TimeSpan _timeout;
        private readonly HttpClient _httpClient;
        private readonly bool _ownsHttpClient;
        private readonly ITokenCounter _fallback;
        private readonly IAgentLogger _logger;

        public LlamaCppTokenCounter(
            string baseUrl,
            string? apiKey = null,
            TimeSpan? timeout = null,
            HttpClient? httpClient = null,
            bool disposeHttpClient = false,
            ITokenCounter? fallback = null,
            IAgentLogger? logger = null)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                throw new ArgumentException("BaseUrl must not be empty.", nameof(baseUrl));
            }

            _tokenizeUrl = ResolveTokenizeEndpoint(baseUrl);
            _apiKey = apiKey;
            _timeout = timeout ?? TimeSpan.FromSeconds(5);

            if (httpClient == null)
            {
                _httpClient = new HttpClient
                {
                    Timeout = Timeout.InfiniteTimeSpan
                };
                _ownsHttpClient = true;
            }
            else
            {
                _httpClient = httpClient;
                _ownsHttpClient = disposeHttpClient;
            }

            _fallback = fallback ?? new HeuristicTokenCounter();
            _logger = logger ?? NullAgentLogger.Instance;
        }

        public static string ResolveTokenizeEndpoint(string baseUrl)
        {
            string trimmed = baseUrl.Trim().TrimEnd('/');
            if (trimmed.EndsWith("/tokenize", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }

            if (trimmed.EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed.Substring(0, trimmed.Length - "/v1/chat/completions".Length);
            }
            else if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed.Substring(0, trimmed.Length - "/v1".Length);
            }

            return trimmed.TrimEnd('/') + "/tokenize";
        }

        public async Task<int> CountTokensAsync(string text, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0;
            }

            try
            {
                var payload = new JObject
                {
                    ["content"] = text,
                    ["add_special"] = false
                };

                using var request = new HttpRequestMessage(HttpMethod.Post, _tokenizeUrl);
                request.Content = new StringContent(payload.ToString(Formatting.None), Encoding.UTF8, "application/json");

                if (!string.IsNullOrWhiteSpace(_apiKey))
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
                }

                using var timeoutCts = new CancellationTokenSource(_timeout);
                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

                using HttpResponseMessage response = await _httpClient.SendAsync(request, linkedCts.Token).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.Log(AgentLogLevel.Warning, $"llama.cpp /tokenize returned HTTP {(int)response.StatusCode}; falling back to heuristic token counter.");
                    return await _fallback.CountTokensAsync(text, cancellationToken).ConfigureAwait(false);
                }

                string body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                JObject json = JObject.Parse(body);
                if (json["tokens"] is JArray tokens)
                {
                    return tokens.Count;
                }

                _logger.Log(AgentLogLevel.Warning, "llama.cpp /tokenize response did not contain a 'tokens' array; falling back to heuristic token counter.");
                return await _fallback.CountTokensAsync(text, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Log(AgentLogLevel.Warning, $"llama.cpp /tokenize failed ({ex.Message}); falling back to heuristic token counter.", ex);
                return await _fallback.CountTokensAsync(text, cancellationToken).ConfigureAwait(false);
            }
        }

        public async Task<int> CountTokensAsync(IEnumerable<ChatMessage> messages, CancellationToken cancellationToken = default)
        {
            if (messages == null)
            {
                return 0;
            }

            var sb = new StringBuilder();
            int framingOverhead = 0;

            foreach (ChatMessage msg in messages)
            {
                if (msg == null)
                {
                    continue;
                }

                framingOverhead += 4;
                if (!string.IsNullOrEmpty(msg.Content))
                {
                    sb.Append(msg.Content).Append('\n');
                }

                if (!string.IsNullOrEmpty(msg.Name))
                {
                    sb.Append(msg.Name).Append('\n');
                }

                if (msg.ToolCalls != null)
                {
                    foreach (ToolCall tc in msg.ToolCalls)
                    {
                        framingOverhead += 4;
                        if (!string.IsNullOrEmpty(tc.Function?.Name))
                        {
                            sb.Append(tc.Function!.Name).Append('\n');
                        }

                        if (!string.IsNullOrEmpty(tc.Function?.Arguments))
                        {
                            sb.Append(tc.Function!.Arguments).Append('\n');
                        }
                    }
                }
            }

            if (sb.Length == 0)
            {
                return framingOverhead;
            }

            int contentTokens = await CountTokensAsync(sb.ToString(), cancellationToken).ConfigureAwait(false);
            return contentTokens + framingOverhead;
        }

        public void Dispose()
        {
            if (_ownsHttpClient)
            {
                _httpClient.Dispose();
            }
        }
    }
}
