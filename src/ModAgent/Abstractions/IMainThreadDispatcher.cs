using System;
using System.Threading;
using System.Threading.Tasks;

namespace ModAgent.Abstractions
{
    /// <summary>
    /// Marshals tool execution onto the game engine's main thread when a tool has <c>RunOnMainThread = true</c>.
    /// </summary>
    public interface IMainThreadDispatcher
    {
        Task<T> InvokeAsync<T>(Func<T> action, CancellationToken cancellationToken = default);
    }
}
