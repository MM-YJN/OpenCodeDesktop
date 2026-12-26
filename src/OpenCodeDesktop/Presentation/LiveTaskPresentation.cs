using OpenCodeDesktop.Core.Workspaces;

namespace OpenCodeDesktop.Presentation;

internal sealed record LiveTaskPresentation(string Status, string Error, string CatalogNotice, bool IsBusy, bool CanRefresh, bool CanSend, bool CanStop, bool CanSelect,
    string RecoveryStatus, bool ShowRecovery, bool CanRetryRecovery)
{
    internal static LiveTaskPresentation From(SessionTaskState? state, string? draft, string? attentionError, LiveTaskWorkflow? workflow = null, int attachments = 0) => new(
        state?.Status ?? "Choose a session to run a task.",
        state?.Error ?? attentionError ?? "",
        state is { Hydrated: true } && (state.Catalog.Models.Count == 0 || state.Catalog.Agents.Count == 0)
            ? "No usable model or primary agent is available. Enable a model and its provider access on the server, then refresh." : "",
        state is { Loading: true } or { Busy: true } || workflow?.Recovery == WorkspaceRecovery.Recovering,
        state is { Loading: false, Refreshing: false, Busy: false } && workflow?.Recovery is null or WorkspaceRecovery.Current or WorkspaceRecovery.RetryRequired,
        state?.CanSend == true && (!string.IsNullOrWhiteSpace(draft) || attachments > 0),
        state is { Active: true, Busy: false, Stale: false },
        state is { Busy: false, Active: false, Loading: false, Stale: false, Submission: null, Revert: null, NeedsHistoryCheck: false },
        workflow?.RecoveryStatus ?? "",
        workflow is { Recovery: not WorkspaceRecovery.Current },
        workflow?.CanRetryRecovery == true);
}
