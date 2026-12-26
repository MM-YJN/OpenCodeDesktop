namespace OpenCodeDesktop.Core.Workspaces;

public sealed partial class LiveWorkspace
{
    public Task PreviewRevertAsync(SessionTaskState state, string target)
    {
        if (HistoryBlock(state, true) is not null || (state.Revert is { } stage ? stage.MessageId != target :
            !LoadedHistory.Any(m => m.Id == target && m.Kind == "user")))
        {
            return Task.CompletedTask;
        }
        return RunHistoryAsync(state, async (request, token) =>
        {
            RevertPreview preview = await ReadPreviewAsync(request, target, token).ConfigureAwait(true);
            await ValidateHistoryAsync(request, true, token).ConfigureAwait(true);
            state.Preview = preview;
        });
    }

    public void CloseRevertPreview(SessionTaskState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (state.Busy || Tasks?.Find(SelectedSessionId) != state)
        {
            return;
        }
        state.Preview = null;
        Notify();
    }

    public Task StageRevertAsync(RevertPreview preview, bool files) => MutateRevertAsync(preview, HistoryOperation.Stage, files);
    public Task ClearRevertAsync(RevertPreview preview) => MutateRevertAsync(preview, HistoryOperation.Clear);
    public Task CommitRevertAsync(RevertPreview preview) => MutateRevertAsync(preview, HistoryOperation.Commit);

    private Task MutateRevertAsync(RevertPreview preview, HistoryOperation operation, bool files = false)
    {
        ArgumentNullException.ThrowIfNull(preview);
        SessionTaskState state = preview.Owner;
        if (state.Preview != preview || HistoryBlock(state, true) is not null ||
            (operation == HistoryOperation.Stage ? preview.Stage is not null || files && !preview.CanRestoreFiles : !preview.CanFinalize))
        {
            return Task.CompletedTask;
        }
        string target = preview.Target.Id;
        return RunHistoryAsync(state, async (request, token) =>
        {
            RevertPreview current = await ReadPreviewAsync(request, target, token).ConfigureAwait(true);
            await ValidateHistoryAsync(request, true, token).ConfigureAwait(true);
            if (state.Preview != preview)
            {
                throw HistoryChanged();
            }
            if (!current.Matches(preview))
            {
                state.Preview = current;
                state.HistoryNotice = "Preview changed. Review the updated result.";
                return;
            }

            state.HistoryIntent = new(operation, target, preview.PreviousId);
            SessionRevert? staged = null;
            switch (operation)
            {
                case HistoryOperation.Stage:
                    staged = await request.Api.StageRevertAsync(state.Id, target, files, token).ConfigureAwait(true);
                    break;
                case HistoryOperation.Clear:
                    await request.Api.ClearRevertAsync(state.Id, token).ConfigureAwait(true);
                    break;
                case HistoryOperation.Commit:
                    await request.Api.CommitRevertAsync(state.Id, token).ConfigureAwait(true);
                    break;
            }
            await ReconcileHistoryAsync(request).ConfigureAwait(true);
            if (staged is not null && ViewingHistory(request) && state.Revert is { } actual)
            {
                if (!actual.Matches(staged) || actual.MessageId != target ||
                    !actual.Files.Select(f => f.Path).ToHashSet(StringComparer.Ordinal).SetEquals(files ? preview.Files.Select(f => f.Path) : []))
                {
                    state.HistoryNotice = "Stage differs from the preview. Review the server result.";
                    return;
                }
                long revision = state.Revision;
                RevertPreview result = await ReadPreviewAsync(request, target, token).ConfigureAwait(true);
                if (ViewingHistory(request) && revision == state.Revision && !state.NeedsHistoryCheck)
                {
                    state.Preview = result;
                }
            }
        });
    }

    private static async Task<(HistoryMessage[] Affected, string? Previous)> ReadRangeAsync(HistoryRequest request, string target, CancellationToken token)
    {
        List<HistoryMessage> messages = [];
        HashSet<string> ids = new(StringComparer.Ordinal);
        HashSet<string> cursors = new(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            WorkspacePage<HistoryMessage> page = await request.Connection.HistoryAsync(request.State.Id, cursor, token).ConfigureAwait(true);
            foreach (HistoryMessage message in page.Data)
            {
                if (!ids.Add(message.Id))
                {
                    throw HistoryChanged();
                }
                if (messages.Count > 0 && messages[^1].Id == target)
                {
                    messages.Reverse();
                    return (messages.ToArray(), message.Id);
                }
                messages.Add(message);
            }
            if (messages.Count > 100000 || page.Data.Count == 0 && page.Next is not null)
            {
                throw HistoryChanged();
            }
            cursor = page.Next;
        } while (cursor is not null && cursors.Add(cursor));
        if (cursor is not null || messages.Count == 0 || messages[^1].Id != target)
        {
            throw HistoryChanged();
        }
        messages.Reverse();
        return (messages.ToArray(), null);
    }

    private static async Task<RevertPreview> ReadPreviewAsync(HistoryRequest request, string target, CancellationToken token)
    {
        SessionTaskState state = request.State;
        (HistoryMessage[] affected, string? previous) = await ReadRangeAsync(request, target, token).ConfigureAwait(true);
        SessionRevert? stage = state.Revert;
        if (affected[0].Kind != "user" || affected.Any(m => !m.IsComplete || m.Kind == "location-switched") ||
            stage is not null && stage.MessageId != target)
        {
            throw HistoryChanged();
        }

        const string Unverified = "File changes could not be verified. Only history can be staged.";
        const string Edited = "Files changed or cannot be verified. Check the working copy and refresh.";
        IReadOnlyList<ReviewFile> files = stage?.Files ?? [];
        string? warning = null;
        try
        {
            if (stage is null)
            {
                string last = affected.Last(m => m.Kind == "user").Id;
                if (request.Connection is not IChangeReviewConnection review)
                {
                    warning = Unverified;
                }
                else
                {
                    ReviewResult result = await review.ReviewAsync(request.Project.Location, state.Id,
                        new(ReviewMode.Turns, From: target, To: last == target ? null : last), token).ConfigureAwait(true);
                    files = result.Files;
                    var paths = affected.SelectMany(m => m.ChangedFiles).ToHashSet(StringComparer.Ordinal);
                    if (result.Limited || files.Any(f => f.Truncated) || paths.Count != files.Count || !paths.SetEquals(files.Select(f => f.Path)))
                    {
                        warning = Unverified;
                    }
                }
            }
            else if (!stage.Supported)
            {
                warning = "Unsupported stage. Review it on the server before continuing.";
            }

            if (warning is null && files.Count > 0 &&
                !await request.Api.MatchesWorkingFilesAsync(state.Directory, files, token).ConfigureAwait(true))
            {
                warning = Edited;
            }
        }
        catch (WorkspaceException)
        {
            warning = stage is null ? Unverified : Edited;
        }
        return new(state, affected, previous, stage, files, warning);
    }
}
