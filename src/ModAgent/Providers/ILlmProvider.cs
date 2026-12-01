using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using ModAgent.Models;
using Newtonsoft.Json.Linq;

namespace ModAgent.Providers
{
    public sealed class LlmToolDefinition
    {
        public string Name { get; set; } = string.Empty;
        public string Description { get; set; } = string.Empty;
        public JObject ParametersSchema { get; set; } = new JObject();
    }

    public sealed class LlmRequest
    {
        public IReadOnlyList<ChatMessage> Messages { get; set; } = Array.Empty<ChatMessage>();
        public IReadOnlyList<LlmToolDefinition>? Tools { get; set; }
        public string? Model { get; set; }
        public double? Temperature { get; set; }
        public int? MaxTokens { get; set; }
        public IDictionary<string, object>? ExtraBodyParameters { get; set; }
    }

    public sealed class LlmResponse
    {
        public string? Content { get; set; }
        public List<ToolCall> ToolCalls { get; set; } = new List<ToolCall>();
        public string? FinishReason { get; set; }
        public TokenUsage? Usage { get; set; }
        public string? Model { get; set; }
    }

    public sealed class LlmException : Exception
    {
        public HttpStatusCode? StatusCode { get; }
        public string? ResponseBody { get; }
        public bool IsTransient { get; }

        public LlmException(
            string message,
            HttpStatusCode? statusCode = null,
            string? responseBody = null,
            bool isTransient = false,
            Exception? innerException = null)
            : base(message, innerException)
        {
            StatusCode = statusCode;
            ResponseBody = responseBody;
            IsTransient = isTransient;
        }
    }

    /// <summary>
    /// Abstraction over an LLM chat completion backend.
    /// </summary>
    public interface ILlmProvider
    {
        Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken cancellationToken = default);
    }
}
