using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ModAgent.Models;

namespace ModAgent.Tokens
{
    /// <summary>
    /// Estimates or calculates token counts for text and chat message histories.
    /// </summary>
    public interface ITokenCounter
    {
        Task<int> CountTokensAsync(string text, CancellationToken cancellationToken = default);
        Task<int> CountTokensAsync(IEnumerable<ChatMessage> messages, CancellationToken cancellationToken = default);
    }
}
