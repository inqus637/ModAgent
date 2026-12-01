using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ModAgent.Abstractions;
using ModAgent.Providers;

namespace ModAgent.Tests
{
    internal sealed class MockHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> _handler;
        private int _callCount;

        public List<string> CapturedBodies { get; } = new List<string>();
        public List<HttpRequestMessage> CapturedRequests { get; } = new List<HttpRequestMessage>();
        public int CallCount => _callCount;

        public MockHttpMessageHandler(Func<HttpRequestMessage, int, CancellationToken, Task<HttpResponseMessage>> handler)
        {
            _handler = handler;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            int idx = Interlocked.Increment(ref _callCount);
            CapturedRequests.Add(request);
            if (request.Content != null)
            {
                string body = await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                CapturedBodies.Add(body);
            }

            return await _handler(request, idx, cancellationToken).ConfigureAwait(false);
        }

        public static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, string json)
        {
            return new HttpResponseMessage(statusCode)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }

    internal sealed class FakeLlmProvider : ILlmProvider
    {
        private readonly Queue<Func<LlmRequest, LlmResponse>> _responses = new Queue<Func<LlmRequest, LlmResponse>>();

        public List<LlmRequest> RecordedRequests { get; } = new List<LlmRequest>();

        public FakeLlmProvider Enqueue(LlmResponse response)
        {
            _responses.Enqueue(_ => response);
            return this;
        }

        public FakeLlmProvider Enqueue(Func<LlmRequest, LlmResponse> factory)
        {
            _responses.Enqueue(factory);
            return this;
        }

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RecordedRequests.Add(request);

            if (_responses.Count == 0)
            {
                throw new InvalidOperationException("FakeLlmProvider has no more queued responses.");
            }

            return Task.FromResult(_responses.Dequeue()(request));
        }
    }

    internal sealed class FakeMainThreadDispatcher : IMainThreadDispatcher
    {
        public int DispatchCount { get; private set; }
        public List<string> DispatchedThreadMarks { get; } = new List<string>();

        public Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DispatchCount++;
            DispatchedThreadMarks.Add("main");
            return Task.FromResult(action());
        }
    }

    internal sealed class RecordingObserver : AgentObserverBase
    {
        public List<string> Events { get; } = new List<string>();
        public List<LlmRequestTelemetry> PreparedTelemetries { get; } = new List<LlmRequestTelemetry>();

        public override void OnRequestPrepared(LlmRequestTelemetry telemetry)
        {
            PreparedTelemetries.Add(telemetry);
            Events.Add($"RequestPrepared:msgs={telemetry.MessageCount},chars={telemetry.TotalChars}");
        }

        public override void OnRequestStarted() => Events.Add("RequestStarted");
        public override void OnResponseFinishReason(string? finishReason) => Events.Add($"FinishReason:{finishReason}");
        public override void OnRequestCompleted() => Events.Add("RequestCompleted");
        public override void OnToolExecuting(string toolName, string argsJson) => Events.Add($"ToolExecuting:{toolName}");
        public override void OnToolExecuted(string toolName, string result, long durationMs, bool isError) => Events.Add($"ToolExecuted:{toolName}:err={isError}");
        public override void OnCompactionStarted() => Events.Add("CompactionStarted");
        public override void OnCompactionCompleted(int tokensBefore, int tokensAfter) => Events.Add($"CompactionCompleted:{tokensBefore}->{tokensAfter}");
        public override void OnUsageUpdated(int promptTokens, int completionTokens, int maxContextTokens) => Events.Add($"UsageUpdated:{promptTokens}/{completionTokens}/{maxContextTokens}");
    }
}
