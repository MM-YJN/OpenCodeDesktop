using OpenCodeDesktop.Core.Connections;
using OpenCodeDesktop.Core.Workspaces;

namespace OpenCodeDesktop.Core.Tests;

public sealed partial class LiveTaskWorkflowTests
{
    private sealed class HistoryApi : Api, ISessionHistoryConnection, IChangeReviewConnection
    {
        public HistoryApi()
        {
            History = [new("end", "idle", ""), new("reply", "assistant", "Done") { ChangedFiles = ["file.txt"] },
                new("two", "user", "Second"), new("one", "user", "First"), new("agent", "agent-switched", ""), new("model", "model-switched", "")];
        }

        public List<string> Writes { get; } = [];
        public bool FilesMatch { get; set; } = true;
        public bool Partial { get; set; }
        public bool LoseResponse { get; set; }
        public bool LoseRead { get; set; }
        public bool WrongOwner { get; set; }
        public bool WrongSource { get; set; }
        public bool FailChildHistory { get; set; }
        public TaskCompletionSource? AwaitChild { get; set; }
        public ReviewComparison? Compared { get; private set; }
        private HistoryMessage[] _copy = [];
        private static readonly ReviewFile s_file = new("file.txt", "modified", 1, 1, "patch", false);

        public override Task<WorkspacePage<WorkspaceSession>> SessionsAsync(string directory, string? cursor, CancellationToken cancellationToken)
        {
            return Task.FromResult(new WorkspacePage<WorkspaceSession>([Snapshot.Session, .. OtherSnapshots.Values.Select(s => s.Session)], null));
        }

        public override Task<WorkspaceSession> SessionAsync(string id, CancellationToken cancellationToken)
        {
            return Task.FromResult(id == "s" ? Snapshot.Session : OtherSnapshots[id].Session);
        }

        public override Task<WorkspacePage<HistoryMessage>> HistoryAsync(string id, string? cursor, CancellationToken cancellationToken)
        {
            return id == "s" ? base.HistoryAsync(id, cursor, cancellationToken) :
                FailChildHistory ? throw new WorkspaceException(WorkspaceFailure.Transport, "offline") :
                Task.FromResult(new WorkspacePage<HistoryMessage>(_copy, null));
        }

        public async Task<WorkspaceSession> ForkAsync(string sessionId, string? before, CancellationToken cancellationToken)
        {
            Writes.Add("fork");
            WorkspaceSession child = new("child", WrongOwner ? "/other" : "/dir", "project", "Branch")
            {
                Fork = new(WrongSource ? "another" : sessionId, before is null ? "through" : "before", before ?? History[0].Id),
            };
            _copy = History.Reverse().TakeWhile(m => m.Id != before).Select(m => m with { Id = m.Id + "-new" }).Reverse().ToArray();
            OtherSnapshots.Add("child", Snapshot with { Session = child, Inbox = [] });
            if (AwaitChild is { } wait)
            {
                await wait.Task.WaitAsync(cancellationToken);
            }
            CheckResponse();
            return child;
        }

        private void CheckResponse()
        {
            if (LoseRead)
            {
                ReadFailure = new WorkspaceException(WorkspaceFailure.Transport, "lost");
            }
            if (LoseResponse)
            {
                throw new WorkspaceException(WorkspaceFailure.Timeout, "lost");
            }
        }

        public Task<SessionRevert> StageRevertAsync(string sessionId, string messageId, bool files, CancellationToken cancellationToken)
        {
            Writes.Add(files ? "files" : "history");
            SessionRevert stage = new(messageId, "snapshot", files ? [s_file] : [], true);
            Snapshot = Snapshot with { Session = Session with { Revert = stage } };
            CheckResponse();
            return Task.FromResult(stage);
        }

        public Task ClearRevertAsync(string sessionId, CancellationToken cancellationToken)
        {
            Writes.Add("clear");
            Snapshot = Snapshot with { Session = Session };
            History = [new("idle", "idle", ""), .. History];
            CheckResponse();
            return Task.CompletedTask;
        }

        public Task CommitRevertAsync(string sessionId, CancellationToken cancellationToken)
        {
            Writes.Add("commit");
            History = History.SkipWhile(m => m.Id != Snapshot.Session.Revert!.MessageId).Skip(1).ToArray();
            Snapshot = Snapshot with { Session = Session };
            CheckResponse();
            return Task.CompletedTask;
        }

        public Task<bool> MatchesWorkingFilesAsync(string directory, IReadOnlyList<ReviewFile> files, CancellationToken cancellationToken)
        {
            return Task.FromResult(FilesMatch);
        }

        public Task<ReviewResult> ReviewAsync(ProjectLocation location, string? sessionId, ReviewComparison comparison, CancellationToken cancellationToken)
        {
            Compared = comparison;
            return Task.FromResult(new ReviewResult("turns", [s_file], Partial));
        }
    }

    private sealed class HistoryFixture : IDisposable
    {
        public HistoryApi Api { get; } = new();
        public ServerConnections Connections { get; }
        public LiveWorkspace Live { get; }
        public ServerProfile Profile { get; }
        public SessionTaskState State => Live.Tasks!.Find("s")!;
        public HistoryFixture()
        {
            Connections = new(new Service(Api));
            Profile = Connections.Save(null, "Test", "http://127.0.0.1:4096")!;
            Live = new(Connections, new Scheduler());
        }

        public async Task OpenAsync()
        {
            await Connections.ConnectAsync(Profile.Id, "secret", TestContext.Current.CancellationToken);
            await Live.ConnectionTransition;
            await Live.OpenProjectAsync("/dir");
            await Live.SelectSessionAsync("s");
            Live.Draft = "keep this draft";
        }

        public void Dispose()
        {
            Live.Dispose();
            Connections.Dispose();
            Api.Dispose();
        }
    }

    [Theory]
    [InlineData(null, 6)]
    [InlineData("end", 5)]
    [InlineData("reply", 4)]
    [InlineData("two", 3)]
    [InlineData("agent", 1)]
    [InlineData("model", 0)]
    public async Task ForkLoadsOwnedChildAndKeepsSourceDraftAndQueue(string? before, int count)
    {
        using HistoryFixture fixture = new();
        fixture.Api.Snapshot = fixture.Api.Snapshot with { Inbox = [new("pending", "s", 1, InputDelivery.Queue, "input", [], true)] };
        await fixture.OpenAsync();
        LiveWorkspace live = fixture.Live;
        await live.ForkSessionAsync(fixture.State, before);
        Assert.Equal("child", live.SelectedSessionId);
        Assert.Equal(new SessionFork("s", before is null ? "through" : "before", before ?? "end"), live.Selected!.Fork);
        Assert.Equal(count, live.History.Count);
        Assert.All(live.History, m => Assert.EndsWith("-new", m.Id, StringComparison.Ordinal));
        Assert.Empty(live.Tasks!.Find("child")!.Inbox);
        Assert.Empty(live.Draft);
        await live.SelectSessionAsync("s");
        Assert.Equal("keep this draft", live.Draft);
        Assert.Single(fixture.State.Inbox);
        Assert.Equal(6, live.History.Count);
    }

    [Theory]
    [InlineData("ownership")]
    [InlineData("relationship")]
    [InlineData("load")]
    [InlineData("lost")]
    [InlineData("navigate")]
    [InlineData("files")]
    public async Task FailedOrLateForkDoesNotReplaceSelectionOrReplay(string failure)
    {
        using HistoryFixture fixture = new();
        await fixture.OpenAsync();
        HistoryApi api = fixture.Api;
        api.WrongOwner = failure == "ownership";
        api.WrongSource = failure == "relationship";
        api.FailChildHistory = failure == "load";
        api.LoseResponse = failure == "lost";
        if (failure is "navigate" or "files")
        {
            api.AwaitChild = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Task fork = fixture.Live.ForkSessionAsync(fixture.State, "two");
        if (api.AwaitChild is { } waiting)
        {
            if (failure == "files")
            {
                fixture.Live.LeaveConversation();
            }
            else
            {
                await fixture.Live.SelectSessionAsync(null);
            }
            waiting.SetResult();
        }
        await fork;
        Assert.Equal(failure == "navigate" ? null : "s", fixture.Live.SelectedSessionId);
        if (failure == "lost")
        {
            Assert.True(fixture.State.NeedsHistoryCheck);
            await fixture.Live.ForkSessionAsync(fixture.State, "two");
            await fixture.Live.CheckHistoryAsync(fixture.State);
            Assert.False(fixture.State.NeedsHistoryCheck);
        }
        Assert.Equal(["fork"], api.Writes);
    }

    [Fact]
    public async Task StageRequiresAnExactPreviewAndCommitRemovesEveryCachedCopyOfTheSuffix()
    {
        using HistoryFixture fixture = new();
        await fixture.OpenAsync();
        LiveWorkspace live = fixture.Live;
        SessionTaskState state = fixture.State;
        await live.PreviewRevertAsync(state, "reply");
        await live.ForkSessionAsync(state, "synthetic");
        Assert.Null(state.Preview);
        Assert.Empty(fixture.Api.Writes);
        await live.PreviewRevertAsync(state, "one");
        RevertPreview original = state.Preview!;
        Assert.Equal(new ReviewComparison(ReviewMode.Turns, From: "one", To: "two"), fixture.Api.Compared);
        Assert.Equal(["one", "two", "reply", "end"], original.Affected.Select(m => m.Id));
        Assert.True(original.CanRestoreFiles);
        await live.CommitRevertAsync(original);
        Assert.Empty(fixture.Api.Writes);
        await live.StageRevertAsync(original, true);
        Assert.False(state.CanSend);
        Assert.True(state.Preview!.CanFinalize);
        await live.StageRevertAsync(original, true);
        await live.ClearRevertAsync(state.Preview);
        Assert.True(state.CanSend);
        Assert.Equal(7, state.History.Count);
        await live.PreviewRevertAsync(state, "two");
        await live.StageRevertAsync(state.Preview!, false);
        Assert.Empty(state.Preview!.Files);
        await live.CommitRevertAsync(state.Preview);
        Assert.Equal(["files", "clear", "history", "commit"], fixture.Api.Writes);
        Assert.Equal(["model", "agent", "one"], live.History.Select(m => m.Id));
        Assert.Equal(live.History, state.Conversation);
        Assert.True(state.CanSend);
        Assert.Equal("keep this draft", live.Draft);
    }

    [Theory]
    [InlineData("queue")]
    [InlineData("active")]
    [InlineData("permission")]
    [InlineData("form")]
    [InlineData("archive")]
    [InlineData("owner")]
    [InlineData("removed")]
    [InlineData("different")]
    [InlineData("dirty")]
    [InlineData("partial")]
    public async Task RechecksBoundariesFilesAndLiveReadinessAfterPreview(string race)
    {
        using HistoryFixture fixture = new();
        await fixture.OpenAsync();
        LiveWorkspace live = fixture.Live;
        HistoryApi api = fixture.Api;
        await live.PreviewRevertAsync(fixture.State, "two");
        RevertPreview original = fixture.State.Preview!;
        api.Snapshot = race switch
        {
            "active" => api.Snapshot with { Active = true },
            "queue" => api.Snapshot with { Inbox = [new("queued", "s", 1, InputDelivery.Queue, "task", [], true)] },
            "permission" => api.Snapshot with { Permissions = [new("p", "s", "write", [], [])] },
            "form" => api.Snapshot with { Forms = [new("q", "s", "Question", [])] },
            "archive" => api.Snapshot with { Session = api.Session with { Archived = true } },
            "owner" => api.Snapshot with { Session = api.Session with { Directory = "/other" } },
            _ => api.Snapshot,
        };
        if (race == "removed")
        {
            api.History = api.History.Skip(3).ToArray();
        }
        if (race == "different")
        {
            api.History = [new("another", "user", "Another"), .. api.History];
        }
        api.FilesMatch = race != "dirty";
        api.Partial = race == "partial";
        await live.StageRevertAsync(original, true);
        Assert.Empty(api.Writes);
        Assert.NotSame(original, fixture.State.Preview);
        if (race is "dirty" or "partial")
        {
            Assert.False(fixture.State.Preview!.CanRestoreFiles);
            Assert.NotNull(fixture.State.Preview.FileWarning);
        }
        if (race is "queue" or "active" or "permission" or "form")
        {
            Assert.NotNull(live.HistoryBlock(fixture.State, true));
        }
    }

    [Fact]
    public async Task RecoversStagedStateAndBlocksImplicitCommitOrChangedFilesAfterReconnect()
    {
        using HistoryFixture fixture = new();
        await fixture.OpenAsync();
        HistoryApi api = fixture.Api;
        LiveWorkspace live = fixture.Live;
        SessionTaskState old = fixture.State;
        await live.PreviewRevertAsync(old, "two");
        await live.StageRevertAsync(old.Preview!, true);
        RevertPreview staged = old.Preview!;
        fixture.Connections.Disconnect();
        await fixture.OpenAsync();
        Assert.NotSame(old, fixture.State);
        Assert.False(fixture.State.CanSend);
        await live.CommitRevertAsync(staged);
        await live.PreviewRevertAsync(fixture.State, "two");
        api.FilesMatch = false;
        await live.ClearRevertAsync(fixture.State.Preview!);
        await live.PreviewRevertAsync(fixture.State, "two");
        Assert.False(fixture.State.Preview!.CanFinalize);
        await live.CommitRevertAsync(fixture.State.Preview);
        Assert.Equal(["files"], api.Writes);
    }

    [Fact]
    public async Task ExternalStageIsCheckedBeforeAnyPromptOrModelWrite()
    {
        using HistoryFixture fixture = new();
        await fixture.OpenAsync();
        HistoryApi api = fixture.Api;
        api.Snapshot = api.Snapshot with { Session = api.Session with { Revert = new("two", "external", [], true) } };
        await fixture.Live.SendTaskAsync();
        Assert.Empty(api.ModelSelections);
        Assert.Equal(0, api.Submissions);
        Assert.False(fixture.State.CanSend);
        Assert.Equal("keep this draft", fixture.Live.Draft);
    }

    [Fact]
    public async Task UnresolvedPromptDeliveryBlocksRevertEvenWhenTheServerLooksIdle()
    {
        using HistoryFixture fixture = new();
        await fixture.OpenAsync();
        fixture.Api.LoseAcknowledgement = true;
        await fixture.Live.SendTaskAsync();
        Assert.True(fixture.State.DeliveryUncertain);
        Assert.Contains("delivery", fixture.Live.HistoryBlock(fixture.State, true), StringComparison.Ordinal);
        await fixture.Live.PreviewRevertAsync(fixture.State, "two");
        Assert.Null(fixture.State.Preview);
        Assert.Empty(fixture.Api.Writes);
    }

    [Fact]
    public async Task OlderBoundaryIsReadAcrossPagesAndAnUnloadedBoundaryCannotBeUsed()
    {
        using HistoryFixture fixture = new();
        HistoryApi api = fixture.Api;
        api.OlderHistory = api.History.Skip(2).ToArray();
        api.History = api.History.Take(2).ToArray();
        await fixture.OpenAsync();
        LiveWorkspace live = fixture.Live;
        await live.PreviewRevertAsync(fixture.State, "two");
        Assert.Null(fixture.State.Preview);
        await live.LoadOlderHistoryAsync();
        await live.PreviewRevertAsync(fixture.State, "two");
        Assert.Equal(["two", "reply", "end"], fixture.State.Preview!.Affected.Select(m => m.Id));
        await live.StageRevertAsync(fixture.State.Preview!, false);
        Assert.True(fixture.State.Preview!.CanFinalize);
        Assert.Equal(["history"], api.Writes);
        await live.ClearRevertAsync(fixture.State.Preview!);
        Assert.Equal("Stage cleared. Conversation kept.", fixture.State.HistoryNotice);
        Assert.Contains(fixture.State.History, m => m.Id == "two");
        Assert.Equal(["history", "clear"], api.Writes);
    }

    [Fact]
    public async Task ExternalCommitInvalidatesPreviewCachedChangesAndRemovedHistory()
    {
        using HistoryFixture fixture = new();
        await fixture.OpenAsync();
        LiveWorkspace live = fixture.Live;
        SessionTaskState state = fixture.State;
        await live.PreviewRevertAsync(state, "two");
        await live.StageRevertAsync(state.Preview!, false);
        RevertPreview staged = state.Preview!;
        live.Review.Open(live.Location, state.Id);
        await live.Review.LoadAsync(new(ReviewMode.Turns, From: "two"));
        Assert.NotNull(live.Review.Current!.Result);
        fixture.Api.Snapshot = fixture.Api.Snapshot with { Session = fixture.Api.Session };
        fixture.Api.History = fixture.Api.History.Skip(3).ToArray();
        Task refreshed = ObserveAsync(live.Tasks!, () => state.Revert is null && !state.Refreshing && !state.Loading);
        fixture.Api.Events.Writer.TryWrite(new("commit", "session.revert.committed", state.Id, null, 0, null));
        await refreshed;
        Assert.Null(state.Preview);
        Assert.Null(live.Review.Current.Result);
        Assert.DoesNotContain(live.LoadedHistory, m => m.Id == "two");
        await live.CommitRevertAsync(staged);
        Assert.Equal(["history"], fixture.Api.Writes);
    }

    [Theory]
    [InlineData("queue")]
    [InlineData("stage")]
    [InlineData("dirty")]
    public async Task CommitRejectsChangesToAnAlreadyReviewedStage(string race)
    {
        using HistoryFixture fixture = new();
        await fixture.OpenAsync();
        LiveWorkspace live = fixture.Live;
        HistoryApi api = fixture.Api;
        await live.PreviewRevertAsync(fixture.State, "two");
        await live.StageRevertAsync(fixture.State.Preview!, true);
        RevertPreview staged = fixture.State.Preview!;
        if (race == "queue")
        {
            api.Snapshot = api.Snapshot with { Inbox = [Pending("added")] };
        }
        if (race == "dirty")
        {
            api.FilesMatch = false;
        }
        if (race == "stage")
        {
            api.Snapshot = api.Snapshot with { Session = api.Session with { Revert = staged.Stage! with { Snapshot = "different" } } };
        }
        await live.CommitRevertAsync(staged);
        await live.ClearRevertAsync(staged);
        Assert.Equal(["files"], api.Writes);
        Assert.NotNull(fixture.State.Revert);
        Assert.NotSame(staged, fixture.State.Preview);
        Assert.Contains(live.LoadedHistory, m => m.Id == "two");
    }

    [Fact]
    public async Task CommitWithLostAcknowledgementAndFailedReadStaysBlockedUntilReconciledAfterReconnect()
    {
        using HistoryFixture fixture = new();
        await fixture.OpenAsync();
        LiveWorkspace live = fixture.Live;
        await live.PreviewRevertAsync(fixture.State, "two");
        await live.StageRevertAsync(fixture.State.Preview!, false);
        RevertPreview previous = fixture.State.Preview!;
        fixture.Api.LoseRead = fixture.Api.LoseResponse = true;
        await live.CommitRevertAsync(previous);
        Assert.True(fixture.State.NeedsHistoryCheck);
        Assert.False(fixture.State.CanSend);
        fixture.Connections.Disconnect();
        fixture.Api.ReadFailure = null;
        await fixture.OpenAsync();
        Assert.True(fixture.State.NeedsHistoryCheck);
        await live.CommitRevertAsync(previous);
        await live.CheckHistoryAsync(fixture.State);
        Assert.False(fixture.State.NeedsHistoryCheck);
        Assert.Null(fixture.State.Revert);
        Assert.DoesNotContain(live.LoadedHistory, m => m.Id == "two");
        Assert.Equal(["history", "commit"], fixture.Api.Writes);
    }

    [Theory]
    [InlineData("stage")]
    [InlineData("clear")]
    [InlineData("commit")]
    public async Task LostHistoryResponseIsReconciledWithoutReplayOrSuccessClaim(string operation)
    {
        using HistoryFixture fixture = new();
        await fixture.OpenAsync();
        LiveWorkspace live = fixture.Live;
        SessionTaskState state = fixture.State;
        await live.PreviewRevertAsync(state, "two");
        fixture.Api.LoseResponse = operation == "stage";
        await live.StageRevertAsync(state.Preview!, false);
        fixture.Api.LoseResponse = true;
        if (operation == "clear")
        {
            await live.ClearRevertAsync(state.Preview!);
        }
        if (operation == "commit")
        {
            await live.CommitRevertAsync(state.Preview!);
        }
        Assert.Contains("refreshed", state.HistoryNotice, StringComparison.Ordinal);
        Assert.Equal(operation == "stage", state.Revert is not null);
        Assert.Equal(operation != "commit", live.LoadedHistory.Any(m => m.Id == "two"));
        int writes = fixture.Api.Writes.Count;
        await live.CheckHistoryAsync(state);
        Assert.Equal(writes, fixture.Api.Writes.Count);
    }
}
