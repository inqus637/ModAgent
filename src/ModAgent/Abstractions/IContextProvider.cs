using System.Threading;
using System.Threading.Tasks;

namespace ModAgent.Abstractions
{
    /// <summary>
    /// Supplies transient live game state appended to the tail of each LLM request without polluting session history.
    /// </summary>
    public interface IContextProvider
    {
        Task<string?> GetLiveContextAsync(CancellationToken cancellationToken = default);
    }
}
