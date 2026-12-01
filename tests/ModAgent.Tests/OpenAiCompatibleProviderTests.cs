using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ModAgent.Models;
using ModAgent.Providers;
using Newtonsoft.Json.Linq;
using Xunit;

namespace ModAgent.Tests
{
    public sealed class OpenAiCompatibleProviderTests
    {
        [Theory]
        [InlineData("http://localhost:8080", "http://localhost:8080/v1/chat/completions")]
        [InlineData("http://localhost:8080/", "http://localhost:8080/v1/chat/completions")]
        [InlineData("http://localhost:8080/v1", "http://localhost:8080/v1/chat/completions")]
        [InlineData("http://localhost:8080/v1/", "http://localhost:8080/v1/chat/completions")]
        [InlineData("https://api.openai.com/v1/chat/completions", "https://api.openai.com/v1/chat/completions")]
        public void ResolveCompletionsEndpoint_NormalizesUrlVariants(string input, string expected)
        {
            Assert.Equal(expected, OpenAiCompatibleProvider.ResolveCompletionsEndpoint(input));
        }

        [Fact]
        public async Task CompleteAsync_SerializesExtraBodyParametersAndHeaders_AndParsesToolCalls()
        {
            var handler = new MockHttpMessageHandler((_, _, _) =>
            {
                const string responseJson = @"{
                  ""id"": ""chatcmpl-1"",
                  ""model"": ""qwen2.5-7b"",
                  ""choices"": [{
                    ""index"": 0,
                    ""message"": {
                      ""role"": ""assistant"",
                      ""content"": null,
                      ""tool_calls"": [{
                        ""id"": ""call_abc"",
                        ""type"": ""function"",
                        ""function"": {
                          ""name"": ""get_colonists"",
                          ""arguments"": ""{\""status\"":\""Idle\""}""
                        }
                      }]
                    },
                    ""finish_reason"": ""tool_calls""
                  }],
                  ""usage"": {
                    ""prompt_tokens"": 120,
                    ""completion_tokens"": 24,
                    ""total_tokens"": 144
                  }
                }";
                return Task.FromResult(MockHttpMessageHandler.JsonResponse(HttpStatusCode.OK, responseJson));
            });

            using var http = new HttpClient(handler);
            var options = new OpenAiProviderOptions
            {
                BaseUrl = "http://localhost:8080",
                ApiKey = "secret-key",
                Model = "qwen2.5-7b",
                Temperature = 0.3,
                MaxTokens = 512,
                RetryPolicy = RetryPolicy.None
            };
            options.ExtraBodyParameters["cache_prompt"] = true;
            options.ExtraBodyParameters["prompt_cache_key"] = "rimworld-save-1";

            using var provider = new OpenAiCompatibleProvider(options, http);
            var request = new LlmRequest
            {
                Messages = new[] { ChatMessage.System("Sys"), ChatMessage.User("Status?") },
                Tools = new[]
                {
                    new LlmToolDefinition
                    {
                        Name = "get_colonists",
                        Description = "Lists colonists",
                        ParametersSchema = new JObject { ["type"] = "object", ["properties"] = new JObject() }
                    }
                }
            };

            LlmResponse response = await provider.CompleteAsync(request);

            Assert.Single(handler.CapturedBodies);
            JObject sentBody = JObject.Parse(handler.CapturedBodies[0]);
            Assert.Equal("qwen2.5-7b", sentBody["model"]?.ToString());
            Assert.Equal(true, sentBody["cache_prompt"]?.Value<bool>());
            Assert.Equal("rimworld-save-1", sentBody["prompt_cache_key"]?.ToString());
            Assert.Equal(0.3, sentBody["temperature"]?.Value<double>());
            Assert.Equal(512, sentBody["max_tokens"]?.Value<int>());
            Assert.Equal("Bearer", handler.CapturedRequests[0].Headers.Authorization?.Scheme);
            Assert.Equal("secret-key", handler.CapturedRequests[0].Headers.Authorization?.Parameter);

            Assert.Null(response.Content);
            Assert.Equal("tool_calls", response.FinishReason);
            Assert.Single(response.ToolCalls);
            Assert.Equal("call_abc", response.ToolCalls[0].Id);
            Assert.Equal("get_colonists", response.ToolCalls[0].Function.Name);
            Assert.Equal("{\"status\":\"Idle\"}", response.ToolCalls[0].Function.Arguments);
            Assert.NotNull(response.Usage);
            Assert.Equal(120, response.Usage!.PromptTokens);
            Assert.Equal(24, response.Usage.CompletionTokens);
        }

        [Fact]
        public async Task CompleteAsync_RetriesOn429And503_ThenSucceeds()
        {
            var handler = new MockHttpMessageHandler((_, attempt, _) =>
            {
                if (attempt == 1)
                {
                    var resp = MockHttpMessageHandler.JsonResponse((HttpStatusCode)429, "{\"error\":{\"message\":\"rate limit\"}}");
                    resp.Headers.TryAddWithoutValidation("Retry-After", "0");
                    return Task.FromResult(resp);
                }

                if (attempt == 2)
                {
                    return Task.FromResult(MockHttpMessageHandler.JsonResponse(HttpStatusCode.ServiceUnavailable, "overloaded"));
                }

                const string ok = @"{""choices"":[{""message"":{""role"":""assistant"",""content"":""Recovered""},""finish_reason"":""stop""}]}";
                return Task.FromResult(MockHttpMessageHandler.JsonResponse(HttpStatusCode.OK, ok));
            });

            using var http = new HttpClient(handler);
            var options = new OpenAiProviderOptions
            {
                BaseUrl = "http://localhost:8080",
                RetryPolicy = new RetryPolicy
                {
                    MaxRetries = 3,
                    InitialDelay = TimeSpan.FromMilliseconds(5),
                    MaxDelay = TimeSpan.FromMilliseconds(20),
                    UseJitter = false
                }
            };

            using var provider = new OpenAiCompatibleProvider(options, http);
            LlmResponse response = await provider.CompleteAsync(new LlmRequest
            {
                Messages = new[] { ChatMessage.User("Hi") }
            });

            Assert.Equal(3, handler.CallCount);
            Assert.Equal("Recovered", response.Content);
        }

        [Fact]
        public async Task CompleteAsync_DoesNotRetryOn400BadRequest()
        {
            var handler = new MockHttpMessageHandler((_, _, _) =>
                Task.FromResult(MockHttpMessageHandler.JsonResponse(HttpStatusCode.BadRequest, "{\"error\":{\"message\":\"bad request\"}}")));

            using var http = new HttpClient(handler);
            var options = new OpenAiProviderOptions
            {
                BaseUrl = "http://localhost:8080",
                RetryPolicy = new RetryPolicy
                {
                    MaxRetries = 3,
                    InitialDelay = TimeSpan.FromMilliseconds(5)
                }
            };

            using var provider = new OpenAiCompatibleProvider(options, http);
            LlmException ex = await Assert.ThrowsAsync<LlmException>(() =>
                provider.CompleteAsync(new LlmRequest { Messages = new[] { ChatMessage.User("Hi") } }));

            Assert.Equal(1, handler.CallCount);
            Assert.Equal(HttpStatusCode.BadRequest, ex.StatusCode);
            Assert.False(ex.IsTransient);
        }

        [Fact]
        public async Task CompleteAsync_RespectsCallerCancellationImmediately()
        {
            using var cts = new CancellationTokenSource();
            var handler = new MockHttpMessageHandler(async (_, _, ct) =>
            {
                cts.Cancel();
                await Task.Delay(5000, ct).ConfigureAwait(false);
                return MockHttpMessageHandler.JsonResponse(HttpStatusCode.OK, "{}");
            });

            using var http = new HttpClient(handler);
            var options = new OpenAiProviderOptions
            {
                BaseUrl = "http://localhost:8080",
                Timeout = TimeSpan.FromSeconds(30),
                RetryPolicy = new RetryPolicy { MaxRetries = 3, InitialDelay = TimeSpan.FromMilliseconds(10) }
            };

            using var provider = new OpenAiCompatibleProvider(options, http);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                provider.CompleteAsync(new LlmRequest { Messages = new[] { ChatMessage.User("Hi") } }, cts.Token));

            Assert.Equal(1, handler.CallCount);
        }

        [Fact]
        public void BuildRequestJson_EmitsToolChoiceVariants_AndOmitsWhenNoTools()
        {
            var options = new OpenAiProviderOptions { BaseUrl = "http://localhost:8080" };
            using var provider = new OpenAiCompatibleProvider(options);

            var tools = new[]
            {
                new LlmToolDefinition
                {
                    Name = "ping",
                    Description = "Ping",
                    ParametersSchema = new JObject { ["type"] = "object", ["properties"] = new JObject() }
                }
            };

            // Default tool_choice is "auto" when tools are provided
            JObject defaultBody = JObject.Parse(provider.BuildRequestJson(new LlmRequest
            {
                Messages = new[] { ChatMessage.User("Hi") },
                Tools = tools
            }));
            Assert.Equal("auto", defaultBody["tool_choice"]?.ToString());

            // Explicit function tool_choice
            JObject fnBody = JObject.Parse(provider.BuildRequestJson(new LlmRequest
            {
                Messages = new[] { ChatMessage.User("Hi") },
                Tools = tools,
                ToolChoice = LlmToolChoice.Function("ping")
            }));
            Assert.Equal("function", fnBody["tool_choice"]?["type"]?.ToString());
            Assert.Equal("ping", fnBody["tool_choice"]?["function"]?["name"]?.ToString());

            // No tools -> tool_choice omitted
            JObject noToolsBody = JObject.Parse(provider.BuildRequestJson(new LlmRequest
            {
                Messages = new[] { ChatMessage.User("Hi") },
                ToolChoice = LlmToolChoice.Required
            }));
            Assert.Null(noToolsBody["tool_choice"]);
        }

        [Fact]
        public async Task CompleteAsync_TimeoutDuringStreamBodyRead_DoesNotRetryByDefault_AndRetriesWhenEnabled()
        {
            var hangingContent = new HangingStreamHttpContent();
            var handler = new MockHttpMessageHandler((_, _, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new HangingStreamHttpContent() }));

            using var http = new HttpClient(handler);

            // Default RetryOnTimeout = false -> only 1 attempt on timeout
            using var noRetryProvider = new OpenAiCompatibleProvider(new OpenAiProviderOptions
            {
                BaseUrl = "http://localhost:8080",
                Timeout = TimeSpan.FromMilliseconds(40),
                RetryPolicy = new RetryPolicy { MaxRetries = 3, InitialDelay = TimeSpan.FromMilliseconds(5), RetryOnTimeout = false }
            }, http);

            LlmException ex = await Assert.ThrowsAsync<LlmException>(() =>
                noRetryProvider.CompleteAsync(new LlmRequest { Messages = new[] { ChatMessage.User("Hi") } }));

            Assert.Equal(HttpStatusCode.RequestTimeout, ex.StatusCode);
            Assert.Equal(1, handler.CallCount);

            // RetryOnTimeout = true -> retries MaxRetries + 1 times
            var handler2 = new MockHttpMessageHandler((_, _, _) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new HangingStreamHttpContent() }));
            using var http2 = new HttpClient(handler2);
            using var retryProvider = new OpenAiCompatibleProvider(new OpenAiProviderOptions
            {
                BaseUrl = "http://localhost:8080",
                Timeout = TimeSpan.FromMilliseconds(35),
                RetryPolicy = new RetryPolicy { MaxRetries = 2, InitialDelay = TimeSpan.FromMilliseconds(5), UseJitter = false, RetryOnTimeout = true }
            }, http2);

            await Assert.ThrowsAsync<LlmException>(() =>
                retryProvider.CompleteAsync(new LlmRequest { Messages = new[] { ChatMessage.User("Hi") } }));

            Assert.Equal(3, handler2.CallCount);
        }

        [Fact]
        public async Task CompleteAsync_Http408_DoesNotRetryByDefault()
        {
            var handler = new MockHttpMessageHandler((_, _, _) =>
                Task.FromResult(MockHttpMessageHandler.JsonResponse(HttpStatusCode.RequestTimeout, "timeout")));

            using var http = new HttpClient(handler);
            using var provider = new OpenAiCompatibleProvider(new OpenAiProviderOptions
            {
                BaseUrl = "http://localhost:8080",
                RetryPolicy = new RetryPolicy { MaxRetries = 3, InitialDelay = TimeSpan.FromMilliseconds(5) }
            }, http);

            LlmException ex = await Assert.ThrowsAsync<LlmException>(() =>
                provider.CompleteAsync(new LlmRequest { Messages = new[] { ChatMessage.User("Hi") } }));

            Assert.Equal(HttpStatusCode.RequestTimeout, ex.StatusCode);
            Assert.Equal(1, handler.CallCount);
        }

        private sealed class HangingStreamHttpContent : HttpContent
        {
            protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => Task.CompletedTask;
            protected override bool TryComputeLength(out long length) { length = 0; return false; }
            protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new HangingStream());
        }

        private sealed class HangingStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => 0; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            {
                await Task.Delay(5000, cancellationToken).ConfigureAwait(false);
                return 0;
            }
        }
    }
}
