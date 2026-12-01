using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using ModAgent.Tools;
using Newtonsoft.Json.Linq;
using Xunit;

namespace ModAgent.Tests
{
    public sealed class ToolRegistryTests
    {
        public enum ResourceKind
        {
            Wood,
            Steel,
            Silver
        }

        private sealed class SampleGameTools
        {
            [AgentTool("z_sync_add", "Adds two numbers", RunOnMainThread = false)]
            public string Add(
                [ToolParam("First operand")] int a,
                [ToolParam("Second operand")] int b = 10)
            {
                return (a + b).ToString();
            }

            [AgentTool("a_async_dispatch", "Checks resource stockpile", RunOnMainThread = true)]
            public async Task<string> CheckStockpileAsync(
                [ToolParam("Resource types to inspect")] List<ResourceKind> kinds,
                [ToolParam("Include reserved items")] bool includeReserved = false,
                CancellationToken ct = default)
            {
                await Task.Delay(1, ct);
                return $"{string.Join(",", kinds)}|reserved={includeReserved}";
            }

            [AgentTool("failing_tool", "Always throws")]
            public string Fail()
            {
                throw new InvalidOperationException("Boom from game logic");
            }
        }

        private sealed class StaticToolHost
        {
            [AgentTool("static_ping", "Static ping tool")]
            public static string Ping(ResourceKind kind) => $"Pong:{kind}";
        }

        [Fact]
        public void RegisterFromObject_GeneratesSchemasAndSortsAlphabetically()
        {
            var registry = new ToolRegistry();
            registry.RegisterFromObject(new SampleGameTools());
            registry.RegisterFromType<StaticToolHost>();

            IReadOnlyList<IAgentTool> tools = registry.GetAllTools();
            Assert.Equal(new[] { "a_async_dispatch", "failing_tool", "static_ping", "z_sync_add" }, tools.Select(t => t.Name).ToArray());

            IAgentTool dispatchTool = tools[0];
            Assert.True(dispatchTool.RunOnMainThread);

            JObject schema = dispatchTool.ParametersSchema;
            Assert.Equal("object", schema["type"]?.ToString());
            Assert.Null(schema["properties"]?["ct"]);

            JToken? kindsProp = schema["properties"]?["kinds"];
            Assert.Equal("array", kindsProp?["type"]?.ToString());
            Assert.Equal("string", kindsProp?["items"]?["type"]?.ToString());
            Assert.Equal(new[] { "Wood", "Steel", "Silver" }, kindsProp?["items"]?["enum"]?.Values<string>().ToArray());

            JToken? reservedProp = schema["properties"]?["includeReserved"];
            Assert.Equal("boolean", reservedProp?["type"]?.ToString());
            Assert.Equal(false, reservedProp?["default"]?.Value<bool>());

            string?[]? required = schema["required"]?.Values<string>().ToArray();
            Assert.Equal(new string?[] { "kinds" }, required);
        }

        [Fact]
        public async Task ExecuteAsync_SupportsSyncAsyncDefaultsAndEnums()
        {
            var registry = new ToolRegistry();
            registry.RegisterFromObject(new SampleGameTools());

            Assert.True(registry.TryGetTool("z_sync_add", out IAgentTool addTool));
            string sum = await addTool.ExecuteAsync("{\"a\": 5}");
            Assert.Equal("15", sum);

            Assert.True(registry.TryGetTool("a_async_dispatch", out IAgentTool asyncTool));
            string res = await asyncTool.ExecuteAsync("{\"kinds\": [\"wood\", \"STEEL\"], \"includeReserved\": true}");
            Assert.Equal("Wood,Steel|reserved=True", res);
        }

        [Fact]
        public async Task ExecuteAsync_UnwrapsTargetInvocationExceptionAndValidatesMissingArgs()
        {
            var registry = new ToolRegistry();
            registry.RegisterFromObject(new SampleGameTools());

            Assert.True(registry.TryGetTool("failing_tool", out IAgentTool failTool));
            InvalidOperationException ex = await Assert.ThrowsAsync<InvalidOperationException>(() => failTool.ExecuteAsync("{}"));
            Assert.Equal("Boom from game logic", ex.Message);

            Assert.True(registry.TryGetTool("z_sync_add", out IAgentTool addTool));
            ArgumentException missingEx = await Assert.ThrowsAsync<ArgumentException>(() => addTool.ExecuteAsync("{}"));
            Assert.Contains("a", missingEx.Message);
        }

        [Fact]
        public async Task Register_SupportsDelegateAndRawSchemaRegistration()
        {
            var registry = new ToolRegistry();
            Func<string, int, string> fn = (string target, int count) => $"{target}:{count}";
            registry.Register("greet", "Greets a target", fn);

            registry.Register(
                "raw_tool",
                "Raw JSON tool",
                new JObject { ["type"] = "object", ["properties"] = new JObject() },
                args => $"raw:{args}");

            Assert.True(registry.TryGetTool("greet", out IAgentTool greetTool));
            Assert.Equal("Colonist:3", await greetTool.ExecuteAsync("{\"target\":\"Colonist\",\"count\":3}"));

            Assert.True(registry.TryGetTool("raw_tool", out IAgentTool rawTool));
            Assert.Equal("raw:{\"x\":1}", await rawTool.ExecuteAsync("{\"x\":1}"));
        }
    }
}
