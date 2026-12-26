using OpenCodeDesktop.Core.Workspaces;
using OpenCodeDesktop.Presentation;

namespace OpenCodeDesktop.Presentation.Tests;

public sealed class SessionHistoryPresentationTests
{
    [Fact]
    public void PickerIdentifiesLoadedBoundariesAndExcludesUnverifiedKindsAndPartialAnswers()
    {
        HistoryChoice[] choices = HistoryChoice.Choices([
            new("model", "model-switched", ""),
            new("agent", "agent-switched", ""),
            new("first", "user", "Repeat"),
            new("draft", "assistant", "Partial") { IsComplete = false },
            new("future", "unsupported", ""),
            new("second", "user", "Repeat"),
            new("answer", "assistant", "Complete"),
            new("idle", "idle", ""),
        ]);
        Assert.Equal([null, "idle", "answer", "second", "first", "agent", "model"], choices.Select(c => c.Message?.Id));
        Assert.NotEqual(choices[3].Label, choices[4].Label);
        Assert.Empty(HistoryChoice.Choices([]));
        Assert.Empty(HistoryChoice.Choices([new("live", "assistant", "") { IsComplete = false }]));
        Assert.Equal("", HistoryChoice.RevertBlock(choices[3].Message, null));
        Assert.Contains("user message", HistoryChoice.RevertBlock(choices[2].Message, null), StringComparison.Ordinal);
        Assert.Equal("Queue pending", HistoryChoice.RevertBlock(choices[3].Message, "Queue pending"));
    }

    [Fact]
    public void LabelsDistinguishImmediateFileEffectsAndTruncateWithoutSplittingUnicode()
    {
        string sample = new string('a', 71) + "😀\nmore";
        Assert.Equal(new string('a', 71) + "…", HistoryChoice.Snippet(new("m", "user", sample)));
        Assert.Contains("now", HistoryChoice.StageEffect(true), StringComparison.Ordinal);
        Assert.Contains("keeps files", HistoryChoice.StageEffect(false), StringComparison.Ordinal);
        Assert.Contains("Clear replaces", HistoryChoice.CommitEffect(true), StringComparison.Ordinal);
        Assert.Contains("Files stay unchanged", HistoryChoice.CommitEffect(false), StringComparison.Ordinal);
    }
}
