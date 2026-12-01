using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ModAgent.Abstractions;
using ModAgent.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ModAgent.Providers
{
    /// <summary>
    /// OpenAI-compatible <c>/v1/chat/completions</c> client supporting llama.cpp, Ollama, LM Studio, OpenAI, etc.
    /// </summary>
    public sealed class OpenAiCompatibleProvider : ILlmProvider, IDisposable
    {
        private static readonly JsonSerializer BodySerializer = JsonSerializer.Create(new JsonSerializerSettings
        {
            NullValueHandling = NullValueHandling.Ignore
        });

        private readonly OpenAiProviderOptions _options;
        private readonly HttpClient _httpClient;
        private readonly bool _ownsHttpClient;
        private readonly IAgentLogger _logger;
        private readonly string _endpointUrl;

        public OpenAiCompatibleProvider(
            OpenAiProviderOptions options,
            HttpClient? httpClient = null,
            bool disposeHttpClient = false,
            IAgentLogger? logger = null)
        {
            _options = options ?? throw new ArgumentNullException(nameof(options));
            if (string.IsNullOrWhiteSpace(options.BaseUrl))
            {
                throw new ArgumentException("BaseUrl must not be empty.", nameof(options));
            }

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

            _logger = logger ?? NullAgentLogger.Instance;
            _endpointUrl = ResolveCompletionsEndpoint(options.BaseUrl);
        }

        public static string ResolveCompletionsEndpoint(string baseUrl)
        {
            var trimmed = baseUrl.Trim().TrimEnd('/');
            if (trimmed.EndsWith("/v1/chat/completions", StringComparison.OrdinalIgnoreCase) ||
                trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed;
            }

            if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed + "/chat/completions";
            }

            return trimmed + "/v1/chat/completions";
        }

        public async Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            string payloadJson = BuildRequestJson(request);
            RetryPolicy retryPolicy = _options.RetryPolicy ?? RetryPolicy.None;
            int maxAttempts = Math.Max(1, retryPolicy.MaxRetries + 1);

            Exception? lastException = null;

            for (int attempt = 0; attempt < maxAttempts; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                TimeSpan? retryAfter = null;
                bool shouldRetry = false;

                try
                {
                    using var httpRequest = new HttpRequestMessage(HttpMethod.Post, _endpointUrl);
                    httpRequest.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");

                    if (!string.IsNullOrWhiteSpace(_options.ApiKey))
                    {
                        httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.ApiKey);
                    }

                    foreach (var header in _options.CustomHeaders)
                    {
                        httpRequest.Headers.TryAddWithoutValidation(header.Key, header.Value);
                    }

                    using var timeoutCts = _options.Timeout > TimeSpan.Zero && _options.Timeout != Timeout.InfiniteTimeSpan
                        ? new CancellationTokenSource(_options.Timeout)
                        : new CancellationTokenSource();
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

                    HttpResponseMessage httpResponse;
                    try
                    {
                        httpResponse = await _httpClient.SendAsync(httpRequest, linkedCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested && timeoutCts.IsCancellationRequested)
                    {
                        lastException = new LlmException(
                            $"LLM request timed out after {_options.Timeout.TotalSeconds:F1}s.",
                            statusCode: HttpStatusCode.RequestTimeout,
                            isTransient: true,
                            innerException: ex);
                        shouldRetry = attempt + 1 < maxAttempts;
                        if (!shouldRetry)
                        {
                            throw lastException;
                        }

                        goto DelayAndRetry;
                    }

                    using (httpResponse)
                    {
                        string responseBody = await httpResponse.Content.ReadAsStringAsync().ConfigureAwait(false);

                        if (!httpResponse.IsSuccessStatusCode)
                        {
                            bool isTransient = retryPolicy.IsRetryableStatus(httpResponse.StatusCode);
                            lastException = new LlmException(
                                $"LLM request failed with HTTP {(int)httpResponse.StatusCode} ({httpResponse.ReasonPhrase}): {TruncateForError(responseBody)}",
                                statusCode: httpResponse.StatusCode,
                                responseBody: responseBody,
                                isTransient: isTransient);

                            if (isTransient && attempt + 1 < maxAttempts)
                            {
                                retryAfter = ExtractRetryAfter(httpResponse);
                                shouldRetry = true;
                                goto DelayAndRetry;
                            }

                            throw lastException;
                        }

                        return ParseResponse(responseBody);
                    }
                }
                catch (HttpRequestException ex)
                {
                    lastException = new LlmException(
                        $"Network error calling LLM endpoint '{_endpointUrl}': {ex.Message}",
                        isTransient: true,
                        innerException: ex);

                    shouldRetry = attempt + 1 < maxAttempts;
                    if (!shouldRetry)
                    {
                        throw lastException;
                    }
                }
                catch (LlmException)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }

            DelayAndRetry:
                if (shouldRetry)
                {
                    TimeSpan delay = retryPolicy.ComputeDelay(attempt, retryAfter);
                    _logger.Log(
                        AgentLogLevel.Warning,
                        $"LLM request attempt {attempt + 1}/{maxAttempts} failed ({lastException?.Message}). Retrying in {delay.TotalMilliseconds:F0}ms...");
                    await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
                }
            }

            throw lastException ?? new LlmException("LLM request failed after all retry attempts.");
        }

        internal string BuildRequestJson(LlmRequest request)
        {
            var root = new JObject
            {
                ["model"] = !string.IsNullOrWhiteSpace(request.Model) ? request.Model : _options.Model,
                ["messages"] = JArray.FromObject(request.Messages, BodySerializer)
            };

            double? temperature = request.Temperature ?? _options.Temperature;
            if (temperature.HasValue)
            {
                root["temperature"] = temperature.Value;
            }

            int? maxTokens = request.MaxTokens ?? _options.MaxTokens;
            if (maxTokens.HasValue)
            {
                root["max_tokens"] = maxTokens.Value;
            }

            if (request.Tools != null && request.Tools.Count > 0)
            {
                var toolsArray = new JArray();
                foreach (var tool in request.Tools)
                {
                    toolsArray.Add(new JObject
                    {
                        ["type"] = "function",
                        ["function"] = new JObject
                        {
                            ["name"] = tool.Name,
                            ["description"] = tool.Description,
                            ["parameters"] = tool.ParametersSchema ?? new JObject
                            {
                                ["type"] = "object",
                                ["properties"] = new JObject()
                            }
                        }
                    });
                }

                root["tools"] = toolsArray;
            }

            MergeExtraParameters(root, _options.ExtraBodyParameters);
            MergeExtraParameters(root, request.ExtraBodyParameters);

            return root.ToString(Formatting.None);
        }

        private static void MergeExtraParameters(JObject root, IDictionary<string, object>? extraParams)
        {
            if (extraParams == null || extraParams.Count == 0)
            {
                return;
            }

            foreach (var kvp in extraParams)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key))
                {
                    continue;
                }

                root[kvp.Key] = kvp.Value == null
                    ? JValue.CreateNull()
                    : JToken.FromObject(kvp.Value, BodySerializer);
            }
        }

        internal static LlmResponse ParseResponse(string responseBody)
        {
            if (string.IsNullOrWhiteSpace(responseBody))
            {
                throw new LlmException("LLM returned an empty response body.");
            }

            JObject root;
            try
            {
                root = JObject.Parse(responseBody);
            }
            catch (JsonException ex)
            {
                throw new LlmException($"Failed to parse LLM JSON response: {ex.Message}", responseBody: responseBody, innerException: ex);
            }

            if (root["error"] is JObject errorObj)
            {
                string errorMsg = errorObj["message"]?.ToString() ?? errorObj.ToString(Formatting.None);
                throw new LlmException($"LLM returned error payload: {errorMsg}", responseBody: responseBody);
            }

            var choices = root["choices"] as JArray;
            if (choices == null || choices.Count == 0)
            {
                throw new LlmException("LLM response does not contain any choices.", responseBody: responseBody);
            }

            var firstChoice = choices[0] as JObject;
            var message = firstChoice?["message"] as JObject;
            if (message == null)
            {
                throw new LlmException("LLM response choice does not contain a message object.", responseBody: responseBody);
            }

            var result = new LlmResponse
            {
                Content = message["content"]?.Type == JTokenType.Null ? null : message["content"]?.ToString(),
                FinishReason = firstChoice?["finish_reason"]?.Type == JTokenType.Null ? null : firstChoice?["finish_reason"]?.ToString(),
                Model = root["model"]?.Type == JTokenType.Null ? null : root["model"]?.ToString()
            };

            if (message["tool_calls"] is JArray toolCallsArray)
            {
                for (int i = 0; i < toolCallsArray.Count; i++)
                {
                    if (!(toolCallsArray[i] is JObject tcObj))
                    {
                        continue;
                    }

                    var fnObj = tcObj["function"] as JObject;
                    string fnName = fnObj?["name"]?.ToString() ?? string.Empty;

                    string argsStr = "{}";
                    var argsToken = fnObj?["arguments"];
                    if (argsToken != null && argsToken.Type != JTokenType.Null)
                    {
                        argsStr = argsToken.Type == JTokenType.String
                            ? argsToken.ToString()
                            : argsToken.ToString(Formatting.None);
                    }

                    string callId = tcObj["id"]?.ToString() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(callId))
                    {
                        callId = $"call_{i}";
                    }

                    result.ToolCalls.Add(new ToolCall
                    {
                        Id = callId,
                        Type = tcObj["type"]?.ToString() ?? "function",
                        Function = new ToolCallFunction
                        {
                            Name = fnName,
                            Arguments = string.IsNullOrWhiteSpace(argsStr) ? "{}" : argsStr
                        }
                    });
                }
            }

            if (root["usage"] is JObject usageObj)
            {
                result.Usage = new TokenUsage
                {
                    PromptTokens = usageObj["prompt_tokens"]?.Value<int?>() ?? 0,
                    CompletionTokens = usageObj["completion_tokens"]?.Value<int?>() ?? 0,
                    TotalTokens = usageObj["total_tokens"]?.Value<int?>() ?? 0
                };
            }

            return result;
        }

        private static TimeSpan? ExtractRetryAfter(HttpResponseMessage response)
        {
            if (response.Headers.RetryAfter == null)
            {
                return null;
            }

            if (response.Headers.RetryAfter.Delta.HasValue)
            {
                var delta = response.Headers.RetryAfter.Delta.Value;
                return delta > TimeSpan.Zero ? delta : TimeSpan.Zero;
            }

            if (response.Headers.RetryAfter.Date.HasValue)
            {
                var diff = response.Headers.RetryAfter.Date.Value - DateTimeOffset.UtcNow;
                return diff > TimeSpan.Zero ? diff : TimeSpan.Zero;
            }

            return null;
        }

        private static string TruncateForError(string? body)
        {
            if (string.IsNullOrEmpty(body))
            {
                return "<empty>";
            }

            return body!.Length <= 512 ? body : body.Substring(0, 512) + "...";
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
