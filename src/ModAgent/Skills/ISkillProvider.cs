using System.Collections.Generic;

namespace ModAgent.Skills
{
    /// <summary>
    /// Provides discoverable skills for Progressive Disclosure (catalog in system prompt, full instructions via <c>load_skill</c>).
    /// </summary>
    public interface ISkillProvider
    {
        /// <summary>
        /// Returns all available skills sorted alphabetically by <see cref="SkillDefinition.Name"/>.
        /// </summary>
        IReadOnlyList<SkillDefinition> GetSkills();

        bool TryGetSkill(string name, out SkillDefinition skill);
    }
}
