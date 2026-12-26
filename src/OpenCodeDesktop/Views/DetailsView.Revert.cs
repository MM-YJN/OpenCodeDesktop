using System;
using System.Linq;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

using OpenCodeDesktop.Core.Workspaces;
using OpenCodeDesktop.Presentation;

namespace OpenCodeDesktop.Views;

internal enum RevertAction { Back, Refresh, StageHistory, StageFiles, Clear, Commit }

public sealed partial class DetailsView
{
    private RevertPreview? _preview;
    private bool _focusPreview;
    internal event Action<RevertPreview, RevertAction>? RevertRequested;

    internal void ShowRevert()
    {
        if (_owner is { } owner)
        {
            owner.ShowChanges = true;
        }
        _focusPreview = true;
        DetailsPivot.SelectedIndex = 1;
        FocusPreview();
    }

    private void Details_PivotItemLoaded(Pivot sender, PivotItemEventArgs args)
    {
        if (args.Item == ChangesItem && _focusPreview)
        {
            FocusPreview();
        }
    }

    private void FocusPreview()
    {
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_focusPreview && _preview is not null && DetailsPivot.SelectedIndex == 1 && RevertScroll.IsLoaded)
            {
                RevertScroll.ChangeView(null, 0, null, true);
                _focusPreview = !RefreshRevert.Focus(FocusState.Keyboard);
            }
        });
    }

    internal void RenderRevert(SessionTaskState? task, string? block)
    {
        // Keep the focused preview stable while the server publishes the new stage and its snapshots.
        RevertPreview? preview = task is { HistoryBusy: true } && task == _preview?.Owner ? _preview : task?.Preview;
        if (_preview != preview)
        {
            _preview = preview;
            RevertPanel.Visibility = preview is null ? Visibility.Collapsed : Visibility.Visible;
            ReviewContent.Visibility = preview is null ? Visibility.Visible : Visibility.Collapsed;
            if (preview is null)
            {
                _focusPreview = false;
                RevertTurns.Text = RevertPatch.Text = RevertBoundary.Text = "";
                RevertFiles.SelectedIndex = -1;
                RevertFiles.ItemsSource = Array.Empty<string>();
                return;
            }
            bool staged = preview.Stage is not null;
            RevertTitle.Text = staged ? "Revert staged" : "Review revert";
            RevertTurnCount.Text = "Turns to remove · " + preview.Affected.Count(m => m.Kind == "user");
            RevertTurns.Text = HistoryChoice.AffectedTurns(preview);
            RevertBoundary.Text = "From " + preview.Target.Id;
            RestoreFiles.IsChecked = false;
            RestoreFiles.Visibility = !staged && preview.Files.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            StageRevert.Visibility = staged ? Visibility.Collapsed : Visibility.Visible;
            CommitRevert.Visibility = ClearRevert.Visibility = staged ? Visibility.Visible : Visibility.Collapsed;
            UpdateRevertEffect();
            UpdateRevertFiles(preview);
        }
        if (preview is null)
        {
            return;
        }
        RevertWarning.Text = block ?? preview.FileWarning ?? preview.Owner.HistoryNotice ?? "";
        RevertWarning.Visibility = RevertWarning.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RevertBack.IsEnabled = !preview.Owner.Busy;
        RefreshRevert.IsEnabled = block is null;
        RestoreFiles.IsEnabled = block is null && preview.CanRestoreFiles;
        StageRevert.IsEnabled = block is null && preview.Stage is null;
        ClearRevert.IsEnabled = CommitRevert.IsEnabled = block is null && preview.CanFinalize;
    }

    private void UpdateRevertFiles(RevertPreview preview)
    {
        int count = preview.Files.Count;
        RevertFileCount.Text = (preview.Stage is not null, count) switch
        {
            (true, 0) => "No files restored",
            (false, 0) => "No recorded file changes",
            (true, _) => "Applied changes · " + count,
            _ => "Recorded changes · " + count,
        };
        RevertFiles.Visibility = RevertPatch.Visibility = count == 0 ? Visibility.Collapsed : Visibility.Visible;
        RevertFiles.SelectedIndex = -1;
        RevertFiles.ItemsSource = preview.Files.Select(file => $"{file.Path}  +{file.Additions} −{file.Deletions}").ToArray();
        RevertFiles.SelectedIndex = count == 0 ? -1 : 0;
        ShowRevertPatch();
    }

    private void UpdateRevertEffect()
    {
        if (_preview is not { } preview)
        {
            return;
        }
        bool files = RestoreFiles.IsChecked == true;
        RevertEffect.Text = preview.Stage is null ? HistoryChoice.StageEffect(files) : HistoryChoice.CommitEffect(preview.Files.Count > 0);
        StageRevert.Content = files ? "Stage and restore files" : "Stage history only";
    }

    private void ShowRevertPatch()
    {
        int index = RevertFiles.SelectedIndex;
        RevertPatch.Text = _preview is { } preview && index >= 0 && index < preview.Files.Count
            ? preview.Files[index].Patch : "";
    }

    private void RequestRevert(RevertAction action)
    {
        if (_preview is { } preview)
        {
            RevertRequested?.Invoke(preview, action);
        }
    }

    private void RestoreFiles_Changed(object sender, RoutedEventArgs args) => UpdateRevertEffect();
    private void RevertFiles_SelectionChanged(object sender, SelectionChangedEventArgs args) => ShowRevertPatch();
    private void RevertBack_Click(object sender, RoutedEventArgs args) => RequestRevert(RevertAction.Back);
    private void RefreshRevert_Click(object sender, RoutedEventArgs args) => RequestRevert(RevertAction.Refresh);
    private void StageRevert_Click(object sender, RoutedEventArgs args) => RequestRevert(RestoreFiles.IsChecked == true ? RevertAction.StageFiles : RevertAction.StageHistory);
    private void ClearRevert_Click(object sender, RoutedEventArgs args) => RequestRevert(RevertAction.Clear);
    private void CommitRevert_Click(object sender, RoutedEventArgs args) => RequestRevert(RevertAction.Commit);
}
