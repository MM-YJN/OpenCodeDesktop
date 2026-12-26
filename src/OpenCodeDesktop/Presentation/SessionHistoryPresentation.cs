using System;
using System.Collections.Generic;
using System.Linq;

using OpenCodeDesktop.Core.Workspaces;

namespace OpenCodeDesktop.Presentation;

internal sealed record HistoryChoice(string Label, HistoryMessage? Message)
{
    internal static HistoryChoice[] Choices(IReadOnlyList<HistoryMessage> history)
    {
        List<HistoryChoice> choices = [];
        if (history.Count > 0 && LiveWorkspace.IsForkBoundary(history[^1]))
        {
            choices.Add(new("Entire conversation", null));
        }
        for (int index = history.Count - 1; index >= 0; index--)
        {
            HistoryMessage message = history[index];
            if (!LiveWorkspace.IsForkBoundary(message))
            {
                continue;
            }
            string label = message.Kind switch
            {
                "user" => "You · " + Snippet(message),
                "assistant" => "Assistant · " + Snippet(message),
                "idle" => "End of turn",
                "agent-switched" => "Agent change",
                _ => "Model change",
            };
            choices.Add(new($"{index + 1}   {label}", message));
        }
        return choices.ToArray();
    }

    internal static string Snippet(HistoryMessage message)
    {
        string text = message.Text.Trim().Replace('\r', ' ').Replace('\n', ' ');
        if (text.Length == 0)
        {
            return message.FileReferences.Count > 0 ? "Attachment" : "Recorded message";
        }
        if (text.Length <= 72)
        {
            return text;
        }
        return text[..(char.IsHighSurrogate(text[71]) ? 71 : 72)] + "…";
    }

    internal static string RevertBlock(HistoryMessage? message, string? blocked)
    {
        return blocked ?? (message?.Kind == "user" ? "" : "Choose a user message to revert.");
    }

    internal static string StageEffect(bool files) => files
        ? "Staging replaces the listed files now. History stays until commit."
        : "Staging keeps files and history. Commit removes these turns.";

    internal static string CommitEffect(bool files) => files
        ? "Files already restored. Clear replaces them with their pre-stage versions. Commit removes these turns and keeps the files as they are."
        : "Clear keeps the conversation. Commit removes these turns. Files stay unchanged.";

    internal static string AffectedTurns(RevertPreview preview)
    {
        return string.Join("\n", preview.Affected.Where(m => m.Kind == "user").Select((m, index) => $"{index + 1}. {Snippet(m)}"));
    }
}
