using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;

using OpenCodeDesktop.Core.Workspaces;
using OpenCodeDesktop.Presentation;

namespace OpenCodeDesktop.Views;

public sealed partial class WorkspaceView
{
    private LiveWorkspace? _live;
    private bool _renderQueued;
    private string _composerProjection = "";

    internal void Bind(LiveWorkspace workspace)
    {
        _live = workspace;
        FilesContent.Bind(workspace.Files);
        FilesContent.AddToPrompt = AddFileToPromptAsync;
        DetailsContent.Bind(workspace.Review);
        DetailsContent.RevertRequested += RevertRequestedAsync;
        DetailsContent.PreviewRequested += ReviewPreviewRequestedAsync;
        workspace.Changed += LiveChanged;
        workspace.SessionMetadataReconciled += SessionMetadataReconciled;
        workspace.UserNavigation += ProjectSessionNavigationRequested;
        workspace.UserNavigation += TreeNavigationRequested;
        _treeConnectionKey = null;
        _treeActiveKey = null;
        _treeRevealPending = true;
        _expandedProjects.Clear();
        ClearProjectTree();
        LiveChanged(this, EventArgs.Empty);
    }

    internal void Unbind()
    {
        _live?.Changed -= LiveChanged;
        _live?.SessionMetadataReconciled -= SessionMetadataReconciled;
        _live?.UserNavigation -= ProjectSessionNavigationRequested;
        FilesContent.Unbind();
        DetailsContent.PreviewRequested -= ReviewPreviewRequestedAsync;
        DetailsContent.RevertRequested -= RevertRequestedAsync;
        DetailsContent.Unbind();
        _live?.UserNavigation -= TreeNavigationRequested;
        _live = null;
        ClearProjectTree();
    }

    private void LiveChanged(object? sender, EventArgs args)
    {
        if (_renderQueued)
        {
            return;
        }

        _renderQueued = true;
        if (!DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            _renderQueued = false;
            RenderLive();
        }))
        {
            _renderQueued = false;
        }
    }

    private void RenderLive()
    {
        if (_live is not { } live || ProjectTree is null)
        {
            return;
        }

        var presentation = LiveWorkspacePresentation.From(live);
        ProjectWorkspaceTabs(live);
        UpdateHistoryDialog();
        if (_editingInput is { } editing && !OwnsQueue(editing))
        {
            QueueEditor.Hide();
        }
        if (_cancelConfirmation is { } confirmation && !OwnsQueue(confirmation.Row))
        {
            confirmation.Dialog.Hide();
        }
        OpenProjectState(live);
        SessionTitle.Text = presentation.Title;
        SessionPath.Text = presentation.Path.Replace("\n", " · ", StringComparison.Ordinal);
        ShellUi.Tooltip(SessionTitle, presentation.Title);
        ShellUi.Tooltip(SessionPath, presentation.Path);
        AutomationProperties.SetName(ConversationScroll, "Conversation history for " + presentation.Title);
        RenderLiveProjects(live);
        if (_tabs.Active is { IsFiles: false } active && !_tabNavigation &&
            active.Directory == live.Location?.Directory && active.SessionId == live.SelectedSessionId)
        {
            RenderLiveHistory(live, presentation);
            RenderLiveComposer(live, presentation.DraftOwner);
            RenderTaskControls();
            RenderHistoryActions(live);
            RenderQueue();
            live.Review.Open(live.Location, live.SelectedSessionId);
            IReadOnlyList<HistoryMessage> reviewHistory = CurrentTask is { Hydrated: true } task
                ? live.History.Where(item => !task.Conversation.Any(message => message.Id == item.Id)).Concat(task.Conversation).ToArray()
                : live.History;
            DetailsContent.UpdateReview(reviewHistory);
            DetailsContent.RenderRevert(CurrentTask, CurrentTask is { } current ? live.HistoryBlock(current, true) : null);
            DetailsContent.Update(DetailsPresentationFactory.From(live, CurrentTask));
        }
        UpdateConversationLoading(live);
        TerminalToggle.IsEnabled = false;
    }

    /// <summary>Conversation-scoped loads present a bar above the conversation area, not on the project list; suppressed while the "Loading conversation" state panel already fills the conversation.</summary>
    private void UpdateConversationLoading(LiveWorkspace live)
    {
        WorkspaceLoadPresentation load = LiveWorkspacePresentation.Load(live);
        bool visible = load.Placement == WorkspaceLoadKind.Conversation &&
            DetailsLayout.Visibility == Visibility.Visible && !_loadingStatePanelShown;
        ConversationLoading.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (visible)
        {
            AutomationProperties.SetName(ConversationLoading, load.Label.Length > 0 ? load.Label : "Loading conversation");
        }
    }

    private async void ReviewPreviewRequestedAsync(object? sender, string path)
    {
        if (_live?.Location is { } location)
        {
            await OpenProjectFilesAsync(location, path).ConfigureAwait(true);
        }
    }

    private void OpenProjectState(LiveWorkspace live)
    {
        bool connected = live.IsConnected;
        AddProjectButton.IsEnabled = connected && !live.IsLoading;
        ProjectsCount.Text = live.Projects.Count == 0 ? "" : "· " + live.Projects.Count;
        // The sidebar indicator covers project-list loads only; conversation loads present above the conversation area.
        bool loading = LiveWorkspacePresentation.Load(live).Placement == WorkspaceLoadKind.ProjectList;
        WorkspaceLoading.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceStatus.Text = live.Status;
        WorkspaceStatus.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        bool error = live.Error is not null;
        WorkspaceError.Text = live.Error ?? "";
        WorkspaceErrorBanner.Visibility = error ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceRetry.Visibility = live.CanRetry ? Visibility.Visible : Visibility.Collapsed;
        WorkspaceRetry.IsEnabled = live.CanRetry;
        if (error)
        {
            ShellUi.Announce(WorkspaceError);
        }
    }

    private void RenderLiveComposer(LiveWorkspace live, string owner)
    {
        ComposerScroll.Visibility = live.Location is null ? Visibility.Collapsed : Visibility.Visible;
        if (live.Location is null)
        {
            return;
        }

        if (!Equals(Composer.Tag, owner) || DraftBox.Text != live.Draft)
        {
            Composer.Tag = owner;
            DraftBox.Text = live.Draft;
        }

        ComposerPresentation composer = ShellPresentation.Composer(live, CurrentTask, DraftBox.Text);
        string projection = composer.IsAvailable + "|" + composer.CanSend + "|" + composer.CanStop + "|" + composer.IsBusy + "|" +
            composer.Hint + "|" + composer.DeliveryLabel + "|" + composer.AttentionLabel;
        if (_composerProjection != projection)
        {
            _composerProjection = projection;
            ComposerHint.Text = composer.Hint;
            ComposerHint.Foreground = composer.IsBusy ? ShellUi.Brush("ShellAccentBrush") : ShellUi.Brush("ShellTextTertiaryBrush");
            ComposerChips.Children.Clear();
            if (composer.DeliveryLabel is { } delivery)
            {
                ComposerChips.Children.Add(ShellUi.Badge(delivery, ShellTone.Danger, "ShellIconWarning"));
            }

            if (composer.AttentionLabel is { } attention)
            {
                ComposerChips.Children.Add(ShellUi.Badge(attention, ShellTone.Warning, "ShellIconWarning"));
            }

            ComposerChips.Visibility = ComposerChips.Children.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        UpdateComposerHintVisibility(DetailsLayout.ActualHeight);
        SendButton.IsEnabled = composer.CanSend;
        bool showStop = CurrentTask is { Active: true } or { Busy: true, HistoryBusy: false } or { Stopping: true };
        Visibility stopVisibility = showStop ? Visibility.Visible : Visibility.Collapsed;
        if (StopButton.Visibility != stopVisibility)
        {
            StopButton.Visibility = stopVisibility;
            UpdateComposerLayout(ComposerToolbar.ActualWidth);
        }
        StopButton.IsEnabled = composer.CanStop;
        DraftBox.IsEnabled = live.IsConnected;
    }

    private async void RetryWorkspace_ClickAsync(object sender, RoutedEventArgs args)
    {
        if (_live is not null)
        {
            await _live.RetryAsync().ConfigureAwait(true);
        }
    }
}
