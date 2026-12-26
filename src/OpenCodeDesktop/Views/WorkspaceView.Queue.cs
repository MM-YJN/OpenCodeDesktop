using System;
using System.Collections.Generic;
using System.Linq;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using OpenCodeDesktop.Core.Workspaces;
using OpenCodeDesktop.Presentation;

namespace OpenCodeDesktop.Views;

public sealed partial class WorkspaceView
{
    private QueuePresentation? _editingInput;
    private IReadOnlyList<QueuedInput>? _renderedInbox;
    private QueuePresentation[] _queueRows = [];
    private (QueuePresentation Row, ContentDialog Dialog)? _cancelConfirmation;

    private bool OwnsQueue(QueuePresentation row) => CurrentTask == row.Owner && IsSessionVisible(row.Owner) &&
        _live?.Location?.ProjectId == row.Owner.ProjectId && row.Owner.IsPending(row.Input);

    private void UpdateQueueLayout(double height)
    {
        // Give requests a share of the space left above the queue and composer, even in a short window.
        bool waiting = PendingRequestsSection.Visibility == Visibility.Visible;
        bool compact = height < 600;
        PendingRequestsRow.Height = waiting && (compact || QueuePanel.Visibility == Visibility.Visible) ? new GridLength(3, GridUnitType.Star) : GridLength.Auto;
        PendingRequestsRow.MaxHeight = Math.Clamp(height * 0.36 + 40, 160, 360);
        QueueList.MaxHeight = !compact ? 136 : waiting ? 34 : 68;
        DraftBox.MinHeight = !compact ? 68 : waiting ? 36 : 48;
    }

    private void RenderQueue()
    {
        SessionTaskState? state = CurrentTask;
        string feedback = state?.QueueFeedback ?? "";
        Visibility visibility = state is { Inbox.Count: > 0 } || feedback.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (QueuePanel.Visibility != visibility)
        {
            QueuePanel.Visibility = visibility;
            UpdateComposerLayout(ComposerToolbar.ActualWidth);
        }
        UpdateQueueLayout(DetailsLayout.ActualHeight);
        QueueNotice.Visibility = feedback.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshQueue.IsEnabled = RefreshTask.IsEnabled;
        if (QueueFeedback.Text != feedback)
        {
            QueueFeedback.Text = feedback;
            ShellUi.Announce(QueueFeedback);
        }

        if (_editingInput is { } row && OwnsQueue(row))
        {
            bool enabled = row.Owner.CanManageQueue && row.Owner.Revert is null;
            if (QueueMode.IsEnabled != enabled)
            {
                QueueMode.IsEnabled = SaveQueue.IsEnabled = enabled;
                UpdateQueueGuidance(row);
            }
        }

        // A live delta or a refresh must not recycle a focused row when its displayed content is unchanged.
        if (_renderedInbox != state?.Inbox || (_queueRows.Length > 0 && _queueRows[0].Owner != state))
        {
            _renderedInbox = state?.Inbox;
            _queueRows = state?.Inbox.Select((input, index) => new QueuePresentation(state, input, index)).ToArray() ?? [];
            QueueList.ItemsSource = _queueRows;
        }
        else
        {
            foreach (QueuePresentation item in _queueRows)
            {
                item.Refresh();
            }
        }
    }

    private void EditQueue_Click(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: QueuePresentation row } button || !OwnsQueue(row))
        {
            return;
        }

        QueueText.Text = row.Prompt;
        QueueFiles.Visibility = row.HasFiles ? Visibility.Visible : Visibility.Collapsed;
        QueueFiles.Text = string.Join(", ", row.Input.FileNames);
        QueueActions.Visibility = row.Supported ? Visibility.Visible : Visibility.Collapsed;
        QueueMode.IsEnabled = SaveQueue.IsEnabled = row.Owner.CanManageQueue && row.Owner.Revert is null;
        QueueMode.SelectedIndex = (row.Owner.EditedDelivery(row.Input.Id) ?? row.Input.Delivery) == InputDelivery.Steer ? 1 : 0;
        _editingInput = row;
        row.Owner.ReviewInput(row.Input);
        UpdateQueueGuidance(row);
        QueueEditor.ShowAt(button);
    }

    private void QueueEditor_Opened(object? sender, object args)
    {
        if (_editingInput is { Supported: true } && QueueMode.IsEnabled)
        {
            QueueMode.Focus(FocusState.Programmatic);
        }
    }

    private void QueueEditor_Closed(object? sender, object args)
    {
        _editingInput?.Owner.ReviewInput(null);
        _editingInput = null;
        RenderQueue();
    }

    private void QueueMode_SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_editingInput is { } row && OwnsQueue(row) && QueueMode.SelectedIndex is 0 or 1)
        {
            _live?.Tasks?.EditDelivery(row.Owner, row.Input, QueueMode.SelectedIndex == 0 ? InputDelivery.Queue : InputDelivery.Steer);
            UpdateQueueGuidance(row);
        }
    }

    private void UpdateQueueGuidance(QueuePresentation row)
    {
        bool steer = row.Owner.EditedDelivery(row.Input.Id) == InputDelivery.Steer;
        SaveQueue.Content = steer ? "Steer now" : "Save";
        QueueGuidance.Text = !row.Supported ? "Unsupported input. Refresh to check again." :
            row.Owner.Revert is not null ? "Revert staged. Only cancellation is available." :
            steer ? "May start execution immediately." : "";
        QueueGuidance.Visibility = QueueGuidance.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ShellUi.Announce(QueueGuidance);
    }

    private async void SaveQueue_ClickAsync(object sender, RoutedEventArgs args)
    {
        if (_editingInput is not { } row || !OwnsQueue(row) || _live?.Tasks is not { } tasks)
        {
            return;
        }
        if (!row.Owner.EditedDelivery(row.Input.Id).HasValue)
        {
            QueueGuidance.Text = QueuePresentation.NoChange;
            QueueGuidance.Visibility = Visibility.Visible;
            QueueMode.Focus(FocusState.Programmatic);
            ShellUi.Announce(QueueGuidance);
            return;
        }

        QueueEditor.Hide();
        await tasks.SaveDeliveryAsync(row.Owner, row.Input).ConfigureAwait(true);
    }

    private async void CancelQueue_ClickAsync(object sender, RoutedEventArgs args)
    {
        if (_cancelConfirmation is not null || sender is not Button { DataContext: QueuePresentation row } ||
            !OwnsQueue(row) || _live?.Tasks is not { } tasks)
        {
            return;
        }

        ContentDialog dialog = WorkspaceTemplate<ContentDialog>("CancelQueuedInputDialogTemplate");
        dialog.XamlRoot = XamlRoot;
        ShellUi.Part<TextBlock>(dialog, "InputPreview").Text = row.Prompt;
        _cancelConfirmation = (row, dialog);
        row.Owner.ReviewInput(row.Input);
        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        finally
        {
            row.Owner.ReviewInput(null);
            _cancelConfirmation = null;
        }
        if (result == ContentDialogResult.Primary && OwnsQueue(row))
        {
            await tasks.CancelInputAsync(row.Owner, row.Input).ConfigureAwait(true);
        }
    }

    private void DismissQueue_Click(object sender, RoutedEventArgs args)
    {
        CurrentTask?.DismissQueueFeedback();
        RenderQueue();
        DraftBox.Focus(FocusState.Programmatic);
    }
}
