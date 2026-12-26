namespace OpenCodeDesktop.Core.Workspaces;

public sealed partial class LiveWorkspace
{
    private long _historyNavigation;

    // Files and closing the last tab leave the selected session cached. Late reads may update it, but must not reopen it.
    public void LeaveConversation() => _historyNavigation++;

    public IReadOnlyList<HistoryMessage> LoadedHistory
    {
        get
        {
            if (!HistoryLoaded || Tasks?.Find(SelectedSessionId) is not { } state)
            {
                return [];
            }
            var live = state.History.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
            return History.Where(m => !live.Contains(m.Id)).Concat(state.History).ToArray();
        }
    }

    public static bool IsForkBoundary(HistoryMessage message)
    {
        return message is { IsComplete: true, Kind: "user" or "assistant" or "idle" or "model-switched" or "agent-switched" };
    }

    public string? HistoryBlock(SessionTaskState state, bool revert)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (_connections.Context is not ISessionHistoryConnection || Tasks?.Find(SelectedSessionId) != state ||
            !HistoryLoaded || Location?.Directory != state.Directory || Location.ProjectId != state.ProjectId)
        {
            return "Open the original session and refresh its history.";
        }
        if (Selected?.Archived != false)
        {
            return "Restore this session from the archive first.";
        }
        if (state.NeedsHistoryCheck)
        {
            return "Check the previous request before continuing.";
        }
        if (!state.Hydrated || state.Stale || Tasks.Recovery != WorkspaceRecovery.Current)
        {
            return "Reconnect and refresh this session first.";
        }
        if (IsLoading || state.Loading || state.Refreshing || state.Busy || _project!.OrganizationBusy)
        {
            return "Wait for the current request to finish.";
        }
        return TaskBlock(state, revert);
    }

    private static string? TaskBlock(SessionTaskState state, bool revert)
    {
        if (state.Permissions.Count + state.Forms.Count > 0)
        {
            return "Resolve pending requests first.";
        }
        if (state.Active || state.Stopping)
        {
            return "Wait for the task to finish.";
        }
        if (revert && state.Inbox.Count > 0)
        {
            return "Resolve queued inputs before reverting.";
        }
        if (state.DeliveryUncertain || state.QueueChange is not null || state.Submission is not null && !state.Inbox.Any(i => i.Id == state.Submission.Id))
        {
            return "Refresh to confirm delivery first.";
        }
        if (!revert && state.Revert is not null)
        {
            return "Finish the staged revert first.";
        }
        return null;
    }

    public Task ForkSessionAsync(SessionTaskState state, string? before)
    {
        if (HistoryBlock(state, false) is not null)
        {
            return Task.CompletedTask;
        }
        IReadOnlyList<HistoryMessage> history = LoadedHistory;
        HistoryMessage? boundary = before is null && history.Count > 0 ? history[^1] : history.FirstOrDefault(m => m.Id == before);
        if (boundary is null || !IsForkBoundary(boundary))
        {
            return Task.CompletedTask;
        }
        SessionFork fork = new(state.Id, before is null ? "through" : "before", boundary.Id);
        return RunHistoryAsync(state, async (request, token) =>
        {
            (HistoryMessage[] range, _) = await ReadRangeAsync(request, fork.MessageId, token).ConfigureAwait(true);
            if (!IsForkBoundary(range[0]) || range[0].Kind != boundary.Kind || range[0].Text != boundary.Text ||
                (before is null && range.Length != 1))
            {
                throw HistoryChanged();
            }
            await ValidateHistoryAsync(request, false, token).ConfigureAwait(true);
            state.HistoryIntent = new(HistoryOperation.Fork, boundary.Id);
            WorkspaceSession created = await request.Api.ForkAsync(state.Id, before, token).ConfigureAwait(true);
            ValidateChild(request, created, fork);
            state.HistoryIntent = state.HistoryIntent with { ChildId = created.Id };
            WorkspaceSession child = await request.Connection.SessionAsync(created.Id, token).ConfigureAwait(true);
            ValidateSessionIdentity(request.Project, created.Id, child);
            ValidateChild(request, child, fork);
            if (!OwnsHistory(request))
            {
                return;
            }

            await request.Tasks.OpenAsync(child).ConfigureAwait(true);
            if (request.Tasks.Find(child.Id) is not { Hydrated: true, Stale: false, Loading: false, Refreshing: false } copy ||
                copy.Directory != state.Directory || copy.ProjectId != state.ProjectId)
            {
                throw HistoryChanged();
            }
            await ReconcileHistoryAsync(request).ConfigureAwait(true);
            if (!ViewingHistory(request) || state.HistoryIntent is not null)
            {
                return;
            }

            UserNavigation?.Invoke(this, EventArgs.Empty);
            CancelLoad();
            Project project = request.Project;
            if (Matches(project.Filter, child) && !project.Sessions.Any(s => s.Id == child.Id))
            {
                project.Sessions.Insert(0, child);
            }
            project.Selection = child;
            project.SelectedId = project.ConfirmedId = child.Id;
            project.HistoryCursor = copy.HistoryCursor;
            project.HistoryCursors.Clear();
            History = copy.History;
            HistoryLoaded = true;
            Error = null;
            _retry = null;
            Status = "Ready";
            NavigationChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private static void ValidateChild(HistoryRequest request, WorkspaceSession child, SessionFork fork)
    {
        ValidateSessions(request.Project.Location, [child]);
        if (child.Fork != fork || child.Id == request.State.Id || child.Archived || child.Revert is not null)
        {
            throw Ownership();
        }
    }

    private sealed record HistoryRequest(Project Project, SessionTaskState State, LiveTaskWorkflow Tasks, IWorkspaceConnection Connection,
        ISessionHistoryConnection Api, long Navigation, long Revision);

    private bool OwnsHistory(HistoryRequest request) => !_disposed && _connections.Context == request.Connection &&
        Tasks == request.Tasks && _backend?.Projects.GetValueOrDefault(request.State.Directory) == request.Project && request.Project.Listed;

    private bool ViewingHistory(HistoryRequest request) => OwnsHistory(request) && _historyNavigation == request.Navigation &&
        _project == request.Project && SelectedSessionId == request.State.Id;

    private static WorkspaceException HistoryChanged() => new(WorkspaceFailure.Protocol, "History changed. Refresh and review again.");

    private async Task ValidateHistoryAsync(HistoryRequest request, bool revert, CancellationToken token)
    {
        SessionTaskState state = request.State;
        TaskSnapshot snapshot = await ((ITaskConnection)request.Connection).TaskSnapshotAsync(state.Id, token).ConfigureAwait(true);
        ValidateSessionIdentity(request.Project, state.Id, snapshot.Session);
        if (!ViewingHistory(request) || state.Revision != request.Revision || state.Stale || state.Loading || state.Refreshing ||
            state.NeedsHistoryCheck || state.Active || snapshot.Session.Archived || snapshot.Active || snapshot.Permissions.Count > 0 ||
            snapshot.Forms.Any(f => f.State == "pending") || revert && snapshot.Inbox.Count > 0 ||
            !(state.Revert?.Matches(snapshot.Session.Revert) ?? snapshot.Session.Revert is null))
        {
            throw HistoryChanged();
        }
    }

    public Task CheckHistoryAsync(SessionTaskState state)
    {
        return RunHistoryAsync(state, (request, _) => ReconcileHistoryAsync(request, explicitCheck: true));
    }

    private async Task RunHistoryAsync(SessionTaskState state, Func<HistoryRequest, CancellationToken, Task> action)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (_project is not { } project || Tasks is not { } tasks || tasks.Find(SelectedSessionId) != state ||
            _connections.Context is not ISessionHistoryConnection api || state.Busy || state.Loading || state.Refreshing)
        {
            return;
        }
        HistoryRequest request = new(project, state, tasks, _connections.Context, api, _historyNavigation, state.Revision);
        state.HistoryBusy = state.Busy = true;
        state.HistoryNotice = null;
        Notify();
        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(45));
            await action(request, timeout.Token).ConfigureAwait(true);
        }
        catch (Exception)
        {
            if (!OwnsHistory(request))
            {
                return;
            }
            state.Preview = null;
            state.HistoryNotice = state.HistoryIntent is null ? "Could not verify history. Review the latest state." : "Request unconfirmed. Checking server…";
            try
            {
                await ReconcileHistoryAsync(request, failed: true).ConfigureAwait(true);
            }
            catch (Exception)
            {
                state.HistoryInvalidated = true;
                state.HistoryNotice = "Could not verify server state. Check again before continuing.";
            }
        }
        finally
        {
            state.HistoryBusy = state.Busy = false;
            if (OwnsHistory(request))
            {
                Notify();
                if (state.HistoryInvalidated && !state.Stale && state.HistoryIntent is null)
                {
                    await tasks.RefreshAsync(state, reconnect: false).ConfigureAwait(true);
                }
            }
        }
    }

    // Reads only. Neither a timeout nor an ambiguous acknowledgement is permission to replay a write.
    private async Task ReconcileHistoryAsync(HistoryRequest request, bool failed = false, bool explicitCheck = false)
    {
        if (!OwnsHistory(request))
        {
            return;
        }
        SessionTaskState state = request.State;
        HistoryIntent? intent = state.HistoryIntent;
        state.ReplaceHistory |= intent?.Operation == HistoryOperation.Commit;
        await request.Tasks.RefreshAsync(state).ConfigureAwait(true);
        if (!OwnsHistory(request))
        {
            return;
        }
        if (state.Stale || state.Loading || state.Refreshing)
        {
            throw HistoryChanged();
        }
        await RefreshProjectSessionsAsync(state.Directory).ConfigureAwait(true);
        if (!OwnsHistory(request))
        {
            return;
        }
        if (request.Project.SessionsError is not null || state.HistoryInvalidated)
        {
            throw HistoryChanged();
        }
        if (intent is null)
        {
            return;
        }

        if (intent.Operation == HistoryOperation.Fork)
        {
            // Without a returned ID, even a matching entry could be a different client's fork.
            if (failed && intent.ChildId is null && !explicitCheck)
            {
                state.HistoryNotice = "Fork unconfirmed. Inspect the refreshed sessions, then check again.";
                return;
            }
            state.HistoryNotice = failed || explicitCheck ? "Check the session list for the fork before creating another." : null;
        }
        else
        {
            state.Preview = null;
            state.HistoryNotice = !MatchesResult(state, intent) ? "The server result differs. Review the current history." :
                failed || explicitCheck ? "Server state refreshed. Check the result before continuing." :
                intent.Operation == HistoryOperation.Clear ? "Stage cleared. Conversation kept." :
                intent.Operation == HistoryOperation.Commit ? "Revert committed. History refreshed." : null;
        }
        state.HistoryIntent = null;
    }

    private static bool MatchesResult(SessionTaskState state, HistoryIntent intent) => intent.Operation switch
    {
        HistoryOperation.Stage => state.Revert?.MessageId == intent.Target,
        HistoryOperation.Clear => state.Revert is null && state.History.Any(m => m.Id == intent.Target),
        HistoryOperation.Commit => state.Revert is null && (state.History.Count == 0 ? null : state.History[^1].Id) == intent.PreviousId &&
            !state.History.Any(m => m.Id == intent.Target),
        _ => false,
    };
}
