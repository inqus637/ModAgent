using System;
using System.Threading;
using System.Threading.Tasks;
using ModAgent.Tools;
using Newtonsoft.Json.Linq;

namespace ModAgent.Skills
{
    /// <summary>
    /// Built-in <c>load_skill</c> tool implementing Progressive Disclosure for <see cref="ISkillProvider"/>.
    /// </summary>
    public sealed class LoadSkillTool : IAgentTool
    {
        public const string ToolName = "load_skill";

        private static readonly JObject Schema = new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["name"] = new JObject
                {
                    ["type"] = "string",
                    ["description"] = "Exact name of the skill to load from the available skills catalog."
                }
            },
            ["required"] = new JArray("name")
        };

        private readonly ISkillProvider _skillProvider;
        private readonly Action<string>? _onSkillLoaded;

        public string Name => ToolName;
        public string Description => "Loads the full instructions for a skill by name.";
        public JObject ParametersSchema => Schema;
        public bool RunOnMainThread => false;

        public LoadSkillTool(ISkillProvider skillProvider, Action<string>? onSkillLoaded = null)
        {
            _skillProvider = skillProvider ?? throw new ArgumentNullException(nameof(skillProvider));
            _onSkillLoaded = onSkillLoaded;
        }

        public Task<string> ExecuteAsync(string argumentsJson, CancellationToken cancellationToken = default)
        {
            string? skillName = null;
            if (!string.IsNullOrWhiteSpace(argumentsJson))
            {
                JObject args = JObject.Parse(argumentsJson);
                if (args.TryGetValue("name", StringComparison.OrdinalIgnoreCase, out JToken? token))
                {
                    skillName = token?.ToString();
                }
            }

            if (string.IsNullOrWhiteSpace(skillName))
            {
                throw new ArgumentException("Missing required parameter 'name'.");
            }

            if (!_skillProvider.TryGetSkill(skillName!, out SkillDefinition skill))
            {
                return Task.FromResult($"Error: Skill '{skillName}' was not found.");
            }

            _onSkillLoaded?.Invoke(skill.Name);

            string result = $"# Skill: {skill.Name}\n{skill.Instructions}";
            return Task.FromResult(result);
        }
    }
}
