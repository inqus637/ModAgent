using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ModAgent.Skills;
using Xunit;

namespace ModAgent.Tests
{
    public sealed class SkillSystemTests
    {
        [Fact]
        public void SkillFrontmatterParser_ParsesQuotedAndMultilineFrontmatter()
        {
            const string md = @"---
name: ""colony_defense""
description: |
  Plan defensive turrets
  and sandbag lines.
---
# Colony Defense
Build killbox chokepoints and assign ranged pawns.";

            SkillDefinition skill = SkillFrontmatterParser.Parse(md);
            Assert.Equal("colony_defense", skill.Name);
            Assert.Equal("Plan defensive turrets\nand sandbag lines.", skill.Description);
            Assert.Equal("# Colony Defense\nBuild killbox chokepoints and assign ranged pawns.", skill.Instructions);
        }

        [Fact]
        public void FileSkillProvider_ScansDirectoriesAndSortsAlphabetically()
        {
            string tempRoot = Path.Combine(Path.GetTempPath(), "modagent_skills_" + Guid.NewGuid().ToString("N"));
            try
            {
                string dirB = Path.Combine(tempRoot, "trading");
                string dirA = Path.Combine(tempRoot, "agriculture");
                Directory.CreateDirectory(dirB);
                Directory.CreateDirectory(dirA);

                File.WriteAllText(Path.Combine(dirB, "SKILL.md"), "---\nname: z_trading\ndescription: Caravan routes\n---\nTrade silver.");
                File.WriteAllText(Path.Combine(dirA, "SKILL.md"), "---\nname: a_farming\ndescription: Crop schedules\n---\nPlant rice.");

                var provider = new FileSkillProvider(tempRoot);
                var skills = provider.GetSkills();

                Assert.Equal(2, skills.Count);
                Assert.Equal(new[] { "a_farming", "z_trading" }, skills.Select(s => s.Name).ToArray());
                Assert.True(provider.TryGetSkill("Z_TRADING", out SkillDefinition trading));
                Assert.Equal("Trade silver.", trading.Instructions);
            }
            finally
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
        }

        [Fact]
        public async Task LoadSkillTool_LoadsInstructionsAndRecordsActivation()
        {
            var memory = new InMemorySkillProvider()
                .AddSkill("medical", "Treat injuries", "Use glitterworld medicine on infections.");
            var composite = new CompositeSkillProvider(memory);

            string? loaded = null;
            var tool = new LoadSkillTool(composite, name => loaded = name);

            string output = await tool.ExecuteAsync("{\"name\": \"medical\"}");
            Assert.Equal("medical", loaded);
            Assert.Contains("Use glitterworld medicine on infections.", output);

            string missing = await tool.ExecuteAsync("{\"name\": \"unknown\"}");
            Assert.StartsWith("Error:", missing);
        }
    }
}
