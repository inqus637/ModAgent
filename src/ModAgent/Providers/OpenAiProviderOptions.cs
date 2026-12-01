using System;
using System.Collections.Generic;

namespace ModAgent.Providers
{
    public sealed class OpenAiProviderOptions
    {
        public string BaseUrl { get; set; } = "http://localhost:8080";
        public string? ApiKey { get; set; }
        public string Model { get; set; } = "default";
        public double? Temperature { get; set; } = 0.7;
        public int? MaxTokens { get; set; }
        public TimeSpan Timeout { get; set; } = TimeSpan.FromSeconds(120);
        public LlmToolChoice? DefaultToolChoice { get; set; } = LlmToolChoice.Auto;
        public Dictionary<string, object> ExtraBodyParameters { get; } = new Dictionary<string, object>();
        public Dictionary<string, string> CustomHeaders { get; } = new Dictionary<string, string>();
        public RetryPolicy RetryPolicy { get; set; } = new RetryPolicy();
    }
}
