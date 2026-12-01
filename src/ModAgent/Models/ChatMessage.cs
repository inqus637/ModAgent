using System.Collections.Generic;
using System.Runtime.Serialization;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;

namespace ModAgent.Models
{
    [JsonConverter(typeof(StringEnumConverter))]
    public enum ChatRole
    {
        [EnumMember(Value = "system")]
        System,

        [EnumMember(Value = "user")]
        User,

        [EnumMember(Value = "assistant")]
        Assistant,

        [EnumMember(Value = "tool")]
        Tool
    }

    public sealed class ToolCallFunction
    {
        [JsonProperty("name")]
        public string Name { get; set; } = string.Empty;

        [JsonProperty("arguments")]
        public string Arguments { get; set; } = "{}";
    }

    public sealed class ToolCall
    {
        [JsonProperty("id")]
        public string Id { get; set; } = string.Empty;

        [JsonProperty("type")]
        public string Type { get; set; } = "function";

        [JsonProperty("function")]
        public ToolCallFunction Function { get; set; } = new ToolCallFunction();
    }

    public sealed class TokenUsage
    {
        [JsonProperty("prompt_tokens")]
        public int PromptTokens { get; set; }

        [JsonProperty("completion_tokens")]
        public int CompletionTokens { get; set; }

        [JsonProperty("total_tokens")]
        public int TotalTokens { get; set; }
    }

    public sealed class ChatMessage
    {
        [JsonProperty("role")]
        public ChatRole Role { get; set; }

        [JsonProperty("content", NullValueHandling = NullValueHandling.Include)]
        public string? Content { get; set; }

        [JsonProperty("name", NullValueHandling = NullValueHandling.Ignore)]
        public string? Name { get; set; }

        [JsonProperty("tool_call_id", NullValueHandling = NullValueHandling.Ignore)]
        public string? ToolCallId { get; set; }

        [JsonProperty("tool_calls", NullValueHandling = NullValueHandling.Ignore)]
        public List<ToolCall>? ToolCalls { get; set; }

        public static ChatMessage System(string content)
        {
            return new ChatMessage
            {
                Role = ChatRole.System,
                Content = content
            };
        }

        public static ChatMessage User(string content)
        {
            return new ChatMessage
            {
                Role = ChatRole.User,
                Content = content
            };
        }

        public static ChatMessage Assistant(string? content, List<ToolCall>? toolCalls = null)
        {
            return new ChatMessage
            {
                Role = ChatRole.Assistant,
                Content = content,
                ToolCalls = toolCalls != null && toolCalls.Count > 0 ? toolCalls : null
            };
        }

        public static ChatMessage Tool(string toolCallId, string toolName, string content)
        {
            return new ChatMessage
            {
                Role = ChatRole.Tool,
                ToolCallId = toolCallId,
                Name = toolName,
                Content = content
            };
        }
    }
}
