using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ModAgent.Abstractions;

namespace ModAgent.Skills
{
    /// <summary>
    /// Discovers and loads <c>SKILL.md</c> files from a directory tree.
    /// </summary>
    public sealed class FileSkillProvider : ISkillProvider
    {
        private readonly string _rootDirectory;
        private readonly IAgentLogger _logger;
        private readonly object _sync = new object();
        private Dictionary<string, SkillDefinition> _skillsByName = new Dictionary<string, SkillDefinition>(StringComparer.OrdinalIgnoreCase);
        private IReadOnlyList<SkillDefinition> _sortedSkills = Array.Empty<SkillDefinition>();

        public FileSkillProvider(string rootDirectory, bool throwIfMissing = false, IAgentLogger? logger = null)
        {
            if (string.IsNullOrWhiteSpace(rootDirectory))
            {
                throw new ArgumentException("Root directory must not be empty.", nameof(rootDirectory));
            }

            _rootDirectory = rootDirectory;
            _logger = logger ?? NullAgentLogger.Instance;

            if (throwIfMissing && !Directory.Exists(_rootDirectory))
            {
                throw new DirectoryNotFoundException($"Skills directory not found: '{_rootDirectory}'.");
            }

            Reload();
        }

        public void Reload()
        {
            var map = new Dictionary<string, SkillDefinition>(StringComparer.OrdinalIgnoreCase);

            if (Directory.Exists(_rootDirectory))
            {
                foreach (string filePath in Directory.GetFiles(_rootDirectory, "*.md", SearchOption.AllDirectories))
                {
                    if (!string.Equals(Path.GetFileName(filePath), "SKILL.md", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    try
                    {
                        string content = File.ReadAllText(filePath);
                        string? parentDir = Path.GetDirectoryName(filePath);
                        string? fallbackName = parentDir != null ? Path.GetFileName(parentDir) : null;
                        SkillDefinition skill = SkillFrontmatterParser.Parse(content, fallbackName, filePath);
                        map[skill.Name] = skill;
                    }
                    catch (Exception ex)
                    {
                        _logger.Log(AgentLogLevel.Warning, $"Failed to load skill from '{filePath}': {ex.Message}", ex);
                    }
                }
            }

            List<SkillDefinition> sorted = map.Values
                .OrderBy(s => s.Name, StringComparer.Ordinal)
                .ToList();

            lock (_sync)
            {
                _skillsByName = map;
                _sortedSkills = sorted;
            }
        }

        public IReadOnlyList<SkillDefinition> GetSkills()
        {
            lock (_sync)
            {
                return _sortedSkills;
            }
        }

        public bool TryGetSkill(string name, out SkillDefinition skill)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                skill = null!;
                return false;
            }

            lock (_sync)
            {
                return _skillsByName.TryGetValue(name.Trim(), out skill!);
            }
        }
    }
}
