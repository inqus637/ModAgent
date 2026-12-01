using System;

namespace ModAgent.Tools
{
    /// <summary>
    /// Marks a method as an agent tool that can be discovered and registered by <see cref="IToolRegistry"/>.
    /// </summary>
    [AttributeUsage(AttributeTargets.Method, AllowMultiple = false, Inherited = false)]
    public sealed class AgentToolAttribute : Attribute
    {
        public string Name { get; }
        public string Description { get; }
        public bool RunOnMainThread { get; set; }

        public AgentToolAttribute(string name, string description)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Tool name must not be empty.", nameof(name));
            }

            Name = name;
            Description = description ?? string.Empty;
        }
    }

    /// <summary>
    /// Provides a description (and optional required override) for a tool parameter in generated JSON Schema.
    /// </summary>
    [AttributeUsage(AttributeTargets.Parameter, AllowMultiple = false, Inherited = false)]
    public sealed class ToolParamAttribute : Attribute
    {
        public string Description { get; }
        public bool Required { get; set; } = true;

        public ToolParamAttribute(string description)
        {
            Description = description ?? string.Empty;
        }
    }
}
