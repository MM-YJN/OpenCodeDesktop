using System;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using OpenCodeDesktop.Core.Workspaces;
using OpenCodeDesktop.Presentation;

namespace OpenCodeDesktop.Views;

public sealed partial class WorkspaceView
{
    private (SessionTaskState Owner, ContentDialog Dialog, Action Update)? _historyDialog;

    private void UpdateHistoryDialog()
    {
        if (_historyDialog is not { } open)
        {
            return;
        }
        if (open.Owner != CurrentTask || !IsSessionVisible(open.Owner))
        {
            open.Dialog.Hide();
        }
        else
        {
            open.Update();
        }
    }

    private void RenderHistoryActions(LiveWorkspace live)
    {
        SessionTaskState? state = CurrentTask;
        bool check = state is { NeedsHistoryCheck: true, HistoryBusy: false };
        bool staged = state?.Revert is not null;
        string? notice = state?.HistoryNotice;
        string? block = staged && !check && state is { Busy: false } ? live.HistoryBlock(state, true) : null;
        string text = notice ?? (check ? "Check the server history." : staged ? block ?? "Revert staged. Sending paused." : "");
        HistoryBanner.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ReviewStage.Visibility = staged || check ? Visibility.Visible : Visibility.Collapsed;
        ReviewStage.Content = check ? "Check history" : "Review revert";
        ReviewStage.IsEnabled = block is null && state is { Busy: false, Loading: false, Refreshing: false };
        DismissHistory.Visibility = notice is null || check ? Visibility.Collapsed : Visibility.Visible;
        if (HistoryStatus.Text != text)
        {
            HistoryStatus.Text = text;
            ShellUi.Announce(HistoryStatus);
        }
    }

    private async Task ShowHistoryAsync(string? selected)
    {
        if (_historyDialog is not null || _live is not { } live || CurrentTask is not { } state || !IsSessionVisible(state))
        {
            return;
        }
        if (state.Revert is not null || state.NeedsHistoryCheck)
        {
            await ReviewStageAsync(live, state).ConfigureAwait(true);
            return;
        }

        HistoryChoice[] choices = HistoryChoice.Choices(live.LoadedHistory);
        ContentDialog dialog = WorkspaceTemplate<ContentDialog>("HistoryDialogTemplate");
        dialog.XamlRoot = XamlRoot;
        ComboBox picker = ShellUi.Part<ComboBox>(dialog, "Boundary");
        picker.ItemsSource = choices.Select(choice => choice.Label).ToArray();
        picker.SelectedIndex = selected is null && choices.Length > 0 ? 0 : Array.FindIndex(choices, choice => choice.Message?.Id == selected);
        HistoryChoice? Choice() => picker.SelectedIndex >= 0 && picker.SelectedIndex < choices.Length ? choices[picker.SelectedIndex] : null;
        void Update() => UpdateBoundary(dialog, live, state, Choice());
        picker.SelectionChanged += (_, _) => Update();
        dialog.Opened += (_, _) => picker.Focus(FocusState.Programmatic);
        Update();
        _historyDialog = (state, dialog, Update);
        ContentDialogResult result;
        try
        {
            result = await dialog.ShowAsync();
        }
        finally
        {
            _historyDialog = null;
        }
        if (state != CurrentTask || !IsSessionVisible(state) || Choice() is not { } choice)
        {
            return;
        }
        if (result == ContentDialogResult.Primary)
        {
            await ForkFromBoundaryAsync(live, state, choice).ConfigureAwait(true);
        }
        else if (result == ContentDialogResult.Secondary && choice.Message is { Kind: "user" } target)
        {
            await live.PreviewRevertAsync(state, target.Id).ConfigureAwait(true);
            ShowPreview(state);
        }
    }

    private async Task ForkFromBoundaryAsync(LiveWorkspace live, SessionTaskState state, HistoryChoice choice)
    {
        await live.ForkSessionAsync(state, choice.Message?.Id).ConfigureAwait(true);
        RenderLive();
        if (CurrentTask is not { } current || !IsSessionVisible(current))
        {
            return;
        }
        if (current != state && live.Selected?.Fork?.SessionId == state.Id)
        {
            DraftBox.Focus(FocusState.Programmatic);
        }
        else if (current == state)
        {
            TaskMenuButton.Focus(FocusState.Programmatic);
        }
    }

    private static void UpdateBoundary(ContentDialog dialog, LiveWorkspace live, SessionTaskState state, HistoryChoice? choice)
    {
        HistoryMessage? message = choice?.Message;
        string? forkBlock = live.HistoryBlock(state, false);
        string revertBlock = HistoryChoice.RevertBlock(message, live.HistoryBlock(state, true));
        dialog.IsPrimaryButtonEnabled = forkBlock is null && choice is not null;
        dialog.IsSecondaryButtonEnabled = revertBlock.Length == 0 && state.Revert is null;
        ShellUi.Part<TextBlock>(dialog, "ForkEffect").Text = forkBlock ?? (choice is null ? "No supported history loaded." :
            message is null ? "Fork copies the conversation. Both sessions share the same files." :
            "Fork copies everything before this message. Both sessions share the same files.");
        ShellUi.Part<TextBlock>(dialog, "RevertEffect").Text = revertBlock.Length == 0
            ? "Review this turn and later turns in Changes." : revertBlock == forkBlock ? "" : revertBlock;
        ShellUi.Part<TextBlock>(dialog, "BoundaryId").Text = message?.Id ?? "";
    }

    private void ShowPreview(SessionTaskState state)
    {
        if (state != CurrentTask || !IsSessionVisible(state))
        {
            return;
        }
        RenderLive();
        if (state.Preview is null)
        {
            TaskMenuButton.Focus(FocusState.Programmatic);
            return;
        }
        DetailsLayout.IsPaneOpen = true;
        DetailsContent.ShowRevert();
    }

    private async Task ReviewStageAsync(LiveWorkspace live, SessionTaskState state)
    {
        if (state.NeedsHistoryCheck)
        {
            await live.CheckHistoryAsync(state).ConfigureAwait(true);
        }
        if (state.Revert is { } stage && live.HistoryBlock(state, true) is null)
        {
            await live.PreviewRevertAsync(state, stage.MessageId).ConfigureAwait(true);
            ShowPreview(state);
        }
    }

    private async void ReviewStage_ClickAsync(object sender, RoutedEventArgs args)
    {
        if (_live is { } live && CurrentTask is { } state)
        {
            await ReviewStageAsync(live, state).ConfigureAwait(true);
        }
    }

    private void DismissHistory_Click(object sender, RoutedEventArgs args)
    {
        CurrentTask?.DismissHistoryNotice();
        if (_live is { } live)
        {
            RenderHistoryActions(live);
        }
        TaskMenuButton.Focus(FocusState.Programmatic);
    }

    private async void RevertRequestedAsync(RevertPreview preview, RevertAction action)
    {
        SessionTaskState state = preview.Owner;
        if (_live is not { } live || CurrentTask != state || !IsSessionVisible(state) || state.Preview != preview)
        {
            return;
        }
        switch (action)
        {
            case RevertAction.Back:
                live.CloseRevertPreview(state);
                break;
            case RevertAction.Refresh:
                await live.PreviewRevertAsync(state, preview.Target.Id).ConfigureAwait(true);
                break;
            case RevertAction.StageHistory:
            case RevertAction.StageFiles:
                await live.StageRevertAsync(preview, action == RevertAction.StageFiles).ConfigureAwait(true);
                break;
            case RevertAction.Clear:
                await live.ClearRevertAsync(preview).ConfigureAwait(true);
                break;
            case RevertAction.Commit:
                if (!await ConfirmRevertAsync(preview).ConfigureAwait(true) || !IsSessionVisible(state))
                {
                    return;
                }
                await live.CommitRevertAsync(preview).ConfigureAwait(true);
                break;
        }
        if (state != CurrentTask || !IsSessionVisible(state))
        {
            return;
        }
        if (state.Preview is not null)
        {
            ShowPreview(state);
            return;
        }
        RenderLive();
        if (action == RevertAction.Back)
        {
            CloseDetailsButton.Focus(FocusState.Programmatic);
        }
        else
        {
            if (DetailsLayout.DisplayMode == SplitViewDisplayMode.Overlay)
            {
                DetailsLayout.IsPaneOpen = false;
            }
            if (ReviewStage.Visibility == Visibility.Visible && ReviewStage.IsEnabled)
            {
                ReviewStage.Focus(FocusState.Programmatic);
            }
            else
            {
                DraftBox.Focus(FocusState.Programmatic);
            }
        }
        if (live.Review.Current is { Loading: false, Result: null, Error: null })
        {
            await live.Review.LoadAsync(new(ReviewMode.Working)).ConfigureAwait(true);
        }
    }

    private async Task<bool> ConfirmRevertAsync(RevertPreview preview)
    {
        if (_historyDialog is not null)
        {
            return false;
        }
        ContentDialog dialog = WorkspaceTemplate<ContentDialog>("CommitRevertDialogTemplate");
        dialog.XamlRoot = XamlRoot;
        ShellUi.Part<TextBlock>(dialog, "CommitTarget").Text = HistoryChoice.Snippet(preview.Target);
        int count = preview.Affected.Count(m => m.Kind == "user");
        ShellUi.Part<TextBlock>(dialog, "CommitSummary").Text = $"Remove {count} " + (count == 1 ? "turn" : "turns") +
            " starting at " + preview.Target.Id + ". Files stay as they are.";
        void Update()
        {
            if (preview.Owner.Preview != preview)
            {
                dialog.Hide();
            }
            else
            {
                dialog.IsPrimaryButtonEnabled = _live?.HistoryBlock(preview.Owner, true) is null;
            }
        }
        _historyDialog = (preview.Owner, dialog, Update);
        try
        {
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally
        {
            _historyDialog = null;
        }
    }
}
