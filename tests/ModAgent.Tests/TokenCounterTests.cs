using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using ModAgent.Models;
using ModAgent.Tokens;
using Newtonsoft.Json.Linq;
using Xunit;

namespace ModAgent.Tests
{
    public sealed class TokenCounterTests
    {
        [Fact]
        public async Task HeuristicTokenCounter_HandlesEmptyLatinCyrillicAndJson()
        {
            var counter = new HeuristicTokenCounter();

            Assert.Equal(0, await counter.CountTokensAsync(string.Empty));

            int latinTokens = await counter.CountTokensAsync("Hello world from ModAgent!");
            int cyrillicTokens = await counter.CountTokensAsync("Привет мир из ModAgent!");
            int jsonTokens = await counter.CountTokensAsync("{\"a\":1,\"b\":[2,3]}");

            Assert.True(latinTokens >= 5 && latinTokens <= 12);
            Assert.True(cyrillicTokens >= latinTokens);
            Assert.True(jsonTokens >= 6);

            int msgTokens = await counter.CountTokensAsync(new[]
            {
                ChatMessage.User("Test message")
            });
            Assert.True(msgTokens > 4);
        }

        [Fact]
        public async Task LlamaCppTokenCounter_UsesTokenizeEndpointWhenAvailable()
        {
            var handler = new MockHttpMessageHandler((req, _, _) =>
            {
                Assert.Equal("http://localhost:8080/tokenize", req.RequestUri?.ToString());
                return Task.FromResult(MockHttpMessageHandler.JsonResponse(
                    HttpStatusCode.OK,
                    @"{""tokens"":[101, 202, 303, 404, 505]}"));
            });

            using var http = new HttpClient(handler);
            using var counter = new LlamaCppTokenCounter("http://localhost:8080/v1", httpClient: http);

            int count = await counter.CountTokensAsync("Some text to tokenize");
            Assert.Equal(5, count);
            Assert.Single(handler.CapturedBodies);
            Assert.Equal("Some text to tokenize", JObject.Parse(handler.CapturedBodies[0])["content"]?.ToString());
        }

        [Fact]
        public async Task LlamaCppTokenCounter_FallsBackToHeuristicOnFailure()
        {
            var handler = new MockHttpMessageHandler((_, _, _) =>
                Task.FromResult(MockHttpMessageHandler.JsonResponse(HttpStatusCode.InternalServerError, "error")));

            var heuristic = new HeuristicTokenCounter();
            using var http = new HttpClient(handler);
            using var counter = new LlamaCppTokenCounter("http://localhost:8080", httpClient: http, fallback: heuristic);

            const string text = "Fallback verification text";
            int count = await counter.CountTokensAsync(text);
            Assert.Equal(heuristic.CountTokens(text), count);
        }
    }
}
