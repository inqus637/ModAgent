using System;

namespace ModAgent.Skills
{
    public sealed class SkillDefinition
    {
        public string Name { get; }
        public string Description { get; }
        public string Instructions { get; }
        public string? SourcePath { get; }

        public SkillDefinition(string name, string description, string instructions, string? sourcePath = null)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Skill name must not be empty.", nameof(name));
            }

            Name = name.Trim();
            Description = description?.Trim() ?? string.Empty;
            Instructions = instructions ?? string.Empty;
            SourcePath = sourcePath;
        }
    }
}
