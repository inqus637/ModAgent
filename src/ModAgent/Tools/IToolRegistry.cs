using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace ModAgent.Tools
{
    public interface IToolRegistry
    {
        void Register(IAgentTool tool);
        void RegisterFromObject(object target);
        void RegisterFromType<T>();
        void RegisterFromType(Type type);
        void Register(string name, string description, Delegate handler, bool runOnMainThread = false);
        void Register(string name, string description, JObject parametersSchema, Func<string, CancellationToken, Task<string>> handler, bool runOnMainThread = false);
        void Register(string name, string description, JObject parametersSchema, Func<string, string> handler, bool runOnMainThread = false);
        bool Unregister(string name);
        bool TryGetTool(string name, out IAgentTool tool);
        IReadOnlyList<IAgentTool> GetAllTools();
    }
}
