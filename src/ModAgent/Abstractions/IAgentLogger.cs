using System;

namespace ModAgent.Abstractions
{
    /// <summary>
    /// Severity levels for ModAgent diagnostic messages.
    /// </summary>
    public enum AgentLogLevel
    {
        Debug = 0,
        Info = 1,
        Warning = 2,
        Error = 3
    }

    /// <summary>
    /// Engine-agnostic logging adapter so host mods can route logs to RimWorld, Bannerlord, Unity, or console.
    /// </summary>
    public interface IAgentLogger
    {
        void Log(AgentLogLevel level, string message, Exception? exception = null);
    }

    /// <summary>
    /// No-op logger used by default when no logger is configured.
    /// </summary>
    public sealed class NullAgentLogger : IAgentLogger
    {
        public static readonly NullAgentLogger Instance = new NullAgentLogger();

        private NullAgentLogger()
        {
        }

        public void Log(AgentLogLevel level, string message, Exception? exception = null)
        {
        }
    }

    /// <summary>
    /// Logger that writes formatted log entries to <see cref="Console"/>.
    /// </summary>
    public sealed class ConsoleAgentLogger : IAgentLogger
    {
        private readonly AgentLogLevel _minLevel;

        public ConsoleAgentLogger(AgentLogLevel minLevel = AgentLogLevel.Info)
        {
            _minLevel = minLevel;
        }

        public void Log(AgentLogLevel level, string message, Exception? exception = null)
        {
            if (level < _minLevel)
            {
                return;
            }

            var line = exception == null
                ? $"[ModAgent][{level}] {message}"
                : $"[ModAgent][{level}] {message} | {exception}";

            if (level >= AgentLogLevel.Error)
            {
                Console.Error.WriteLine(line);
            }
            else
            {
                Console.WriteLine(line);
            }
        }
    }

    /// <summary>
    /// Logger backed by a user-supplied delegate.
    /// </summary>
    public sealed class DelegateAgentLogger : IAgentLogger
    {
        private readonly Action<AgentLogLevel, string, Exception?> _handler;

        public DelegateAgentLogger(Action<AgentLogLevel, string, Exception?> handler)
        {
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        }

        public void Log(AgentLogLevel level, string message, Exception? exception = null)
        {
            _handler(level, message, exception);
        }
    }
}
