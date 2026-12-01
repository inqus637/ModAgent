using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using ModAgent.Models;

namespace ModAgent.Tokens
{
    /// <summary>
    /// Fast offline heuristic token counter calibrated for Latin, Cyrillic, CJK, and JSON payloads.
    /// </summary>
    public sealed class HeuristicTokenCounter : ITokenCounter
    {
        private const double LatinTokensPerChar = 0.27;
        private const double CyrillicTokensPerChar = 0.58;
        private const double CjkTokensPerChar = 1.25;
        private const double JsonStructuralTokensPerChar = 0.55;
        private const double OtherNonAsciiTokensPerChar = 0.85;
        private const int MessageFramingOverhead = 4;

        public int CountTokens(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return 0;
            }

            double sum = 0.0;
            for (int i = 0; i < text!.Length; i++)
            {
                char c = text[i];
                if (IsJsonStructuralChar(c))
                {
                    sum += JsonStructuralTokensPerChar;
                }
                else if (c <= 0x007F)
                {
                    sum += LatinTokensPerChar;
                }
                else if (c >= 0x0400 && c <= 0x04FF)
                {
                    sum += CyrillicTokensPerChar;
                }
                else if (IsCjkChar(c))
                {
                    sum += CjkTokensPerChar;
                }
                else
                {
                    sum += OtherNonAsciiTokensPerChar;
                }
            }

            return Math.Max(1, (int)Math.Ceiling(sum));
        }

        public int CountTokens(IEnumerable<ChatMessage>? messages)
        {
            if (messages == null)
            {
                return 0;
            }

            int total = 0;
            foreach (ChatMessage msg in messages)
            {
                if (msg == null)
                {
                    continue;
                }

                total += MessageFramingOverhead;
                total += CountTokens(msg.Content);

                if (!string.IsNullOrEmpty(msg.Name))
                {
                    total += CountTokens(msg.Name);
                }

                if (msg.ToolCalls != null)
                {
                    foreach (ToolCall tc in msg.ToolCalls)
                    {
                        total += 4;
                        total += CountTokens(tc.Function?.Name);
                        total += CountTokens(tc.Function?.Arguments);
                    }
                }
            }

            return total;
        }

        public Task<int> CountTokensAsync(string text, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(CountTokens(text));
        }

        public Task<int> CountTokensAsync(IEnumerable<ChatMessage> messages, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(CountTokens(messages));
        }

        private static bool IsJsonStructuralChar(char c)
        {
            return c == '{' || c == '}' || c == '[' || c == ']' || c == ':' || c == ',' || c == '"';
        }

        private static bool IsCjkChar(char c)
        {
            return (c >= 0x4E00 && c <= 0x9FFF) ||
                   (c >= 0x3400 && c <= 0x4DBF) ||
                   (c >= 0x3040 && c <= 0x30FF) ||
                   (c >= 0xAC00 && c <= 0xD7AF);
        }
    }
}
