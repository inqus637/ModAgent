using System;
using System.Collections.Generic;
using System.Linq;

namespace ModAgent.Skills
{
    /// <summary>
    /// Programmatic in-memory skill registry.
    /// </summary>
    public sealed class InMemorySkillProvider : ISkillProvider
    {
        private readonly object _sync = new object();
        private readonly Dictionary<string, SkillDefinition> _skills = new Dictionary<string, SkillDefinition>(StringComparer.OrdinalIgnoreCase);

        public InMemorySkillProvider AddSkill(string name, string description, string instructions)
        {
            return AddSkill(new SkillDefinition(name, description, instructions));
        }

        public InMemorySkillProvider AddSkill(SkillDefinition skill)
        {
            if (skill == null)
            {
                throw new ArgumentNullException(nameof(skill));
            }

            lock (_sync)
            {
                _skills[skill.Name] = skill;
            }

            return this;
        }

        public bool RemoveSkill(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return false;
            }

            lock (_sync)
            {
                return _skills.Remove(name.Trim());
            }
        }

        public IReadOnlyList<SkillDefinition> GetSkills()
        {
            lock (_sync)
            {
                return _skills.Values
                    .OrderBy(s => s.Name, StringComparer.Ordinal)
                    .ToList();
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
                return _skills.TryGetValue(name.Trim(), out skill!);
            }
        }
    }

    /// <summary>
    /// Combines multiple <see cref="ISkillProvider"/> instances into a single sorted view.
    /// </summary>
    public sealed class CompositeSkillProvider : ISkillProvider
    {
        private readonly IReadOnlyList<ISkillProvider> _providers;

        public CompositeSkillProvider(params ISkillProvider[] providers)
        {
            _providers = providers ?? Array.Empty<ISkillProvider>();
        }

        public CompositeSkillProvider(IEnumerable<ISkillProvider> providers)
        {
            _providers = (providers ?? throw new ArgumentNullException(nameof(providers))).ToList();
        }

        public IReadOnlyList<SkillDefinition> GetSkills()
        {
            var merged = new Dictionary<string, SkillDefinition>(StringComparer.OrdinalIgnoreCase);
            foreach (ISkillProvider provider in _providers)
            {
                if (provider == null)
                {
                    continue;
                }

                foreach (SkillDefinition skill in provider.GetSkills())
                {
                    merged[skill.Name] = skill;
                }
            }

            return merged.Values
                .OrderBy(s => s.Name, StringComparer.Ordinal)
                .ToList();
        }

        public bool TryGetSkill(string name, out SkillDefinition skill)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                skill = null!;
                return false;
            }

            for (int i = _providers.Count - 1; i >= 0; i--)
            {
                ISkillProvider provider = _providers[i];
                if (provider != null && provider.TryGetSkill(name, out skill))
                {
                    return true;
                }
            }

            skill = null!;
            return false;
        }
    }
}
