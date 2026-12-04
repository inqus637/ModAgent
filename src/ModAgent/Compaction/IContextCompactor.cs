using System.Threading;
using System.Threading.Tasks;
using ModAgent.Providers;
using ModAgent.Tokens;

namespace ModAgent.Compaction
{
    /// <summary>
    /// Compacts older conversation history into a structured summary using hysteresis thresholds.
    /// </summary>
    public interface IContextCompactor
    {
        CompactionOptions Options { get; }
        bool ShouldCompact(int currentContextTokens);
        Task<CompactionResult> CompactAsync(
            AgentSession session,
            ILlmProvider defaultProvider,
            ITokenCounter tokenCounter,
            int staticPrefixTokens = 0,
            CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Optional extension of <see cref="IContextCompactor"/> supporting forced emergency compaction
    /// when a provider rejects a request for context overflow or truncates with <c>finish_reason == "length"</c>.
    /// </summary>
    public interface IOverflowCompactor : IContextCompactor
    {
        Task<CompactionResult> ForceCompactAsync(
            AgentSession session,
            ILlmProvider defaultProvider,
            ITokenCounter tokenCounter,
            int staticPrefixTokens = 0,
            CancellationToken cancellationToken = default);
    }
}
