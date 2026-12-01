using System;
using System.Collections.Generic;
using System.Text;

namespace ModAgent.Skills
{
    /// <summary>
    /// Parses <c>SKILL.md</c> files with YAML frontmatter (<c>name</c>, <c>description</c>) and markdown body.
    /// </summary>
    public static class SkillFrontmatterParser
    {
        public static SkillDefinition Parse(string markdownContent, string? fallbackName = null, string? sourcePath = null)
        {
            if (markdownContent == null)
            {
                throw new ArgumentNullException(nameof(markdownContent));
            }

            string normalized = markdownContent.TrimStart('\uFEFF').Replace("\r\n", "\n");
            string[] lines = normalized.Split('\n');

            string? name = null;
            string description = string.Empty;
            int bodyStartIndex = 0;

            int firstNonEmpty = 0;
            while (firstNonEmpty < lines.Length && string.IsNullOrWhiteSpace(lines[firstNonEmpty]))
            {
                firstNonEmpty++;
            }

            if (firstNonEmpty < lines.Length && lines[firstNonEmpty].Trim() == "---")
            {
                int closingIndex = -1;
                for (int i = firstNonEmpty + 1; i < lines.Length; i++)
                {
                    if (lines[i].Trim() == "---")
                    {
                        closingIndex = i;
                        break;
                    }
                }

                if (closingIndex > firstNonEmpty)
                {
                    ParseFrontmatterLines(lines, firstNonEmpty + 1, closingIndex, out name, out description);
                    bodyStartIndex = closingIndex + 1;
                }
            }

            string effectiveName = !string.IsNullOrWhiteSpace(name)
                ? name!
                : (!string.IsNullOrWhiteSpace(fallbackName) ? fallbackName! : throw new FormatException("Skill frontmatter is missing 'name' and no fallback name was provided."));

            var bodyBuilder = new StringBuilder();
            for (int i = bodyStartIndex; i < lines.Length; i++)
            {
                if (i > bodyStartIndex)
                {
                    bodyBuilder.Append('\n');
                }

                bodyBuilder.Append(lines[i]);
            }

            string instructions = bodyBuilder.ToString().Trim();
            return new SkillDefinition(effectiveName, description, instructions, sourcePath);
        }

        private static void ParseFrontmatterLines(
            string[] lines,
            int startIndex,
            int endIndex,
            out string? name,
            out string description)
        {
            name = null;
            description = string.Empty;

            var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            for (int i = startIndex; i < endIndex; i++)
            {
                string line = lines[i];
                if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#", StringComparison.Ordinal))
                {
                    continue;
                }

                int colonIdx = line.IndexOf(':');
                if (colonIdx <= 0)
                {
                    continue;
                }

                string key = line.Substring(0, colonIdx).Trim();
                string rawVal = line.Substring(colonIdx + 1).Trim();

                if (rawVal == "|" || rawVal == ">" || rawVal == "|-" || rawVal == ">-")
                {
                    bool fold = rawVal.StartsWith(">", StringComparison.Ordinal);
                    var block = new StringBuilder();
                    int j = i + 1;
                    int? baseIndent = null;

                    while (j < endIndex)
                    {
                        string nextLine = lines[j];
                        if (string.IsNullOrWhiteSpace(nextLine))
                        {
                            if (block.Length > 0)
                            {
                                block.Append('\n');
                            }

                            j++;
                            continue;
                        }

                        int indent = CountLeadingSpaces(nextLine);
                        if (indent == 0)
                        {
                            break;
                        }

                        if (!baseIndent.HasValue)
                        {
                            baseIndent = indent;
                        }

                        int slice = Math.Min(baseIndent.Value, nextLine.Length);
                        string content = nextLine.Substring(slice);
                        if (block.Length > 0)
                        {
                            block.Append(fold ? ' ' : '\n');
                        }

                        block.Append(content.TrimEnd());
                        j++;
                    }

                    fields[key] = block.ToString().Trim();
                    i = j - 1;
                }
                else
                {
                    fields[key] = UnquoteYamlScalar(rawVal);
                }
            }

            if (fields.TryGetValue("name", out string? parsedName))
            {
                name = parsedName;
            }

            if (fields.TryGetValue("description", out string? parsedDesc))
            {
                description = parsedDesc;
            }
        }

        private static int CountLeadingSpaces(string s)
        {
            int count = 0;
            while (count < s.Length && s[count] == ' ')
            {
                count++;
            }

            return count;
        }

        private static string UnquoteYamlScalar(string value)
        {
            if (value.Length >= 2)
            {
                if ((value[0] == '"' && value[value.Length - 1] == '"') ||
                    (value[0] == '\'' && value[value.Length - 1] == '\''))
                {
                    string inner = value.Substring(1, value.Length - 2);
                    if (value[0] == '"')
                    {
                        inner = inner.Replace("\\\"", "\"").Replace("\\n", "\n").Replace("\\\\", "\\");
                    }
                    else
                    {
                        inner = inner.Replace("''", "'");
                    }

                    return inner;
                }
            }

            return value;
        }
    }
}
