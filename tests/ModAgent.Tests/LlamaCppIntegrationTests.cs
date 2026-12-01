using System;
using System.Threading.Tasks;
using ModAgent.Models;
using ModAgent.Providers;
using ModAgent.Tokens;
using ModAgent.Tools;
using Xunit;

namespace ModAgent.Tests
{
    public sealed class LlamaCppIntegrationTests
    {
        private sealed class LiveTestTools
        {
            [AgentTool("get_colony_time", "Returns the current in-game day and hour")]
            public string GetColonyTime() => "Day 12, 14:00";
        }

        /// <summary>
        /// Integration test against a live llama.cpp server.
        /// Set environment variable MODAGENT_LLAMACPP_URL (e.g. http://localhost:8080) to enable.
        /// </summary>
        [Fact]
        public async Task LiveLlamaCpp_ToolCallingAndTokenize_WhenConfigured()
        {
            string? baseUrl = Environment.GetEnvironmentVariable("MODAGENT_LLAMACPP_URL");
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                return;
            }

            string model = Environment.GetEnvironmentVariable("MODAGENT_LLAMACPP_MODEL") ?? "default";

            var providerOptions = new OpenAiProviderOptions
            {
                BaseUrl = baseUrl!,
                Model = model,
                Temperature = 0.0,
                MaxTokens = 256
            };
            providerOptions.ExtraBodyParameters["cache_prompt"] = true;

            using var provider = new OpenAiCompatibleProvider(providerOptions);
            using var tokenCounter = new LlamaCppTokenCounter(baseUrl!);

            int tokenized = await tokenCounter.CountTokensAsync("Hello llama.cpp");
            Assert.True(tokenized > 0);

            var registry = new ToolRegistry();
            registry.RegisterFromObject(new LiveTestTools());

            var client = new AgentClient(
                provider,
                new AgentClientOptions { SystemPrompt = "Always call get_colony_time when asked about time." },
                registry,
                tokenCounter: tokenCounter);

            using var session = new AgentSession();
            AgentTurnResult result = await client.RunTurnAsync(session, "What day and hour is it in the colony?");

            Assert.Equal(AgentStopReason.Completed, result.StopReason);
            Assert.False(string.IsNullOrWhiteSpace(result.FinalResponse));
        }
    }
}
