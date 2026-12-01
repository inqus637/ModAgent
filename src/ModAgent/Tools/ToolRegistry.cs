using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace ModAgent.Tools
{
    /// <summary>
    /// Thread-safe registry of agent tools supporting attribute-based reflection and imperative registration.
    /// Returns tools sorted alphabetically by name for deterministic KV-cache friendly prompts.
    /// </summary>
    public sealed class ToolRegistry : IToolRegistry
    {
        private readonly object _sync = new object();
        private readonly Dictionary<string, IAgentTool> _tools = new Dictionary<string, IAgentTool>(StringComparer.Ordinal);

        public void Register(IAgentTool tool)
        {
            if (tool == null)
            {
                throw new ArgumentNullException(nameof(tool));
            }

            if (string.IsNullOrWhiteSpace(tool.Name))
            {
                throw new ArgumentException("Tool name must not be empty.", nameof(tool));
            }

            lock (_sync)
            {
                _tools[tool.Name] = tool;
            }
        }

        public void RegisterFromObject(object target)
        {
            if (target == null)
            {
                throw new ArgumentNullException(nameof(target));
            }

            Type type = target.GetType();
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

            foreach (MethodInfo method in type.GetMethods(flags))
            {
                var attr = method.GetCustomAttribute<AgentToolAttribute>();
                if (attr == null)
                {
                    continue;
                }

                var tool = new ReflectionAgentTool(
                    attr.Name,
                    attr.Description,
                    method.IsStatic ? null : target,
                    method,
                    attr.RunOnMainThread);
                Register(tool);
            }
        }

        public void RegisterFromType<T>()
        {
            RegisterFromType(typeof(T));
        }

        public void RegisterFromType(Type type)
        {
            if (type == null)
            {
                throw new ArgumentNullException(nameof(type));
            }

            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            foreach (MethodInfo method in type.GetMethods(flags))
            {
                var attr = method.GetCustomAttribute<AgentToolAttribute>();
                if (attr == null)
                {
                    continue;
                }

                var tool = new ReflectionAgentTool(
                    attr.Name,
                    attr.Description,
                    null,
                    method,
                    attr.RunOnMainThread);
                Register(tool);
            }
        }

        public void Register(string name, string description, Delegate handler, bool runOnMainThread = false)
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }

            var tool = new ReflectionAgentTool(name, description, handler.Target, handler.Method, runOnMainThread);
            Register(tool);
        }

        public void Register(
            string name,
            string description,
            JObject parametersSchema,
            Func<string, CancellationToken, Task<string>> handler,
            bool runOnMainThread = false)
        {
            Register(new DelegateAgentTool(name, description, parametersSchema, handler, runOnMainThread));
        }

        public void Register(
            string name,
            string description,
            JObject parametersSchema,
            Func<string, string> handler,
            bool runOnMainThread = false)
        {
            if (handler == null)
            {
                throw new ArgumentNullException(nameof(handler));
            }

            Register(new DelegateAgentTool(
                name,
                description,
                parametersSchema,
                (args, _) => Task.FromResult(handler(args)),
                runOnMainThread));
        }

        public bool Unregister(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            lock (_sync)
            {
                return _tools.Remove(name);
            }
        }

        public bool TryGetTool(string name, out IAgentTool tool)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                tool = null!;
                return false;
            }

            lock (_sync)
            {
                return _tools.TryGetValue(name, out tool!);
            }
        }

        public IReadOnlyList<IAgentTool> GetAllTools()
        {
            lock (_sync)
            {
                return _tools.Values
                    .OrderBy(t => t.Name, StringComparer.Ordinal)
                    .ToList();
            }
        }
    }
}
