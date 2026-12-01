using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace ModAgent.Tools
{
    /// <summary>
    /// Represents a callable tool exposed to the LLM.
    /// </summary>
    public interface IAgentTool
    {
        string Name { get; }
        string Description { get; }
        JObject ParametersSchema { get; }
        bool RunOnMainThread { get; }
        Task<string> ExecuteAsync(string argumentsJson, CancellationToken cancellationToken = default);
    }
}
