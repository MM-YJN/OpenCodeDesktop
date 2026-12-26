namespace OpenCodeDesktop.Core.Workspaces;

public sealed record SessionFork(string SessionId, string Boundary, string MessageId);

public sealed record SessionRevert(string MessageId, string? Snapshot, IReadOnlyList<ReviewFile> Files, bool Supported)
{
    internal bool Matches(SessionRevert? other) => other is not null && MessageId == other.MessageId &&
        Snapshot == other.Snapshot && Supported == other.Supported && Files.SequenceEqual(other.Files);
}

public interface ISessionHistoryConnection
{
    Task<WorkspaceSession> ForkAsync(string sessionId, string? before, CancellationToken cancellationToken);
    Task<SessionRevert> StageRevertAsync(string sessionId, string messageId, bool files, CancellationToken cancellationToken);
    Task ClearRevertAsync(string sessionId, CancellationToken cancellationToken);
    Task CommitRevertAsync(string sessionId, CancellationToken cancellationToken);
    Task<bool> MatchesWorkingFilesAsync(string directory, IReadOnlyList<ReviewFile> files, CancellationToken cancellationToken);
}

public sealed class RevertPreview
{
    internal RevertPreview(SessionTaskState owner, HistoryMessage[] affected, string? previousId, SessionRevert? stage,
        IReadOnlyList<ReviewFile> files, string? fileWarning)
    {
        Owner = owner;
        Affected = affected;
        PreviousId = previousId;
        Stage = stage;
        Files = files;
        FileWarning = fileWarning;
    }

    public SessionTaskState Owner { get; }
    public IReadOnlyList<HistoryMessage> Affected { get; }
    public HistoryMessage Target => Affected[0];
    internal string? PreviousId { get; }
    public SessionRevert? Stage { get; }
    public IReadOnlyList<ReviewFile> Files { get; }
    public string? FileWarning { get; }
    public bool CanRestoreFiles => Stage is null && Files.Count > 0 && FileWarning is null;
    public bool CanFinalize => Stage is { Supported: true } && FileWarning is null;

    internal bool Matches(RevertPreview other) => Owner == other.Owner && PreviousId == other.PreviousId &&
        (Stage?.Matches(other.Stage) ?? other.Stage is null) && Files.SequenceEqual(other.Files) &&
        FileWarning == other.FileWarning && Affected.Select(m => (m.Id, m.Kind, m.Text)).SequenceEqual(other.Affected.Select(m => (m.Id, m.Kind, m.Text)));
}

internal enum HistoryOperation { Fork, Stage, Clear, Commit }
internal sealed record HistoryIntent(HistoryOperation Operation, string Target, string? PreviousId = null, string? ChildId = null);

public sealed partial class SessionTaskState
{
    public SessionRevert? Revert { get; internal set; }
    public RevertPreview? Preview { get; internal set; }
    public string? HistoryNotice { get; internal set; }
    public void DismissHistoryNotice()
    {
        if (!NeedsHistoryCheck && !Busy)
        {
            HistoryNotice = null;
        }
    }
    public bool NeedsHistoryCheck => HistoryIntent is not null || HistoryInvalidated;
    public bool HistoryBusy { get; internal set; }
    internal HistoryIntent? HistoryIntent { get; set; }
    internal bool HistoryInvalidated { get; set; }
    internal bool ReviewInvalidated { get; set; }
    internal bool HistoryReset { get; set; }
    internal bool ReplaceHistory { get; set; }

    internal void ApplyHistorySnapshot(WorkspaceSession session, List<HistoryMessage> newestFirst)
    {
        bool changedStage = !(Revert?.Matches(session.Revert) ?? session.Revert is null);
        ReviewInvalidated |= changedStage || HistoryInvalidated || ReplaceHistory;
        if (changedStage || Preview is { } preview && preview.Affected[^1].Id != newestFirst.FirstOrDefault()?.Id)
        {
            Preview = null;
        }
        // The service can discard the staged suffix on another client, including while disconnected.
        bool lostTail = History.Count > 0 && !newestFirst.Any(m => m.Id == History[^1].Id);
        if (ReplaceHistory || lostTail)
        {
            History = [];
            Text.Clear();
            Reasoning.Clear();
            Tools.Clear();
            HistoryReset = true;
            ReplaceHistory = false;
        }
        Revert = session.Revert;
        HistoryInvalidated = false;
    }
}
