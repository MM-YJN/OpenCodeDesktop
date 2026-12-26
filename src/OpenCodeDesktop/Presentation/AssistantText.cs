using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace OpenCodeDesktop.Presentation;

internal enum AssistantTextStyle { Body, Heading, Strong, Code }

internal readonly record struct AssistantRun(string Text, AssistantTextStyle Style);

/// <summary>Lightweight display formatting for prose only. History and fenced code stay verbatim.</summary>
internal static class AssistantText
{
    private static readonly Regex s_inline = new(@"`[^`\r\n]+`|\*\*[^*\r\n]+\*\*", RegexOptions.NonBacktracking);

    internal static IReadOnlyList<AssistantRun> Format(string text)
    {
        // A large generated list must not create thousands of native objects on the UI thread.
        const int maxRuns = 512;
        AssistantRun[] runs = text.Length > 32768 ? [] : [.. Parse(text).Take(maxRuns + 1)];
        return runs.Length is 0 or > maxRuns ? [new(text, AssistantTextStyle.Body)] : runs;
    }

    private static IEnumerable<AssistantRun> Parse(string text)
    {
        bool first = true;
        foreach (string line in text.ReplaceLineEndings("\n").Split('\n'))
        {
            if (!first)
            {
                yield return new("\n", AssistantTextStyle.Body);
            }
            first = false;

            int hashes = line.Length - line.AsSpan().TrimStart('#').Length;
            bool heading = hashes is >= 1 and <= 6 && line.Length > hashes + 1 && line[hashes] == ' ';
            AssistantTextStyle style = heading ? AssistantTextStyle.Heading : AssistantTextStyle.Body;
            int start = heading ? hashes + 1 : 0;
            if (line.StartsWith("- ", StringComparison.Ordinal) || line.StartsWith("* ", StringComparison.Ordinal))
            {
                yield return new("•  ", AssistantTextStyle.Body);
                start = 2;
            }

            foreach (Match match in s_inline.Matches(line, start))
            {
                if (match.Index > start)
                {
                    yield return new(line[start..match.Index], style);
                }
                bool code = line[match.Index] == '`';
                int marker = code ? 1 : 2;
                yield return new(match.Value[marker..^marker], code ? AssistantTextStyle.Code :
                    heading ? AssistantTextStyle.Heading : AssistantTextStyle.Strong);
                start = match.Index + match.Length;
            }
            if (start < line.Length)
            {
                yield return new(line[start..], style);
            }
        }
    }
}
