using OpenCodeDesktop.Core.Workspaces;
using OpenCodeDesktop.Presentation;

namespace OpenCodeDesktop.Presentation.Tests;

public sealed partial class LiveTaskPresentationTests
{
    [Fact]
    public async Task OnlyTheRowPreviewIsShortenedAndTheSavedModeRemainsVisible()
    {
        string text = new string('x', 127) + "🌲\nSecond line";
        QueuedInput input = new("private", "s", 123, InputDelivery.Queue, text, ["notes.txt"], true);
        using Api api = new();
        api.Snapshot = api.Snapshot with { Inbox = [input] };
        api.Catalog.SetResult(new([new("m", "p", "Model")], [new("build", "Build")]));
        using LiveTaskWorkflow workflow = new(api, api);
        await workflow.OpenAsync(api.Session);
        SessionTaskState state = workflow.Find("s")!;
        QueuePresentation row = new(state, input, 0);
        Assert.True(row.CanCancel);
        Assert.Equal("Queue", row.Mode);
        List<string?> changes = [];
        row.PropertyChanged += (_, args) => changes.Add(args.PropertyName);
        workflow.EditDelivery(state, input, InputDelivery.Steer);
        row.Refresh();
        row.Refresh();
        Assert.Equal([nameof(row.Mode), nameof(row.AccessibleName)], changes);
        Assert.Equal(new string('x', 127) + "…", row.Preview);
        Assert.Equal(text, row.Prompt);
        Assert.Equal("Queue → Steer", row.Mode);
        Assert.Contains("Unsaved", row.AccessibleName, StringComparison.Ordinal);
        Assert.Contains("1 attached", row.AccessibleName, StringComparison.Ordinal);
        Assert.DoesNotContain(input.Id, row.CancelName, StringComparison.Ordinal);
        Assert.DoesNotContain(input.Id, row.ToString(), StringComparison.Ordinal);
        Assert.Equal(row.AccessibleName, row.ToString());
    }

    [Fact]
    public void UnsupportedInputsExposeNoIdentityAndHaveNoEditor()
    {
        QueuedInput input = new("private", "s", 123, InputDelivery.Unknown, null, [], false);
        QueuePresentation row = new(new("s", "/dir", "project"), input, 1);
        Assert.Equal("Unsupported input", row.Preview);
        Assert.Equal("Unsupported", row.Mode);
        Assert.False(row.Supported);
        Assert.DoesNotContain(input.Id, row.AccessibleName, StringComparison.Ordinal);
        Assert.False(row.CanCancel);
        QueuePresentation files = new(row.Owner, input with { Text = "", FileNames = ["test.txt"] }, 1);
        Assert.Equal("Attachments only", files.Prompt);
    }
}
