namespace OpenCodeDesktop.Core.Workspaces;

internal sealed record QueueChange(QueuedInput Input, InputDelivery? Delivery, bool Acknowledged = false)
{
    // Successful actions are already visible in the queue or history. Keep a notice for unexpected results.
    internal string? Feedback(QueuedInput? current, bool delivered)
    {
        bool expected;
        string outcome;
        if (current is null)
        {
            // DELETE also acknowledges missing and already delivered IDs.
            expected = delivered ? Delivery == InputDelivery.Steer : Delivery is null;
            outcome = delivered ? "Input already delivered." : "Input no longer pending.";
        }
        else
        {
            expected = Delivery is { } mode && current.Matches(Input with { Delivery = mode });
            outcome = expected ? "Delivery mode updated."
                : current.Matches(Input) ? "Input still pending. Review delivery." : "Input changed. Review delivery.";
        }
        return !Acknowledged ? "Request unconfirmed. " + outcome : expected ? null : outcome;
    }
}

public sealed partial class SessionTaskState
{
    internal Dictionary<string, InputDelivery> QueueEdits { get; private init; } = new(StringComparer.Ordinal);
    private string? ReviewedInputId { get; set; }
    internal IEnumerable<string> ReviewedInputs => ReviewedInputId is { } id && !QueueEdits.ContainsKey(id)
        ? QueueEdits.Keys.Append(id) : QueueEdits.Keys;
    internal QueueChange? QueueChange { get; set; }
    internal string? CancelledSubmissionId { get; set; }
    internal bool WritingQueue { get; set; }
    public string? QueueFeedback { get; internal set; }
    public void DismissQueueFeedback()
    {
        if (!Busy && QueueChange is null)
        {
            QueueFeedback = null;
        }
    }
    public bool CanManageQueue => Hydrated && !Stale && !Loading && !Refreshing && !Busy && QueueChange is null && !NeedsHistoryCheck;

    public InputDelivery? EditedDelivery(string inputId) => QueueEdits.TryGetValue(inputId, out InputDelivery edit) ? edit : null;

    // An input can be delivered while the user is reading it, even before the first edit.
    public void ReviewInput(QueuedInput? input) => ReviewedInputId = input is not null && IsPending(input) ? input.Id : null;

    public bool IsPending(QueuedInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return input.SessionId == Id && input.Matches(Inbox.FirstOrDefault(i => i.Id == input.Id));
    }

    internal void ReconcileQueue(IReadOnlyList<QueuedInput> inputs, List<HistoryMessage> messages)
    {
        IReadOnlyList<QueuedInput> previous = Inbox;
        if (WritingQueue)
        {
            return;
        }
        // Keep an unchanged collection stable across frequent event-driven reads.
        if (previous.Count != inputs.Count || !previous.Zip(inputs).All(pair => pair.First.Matches(pair.Second)))
        {
            Inbox = inputs;
        }

        bool Delivered(string id) => messages.Any(m => m.Id == id && m.Kind == "user");
        foreach (string id in ReviewedInputs.ToArray())
        {
            QueuedInput? current = inputs.FirstOrDefault(i => i.Id == id);
            if (current is not null && current.Matches(previous.FirstOrDefault(i => i.Id == id)))
            {
                continue;
            }
            if (ReviewedInputId == id)
            {
                ReviewedInputId = null;
            }
            bool edited = QueueEdits.Remove(id);
            QueueFeedback = current is not null ? "Input changed. Review delivery."
                : !Delivered(id) ? "Input no longer queued."
                : edited ? "Input delivered while editing." : "Input already delivered.";
        }

        if (QueueChange is { } change)
        {
            string id = change.Input.Id;
            QueuedInput? current = inputs.FirstOrDefault(i => i.Id == id);
            QueueFeedback = change.Feedback(current, Delivered(id));
            if (change is { Delivery: null, Acknowledged: true } && current is null && Submission?.Id == id)
            {
                CancelledSubmissionId = id;
            }
            QueueChange = null;
        }
        if (CancelledSubmissionId is { } cancelled && Submission?.Id == cancelled &&
            !inputs.Any(i => i.Id == cancelled) && !Delivered(cancelled))
        {
            // The stable ID was admitted, then removed before delivery. It cannot produce a terminal turn.
            AdmittedSubmissionId = cancelled;
            Submission = null;
            DeliveryUncertain = false;
            Accepted = false;
        }
        CancelledSubmissionId = null;
    }
}

public sealed partial class LiveTaskWorkflow
{
    private bool CanChangeInput(SessionTaskState state, QueuedInput input) => !_disposed &&
        Recovery == WorkspaceRecovery.Current && ReferenceEquals(Find(state.Id), state) &&
        state.CanManageQueue && input.IsSupported && state.IsPending(input);

    public void EditDelivery(SessionTaskState state, QueuedInput input, InputDelivery delivery)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(input);
        if (!CanChangeInput(state, input) || state.Revert is not null || delivery is not (InputDelivery.Queue or InputDelivery.Steer))
        {
            return;
        }
        if (input.Delivery == delivery)
        {
            state.QueueEdits.Remove(input.Id);
        }
        else
        {
            state.QueueEdits[input.Id] = delivery;
        }
        state.QueueFeedback = null;
        Notify();
    }

    public Task SaveDeliveryAsync(SessionTaskState state, QueuedInput input)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(input);
        return state.Revert is null && state.EditedDelivery(input.Id) is { } delivery && delivery != input.Delivery
            ? ChangeInputAsync(state, input, delivery) : Task.CompletedTask;
    }

    public Task CancelInputAsync(SessionTaskState state, QueuedInput input)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(input);
        return ChangeInputAsync(state, input, null);
    }

    private async Task ChangeInputAsync(SessionTaskState state, QueuedInput input, InputDelivery? delivery)
    {
        if (!CanChangeInput(state, input))
        {
            return;
        }

        state.Busy = true;
        state.QueueFeedback = null;
        long revision = ++state.Revision;
        Notify();
        try
        {
            TaskSnapshot latest = await _api.TaskSnapshotAsync(state.Id, _lifetime.Token).ConfigureAwait(true);
            if (_disposed)
            {
                return;
            }
            if (state.Stale || state.Revision != revision || latest.Session.Id != state.Id ||
                latest.Session.ProjectId != state.ProjectId || latest.Session.Directory != state.Directory ||
                delivery.HasValue && latest.Session.Revert is not null || !input.Matches(latest.Inbox.SingleOrDefault(i => i.Id == input.Id)))
            {
                state.QueueFeedback = "Session changed. Review the queue.";
            }
            else
            {
                // Retain the intent across a connection switch for reconciliation only, never replay.
                QueueChange change = new(input, delivery);
                state.QueueChange = change;
                state.WritingQueue = true;
                if (delivery.HasValue)
                {
                    await _api.UpdateDeliveryAsync(state.Id, input.Id, delivery.Value, _lifetime.Token).ConfigureAwait(true);
                }
                else
                {
                    await _api.CancelInputAsync(state.Id, input.Id, _lifetime.Token).ConfigureAwait(true);
                }
                if (!_disposed)
                {
                    state.QueueChange = change with { Acknowledged = true };
                }
            }
        }
        catch (Exception)
        {
            state.QueueFeedback = state.QueueChange is null ? "Could not check this input. Nothing was sent. Refresh the queue."
                : "Request unconfirmed. Refresh to check delivery. No automatic retry.";
        }
        finally
        {
            state.WritingQueue = false;
            state.Busy = false;
            state.Revision++;
        }
        if (!_disposed)
        {
            await RefreshAsync(state, reconnect: false).ConfigureAwait(true);
            Notify();
        }
    }
}
