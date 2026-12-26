using OpenCodeDesktop.Core.Workspaces;

namespace OpenCodeDesktop.Core.Tests;

public sealed partial class LiveTaskWorkflowTests
{
    private static QueuedInput Pending(string id = "msg_1") => new(id, "s", 123, InputDelivery.Queue, "Review", ["file.txt"], true);

    [Fact]
    public async Task EditsSurviveNavigationAndRejectedWriteUntilTheAuthoritativeModeChanges()
    {
        using Api api = new();
        QueuedInput input = Pending();
        api.Snapshot = api.Snapshot with { Inbox = [input, Pending("msg_2")] };
        using LiveTaskWorkflow workflow = new(api, api);
        await workflow.OpenAsync(api.Session);
        SessionTaskState state = workflow.Find("s")!;
        Assert.False(state.CanSend);
        await workflow.SendAsync(state, "blocked");
        await workflow.SaveDeliveryAsync(state, input);
        workflow.EditDelivery(state, input, InputDelivery.Unknown);
        Assert.Null(state.EditedDelivery(input.Id));
        workflow.EditDelivery(state, input, InputDelivery.Steer);
        WorkspaceSession other = api.Session with { Id = "other" };
        api.OtherSnapshots.Add(other.Id, api.Snapshot with { Session = other, Inbox = [input with { SessionId = other.Id }] });
        await workflow.OpenAsync(other);
        Assert.Null(workflow.Find(other.Id)!.EditedDelivery(input.Id));
        await workflow.CancelInputAsync(workflow.Find(other.Id)!, input);
        await workflow.OpenAsync(api.Session);
        Assert.Equal(InputDelivery.Steer, state.EditedDelivery(input.Id));
        Assert.Empty(api.QueueWrites);
        api.OnQueueWrite = () => throw new WorkspaceException(WorkspaceFailure.Http, "Rejected");
        await workflow.SaveDeliveryAsync(state, input);
        Assert.Equal(("s", input.Id, (InputDelivery?)InputDelivery.Steer), Assert.Single(api.QueueWrites));
        Assert.Equal(InputDelivery.Steer, state.EditedDelivery(input.Id));
        Assert.Contains("still pending", state.QueueFeedback, StringComparison.Ordinal);
        api.OnQueueWrite = () =>
        {
            api.Snapshot = api.Snapshot with { Inbox = [input with { Delivery = InputDelivery.Steer }, Pending("msg_2")] };
            return Task.CompletedTask;
        };
        await workflow.SaveDeliveryAsync(state, input);
        Assert.Null(state.EditedDelivery(input.Id));
        Assert.Equal(InputDelivery.Steer, state.Inbox[0].Delivery);
        Assert.Null(state.QueueFeedback);
        await workflow.CancelInputAsync(state, input);
        Assert.Equal(2, api.QueueWrites.Count);
        Assert.Equal(0, api.Submissions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeliveryDuringWriteWinsOverNoOpOrConflict(bool cancel)
    {
        using Api api = new();
        QueuedInput input = Pending();
        api.Snapshot = api.Snapshot with { Inbox = [input] };
        using LiveTaskWorkflow workflow = new(api, api);
        await workflow.OpenAsync(api.Session);
        SessionTaskState state = workflow.Find("s")!;
        workflow.EditDelivery(state, input, InputDelivery.Steer);
        api.OnQueueWrite = () =>
        {
            api.Snapshot = api.Snapshot with { Inbox = [], Active = true };
            api.History = [new(input.Id, "user", "Review")];
            return cancel ? Task.CompletedTask : throw new WorkspaceException(WorkspaceFailure.Http, "Conflict");
        };
        await (cancel ? workflow.CancelInputAsync(state, input) : workflow.SaveDeliveryAsync(state, input));
        Assert.True(state.Active);
        Assert.Equal(input.Id, Assert.Single(state.Conversation).Id);
        Assert.Contains("delivered", state.QueueFeedback, StringComparison.Ordinal);
        Assert.Null(state.EditedDelivery(input.Id));
        Assert.Empty(state.Inbox);
        Assert.Single(api.QueueWrites);
    }

    [Fact]
    public async Task CancelRemovesOnlyOnePendingInputAndDoesNotInterruptOrRetryAfterLostResponse()
    {
        using Api api = new();
        QueuedInput first = Pending(), second = Pending("msg_2");
        api.Snapshot = api.Snapshot with { Active = true, Inbox = [first, second] };
        api.History = [new("prior", "user", "Existing history")];
        using LiveTaskWorkflow workflow = new(api, api);
        await workflow.OpenAsync(api.Session);
        SessionTaskState state = workflow.Find("s")!;
        api.OnQueueWrite = () =>
        {
            api.Snapshot = api.Snapshot with { Inbox = [second] };
            throw new IOException("Lost response");
        };
        await workflow.CancelInputAsync(state, first);
        await workflow.RefreshAsync(state);
        Assert.Equal(("s", first.Id, (InputDelivery?)null), Assert.Single(api.QueueWrites));
        Assert.Equal(second, Assert.Single(state.Inbox));
        Assert.Equal("prior", Assert.Single(state.History).Id);
        Assert.True(state.Active);
        Assert.Contains("no longer pending", state.QueueFeedback, StringComparison.Ordinal);
        Assert.Contains("unconfirmed", state.QueueFeedback, StringComparison.Ordinal);
        Assert.Equal(0, api.Submissions);
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("unsupported")]
    [InlineData("foreign")]
    [InlineData("replaced")]
    [InlineData("directory")]
    public async Task FreshPreflightBlocksStaleOrForeignQueueActions(string change)
    {
        using Api api = new();
        QueuedInput input = Pending();
        api.Snapshot = api.Snapshot with { Inbox = [input] };
        using LiveTaskWorkflow workflow = new(api, api);
        await workflow.OpenAsync(api.Session);
        SessionTaskState state = workflow.Find("s")!;
        workflow.EditDelivery(state, input, InputDelivery.Steer);
        api.Snapshot = change switch
        {
            "removed" => api.Snapshot with { Inbox = [] },
            "unsupported" => api.Snapshot with { Inbox = [input with { IsSupported = false }] },
            "foreign" => api.Snapshot with { Inbox = [input with { SessionId = "other" }] },
            "directory" => api.Snapshot with { Session = api.Session with { Directory = "other" } },
            _ => api.Snapshot with { Inbox = [input with { Created = 999 }] },
        };
        await workflow.SaveDeliveryAsync(state, input);
        await workflow.CancelInputAsync(state, input);
        if (change == "unsupported")
        {
            await workflow.CancelInputAsync(state, state.Inbox[0]);
            workflow.EditDelivery(state, state.Inbox[0], InputDelivery.Steer);
            Assert.Null(state.EditedDelivery(input.Id));
        }
        Assert.Equal(change is "foreign" or "directory", state.Stale);
        Assert.Empty(api.QueueWrites);
    }

    [Fact]
    public async Task DeliveryEventReconcilesAnOpenEditAndAnnouncesHistory()
    {
        using Api api = new();
        QueuedInput input = Pending();
        api.Snapshot = api.Snapshot with { Inbox = [input] };
        using LiveTaskWorkflow workflow = new(api, api);
        await workflow.OpenAsync(api.Session);
        SessionTaskState state = workflow.Find("s")!;
        workflow.EditDelivery(state, input, InputDelivery.Steer);
        TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        workflow.Changed += (_, _) =>
        {
            if (!state.Refreshing && state.Inbox.Count == 0)
            {
                changed.TrySetResult();
            }
        };
        api.Snapshot = api.Snapshot with { Inbox = [] };
        api.History = [new(input.Id, "user", "Review")];
        await api.Events.Writer.WriteAsync(new("delivered", "session.inbox.delivered", "s", input.Id, 0, null), TestContext.Current.CancellationToken);
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(3), TestContext.Current.CancellationToken);
        Assert.Contains("delivered while", state.QueueFeedback, StringComparison.Ordinal);
        Assert.Null(state.EditedDelivery(input.Id));
        Assert.Empty(api.QueueWrites);
    }

    [Fact]
    public async Task AcknowledgedCancellationReleasesOnlyTheMatchingAdmittedSubmission()
    {
        using Api api = new() { LoseAcknowledgement = true };
        using LiveTaskWorkflow workflow = new(api, api);
        await workflow.OpenAsync(api.Session);
        SessionTaskState state = workflow.Find("s")!;
        await workflow.SendAsync(state, "Review");
        QueuedInput input = Pending(state.Submission!.Id);
        Assert.True(state.DeliveryUncertain);
        Assert.False(state.CanSend);
        api.Snapshot = api.Snapshot with { Inbox = [input] };
        await workflow.RefreshAsync(state);
        Assert.False(state.DeliveryUncertain);
        Assert.False(state.CanSend);
        api.OnQueueWrite = () =>
        {
            api.Snapshot = api.Snapshot with { Inbox = [] };
            return Task.CompletedTask;
        };
        await workflow.CancelInputAsync(state, input);
        Assert.True(state.CanSend);
        Assert.Null(state.Submission);
        Assert.Empty(state.Conversation);
        Assert.Equal(1, api.Submissions);
    }

    [Fact]
    public async Task InspectingOrConfirmingCancellationLocatesDeliveryInEarlierHistory()
    {
        using Api api = new();
        QueuedInput input = Pending();
        api.Snapshot = api.Snapshot with { Inbox = [input] };
        api.History = [new("prior", "user", "Prior task")];
        using LiveTaskWorkflow workflow = new(api, api);
        await workflow.OpenAsync(api.Session);
        SessionTaskState state = workflow.Find("s")!;
        state.ReviewInput(input);
        api.Snapshot = api.Snapshot with { Inbox = [] };
        api.OlderHistory = [new(input.Id, "user", "Review")];
        await workflow.RefreshAsync(state);
        Assert.Contains("delivered", state.QueueFeedback, StringComparison.Ordinal);
        Assert.Contains(state.History, h => h.Id == input.Id);
        await workflow.CancelInputAsync(state, input);
        Assert.Empty(api.QueueWrites);
        state.DismissQueueFeedback();
        await workflow.RefreshAsync(state);
        Assert.Null(state.QueueFeedback);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LostUpdateResponseAndFailedRefreshRecoverWithoutReplayingTheWrite(bool applied)
    {
        using Api api = new();
        Scheduler scheduler = new();
        QueuedInput input = Pending();
        api.Snapshot = api.Snapshot with { Inbox = [input] };
        using LiveTaskWorkflow workflow = new(api, api, scheduler);
        await workflow.OpenAsync(api.Session);
        SessionTaskState state = workflow.Find("s")!;
        workflow.EditDelivery(state, input, InputDelivery.Steer);
        api.OnQueueWrite = () =>
        {
            api.ReadFailure = new WorkspaceException(WorkspaceFailure.Transport, "offline");
            if (applied)
            {
                api.Snapshot = api.Snapshot with { Inbox = [input with { Delivery = InputDelivery.Steer }] };
            }
            throw new IOException("Response lost");
        };
        await workflow.SaveDeliveryAsync(state, input);
        DelayRequest recovery = await scheduler.NextAsync();
        Assert.False(state.CanManageQueue);
        Assert.False(state.CanSend);
        Assert.Equal(InputDelivery.Steer, state.EditedDelivery(input.Id));
        await workflow.SaveDeliveryAsync(state, input);
        await workflow.CancelInputAsync(state, input);
        api.ReadFailure = null;
        recovery.Release.SetResult();
        await ObserveAsync(workflow, () => workflow.Recovery == WorkspaceRecovery.Current);
        Assert.Equal(applied ? InputDelivery.Steer : InputDelivery.Queue, Assert.Single(state.Inbox).Delivery);
        Assert.Equal(applied ? null : InputDelivery.Steer, state.EditedDelivery(input.Id));
        Assert.Contains("unconfirmed", state.QueueFeedback, StringComparison.Ordinal);
        Assert.True(state.CanManageQueue);
        Assert.Single(api.QueueWrites);
        Assert.Equal(0, api.Submissions);
    }

    [Fact]
    public async Task CancellationAfterReconnectDoesNotLeaveASyntheticUserMessage()
    {
        using Api api = new();
        using LiveTaskWorkflow first = new(api, api);
        await first.OpenAsync(api.Session);
        SessionTaskState original = first.Find("s")!;
        await first.SendAsync(original, "Review");
        QueuedInput input = Pending(original.Submission!.Id);
        api.Snapshot = api.Snapshot with { Inbox = [input] };
        await first.RefreshAsync(original);
        using Api next = new() { Snapshot = api.Snapshot };
        using LiveTaskWorkflow replacement = new(next, next);
        replacement.Restore(first.Sessions);
        first.Dispose();
        await replacement.OpenAsync(next.Session);
        SessionTaskState restored = replacement.Find("s")!;
        Assert.Empty(restored.History);
        Assert.Equal(input.Id, Assert.Single(restored.Conversation).Id);
        next.OnQueueWrite = () =>
        {
            next.Snapshot = next.Snapshot with { Inbox = [] };
            return Task.CompletedTask;
        };
        await replacement.CancelInputAsync(restored, input);
        Assert.Null(restored.QueueFeedback);
        Assert.Empty(restored.Conversation);
        Assert.True(restored.CanSend);
        Assert.Equal(0, next.Submissions);
    }

    [Fact]
    public async Task DisposingDuringPreflightCannotSendAnObsoleteMutation()
    {
        using Api api = new();
        QueuedInput input = Pending();
        api.Snapshot = api.Snapshot with { Inbox = [input] };
        using LiveTaskWorkflow workflow = new(api, api);
        await workflow.OpenAsync(api.Session);
        SessionTaskState state = workflow.Find("s")!;
        TaskCompletionSource<TaskSnapshot> held = new(TaskCreationOptions.RunContinuationsAsynchronously);
        api.HeldSnapshot = held;
        Task cancelling = workflow.CancelInputAsync(state, input);
        Assert.True(state.Busy);
        workflow.Dispose();
        held.SetResult(api.Snapshot);
        await cancelling;
        Assert.Empty(api.QueueWrites);
    }

    [Fact]
    public async Task ReplacementRetainsTheEditButCannotReplayOrReceiveAnObsoleteWrite()
    {
        using Api api = new();
        QueuedInput input = Pending();
        api.Snapshot = api.Snapshot with { Inbox = [input] };
        using LiveTaskWorkflow first = new(api, api);
        await first.OpenAsync(api.Session);
        SessionTaskState old = first.Find("s")!;
        first.EditDelivery(old, input, InputDelivery.Steer);
        TaskCompletionSource response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        api.OnQueueWrite = () => response.Task;
        Task saving = first.SaveDeliveryAsync(old, input);
        await first.CancelInputAsync(old, input);
        Assert.Single(api.QueueWrites);
        using Api next = new() { Snapshot = api.Snapshot };
        using LiveTaskWorkflow replacement = new(next, next);
        replacement.Restore(first.Sessions);
        first.Dispose();
        await replacement.OpenAsync(next.Session);
        await replacement.CancelInputAsync(old, input);
        response.SetResult();
        await saving;
        SessionTaskState restored = replacement.Find("s")!;
        Assert.Equal(InputDelivery.Steer, restored.EditedDelivery(input.Id));
        Assert.Equal(InputDelivery.Queue, Assert.Single(restored.Inbox).Delivery);
        Assert.Contains("unconfirmed", restored.QueueFeedback, StringComparison.Ordinal);
        Assert.Empty(next.QueueWrites);
    }
}
