using System;
using System.Threading.Tasks;

using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;

using OpenCodeDesktop.Core.Workspaces;
using OpenCodeDesktop.Presentation;

using Windows.System;

namespace OpenCodeDesktop.Views;

public sealed partial class WorkspaceView : UserControl
{
    private bool? _projectsInline;
    private bool? _detailsInline;
    private bool _expanded;
    private double _detailsWidth = ShellUi.Dimension("ShellDetailsWidth");

    public event EventHandler? SettingsRequested;
    internal event EventHandler? ProjectsPaneChanged;
    internal event EventHandler? ConnectionsRequested;
    internal Button ConnectionSelector => ServerSelector;

    public WorkspaceView()
    {
        InitializeComponent();
        InitializeTabs();
        ProjectsLayout.RegisterPropertyChangedCallback(SplitView.IsPaneOpenProperty, (_, _) => ProjectsPaneChanged?.Invoke(this, EventArgs.Empty));
        KeyboardAccelerator send = new() { Key = VirtualKey.Enter, Modifiers = VirtualKeyModifiers.Control };
        send.Invoked += async (_, args) =>
        {
            args.Handled = true;
            await SendTaskAsync().ConfigureAwait(true);
        };
        DraftBox.KeyboardAccelerators.Add(send);
        DraftBox.TextChanged += (_, _) =>
        {
            if (_live is not null)
            {
                _live.Draft = DraftBox.Text;
            }

            UpdateSend();
        };
        ActualThemeChanged += (_, _) => RefreshThemeProjections();
        ConversationScroll.SizeChanged += (_, _) =>
        {
            bool compact = ConversationScroll.ActualHeight is > 0 and < 260;
            if (compact != _compactConversation)
            {
                _compactConversation = compact;
                if (_live is not null)
                {
                    LiveChanged(this, EventArgs.Empty);
                }
            }

            // A resized viewport changes the scrollable geometry without moving the content;
            // honor the bottom pin across resizes instead of letting the view drift off the end.
            if (_pinnedToBottom)
            {
                ConversationScroll.ChangeView(null, double.MaxValue, null, true);
            }
        };
        VariantSelector.SelectionChanged += (_, _) =>
        {
            if (VariantSelector.SelectedItem is not string item)
            {
                return;
            }

            string? variant = item == VariantDefault ? null : item;
            if (CurrentTask is { Busy: false, Active: false } state)
            {
                state.Variant = variant;
            }

            // Echoes of programmatic selection match the last rendered value; only an actual user choice differs.
            if (variant != _expectedVariant && _expectedModel is { } chosen)
            {
                _live?.RememberModelPreference(chosen, variant);
            }

            _expectedVariant = variant;
            UpdateSend();
        };
        AgentSelector.SelectionChanged += (_, _) =>
        {
            if (AgentSelector.SelectedItem is TaskAgent agent)
            {
                if (CurrentTask is { Busy: false, Active: false } state)
                {
                    state.Agent = agent.Id;
                }

                if (agent.Id != _expectedAgent)
                {
                    _live?.RememberAgentPreference(agent.Id);
                }

                _expectedAgent = agent.Id;
            }

            UpdateSend();
        };
    }

    private T WorkspaceTemplate<T>(string key) where T : FrameworkElement =>
        (T)((DataTemplate)Resources[key]).LoadContent();

    internal bool IsProjectsPaneOpen => ProjectsLayout.IsPaneOpen;

    internal void ToggleProjectsPane() => ProjectsLayout.IsPaneOpen = !ProjectsLayout.IsPaneOpen;

    internal void FocusWorkspace()
    {
        if (ProjectsLayout.IsPaneOpen)
        {
            ServerSelector.Focus(FocusState.Programmatic);
        }
        else if (NeutralState.Visibility == Visibility.Visible)
        {
            WorkspaceAction.Focus(FocusState.Programmatic);
        }
        else if (FilesContent.Visibility == Visibility.Visible)
        {
            FilesContent.FocusInitial();
        }
        else
        {
            DetailsToggle.Focus(FocusState.Programmatic);
        }
    }

    private void RefreshThemeProjections()
    {
        _composerProjection = "";
        _attentionKey = "";
        _catalogKey = "";
        _historyMoreVisible = false;
        _entryKeys.Clear();
        _entryHashes.Clear();
        _entryControls.Clear();
        ConversationEntries.Children.Clear();
        if (_live is not null)
        {
            LiveChanged(this, EventArgs.Empty);
        }
    }

    internal async Task OpenAttentionAsync(AttentionTargetPresentation target)
    {
        if (_live is null)
        {
            return;
        }

        await _live.OpenProjectAsync(target.Directory).ConfigureAwait(true);
        await _live.SelectAttentionSessionAsync(target.SessionId).ConfigureAwait(true);
        RenderLive();
        FocusPendingRequests();
    }

    internal void FocusPendingRequests()
    {
        if (PendingRequests.Children.Count == 0)
        {
            return;
        }

        PendingRequestsHeading.StartBringIntoView();
        if (_requestActions.Count > 0)
        {
            _requestActions[0].Focus(FocusState.Programmatic);
        }
    }

    internal void FocusNotificationRequest(TaskNotificationTarget target)
    {
        if (target.RequestId is { } id && _notificationRequestActions.TryGetValue((target.Kind, id), out Button? action))
        {
            action.StartBringIntoView();
            action.Focus(FocusState.Programmatic);
        }
        else { FocusWorkspace(); }
    }

    private void Settings_Click(object sender, RoutedEventArgs args) => SettingsRequested?.Invoke(this, EventArgs.Empty);
    private void Details_Click(object sender, RoutedEventArgs args) => DetailsLayout.IsPaneOpen = !DetailsLayout.IsPaneOpen;

    private void CloseDetails_Click(object sender, RoutedEventArgs args)
    {
        _expanded = false;
        UpdateDetailsLayout();
        DetailsLayout.IsPaneOpen = false;
        DetailsToggle.Focus(FocusState.Programmatic);
    }

    private void Expand_Click(object sender, RoutedEventArgs args)
    {
        _expanded = !_expanded;
        UpdateDetailsLayout();
        DetailsToggle.Focus(FocusState.Programmatic);
    }

    private void NewDraft_Click(object sender, RoutedEventArgs args)
    {
        if (ProjectActions.Tag is string directory && _live is { IsLoading: false })
        {
            StartNewDraftAsync(directory);
        }
    }

    private async void SearchSessions_ClickAsync(object sender, RoutedEventArgs args)
    {
        if (ProjectActions.Tag is string directory && _live is { IsLoading: false } live)
        {
            await SearchProjectSessionsAsync(live, directory).ConfigureAwait(true);
        }
    }

    private async void AddProject_ClickAsync(object sender, RoutedEventArgs args) => await ShowAddProjectDialogAsync().ConfigureAwait(true);

    private async Task ShowAddProjectDialogAsync()
    {
        if (_live is not { IsConnected: true } live || XamlRoot is null)
        {
            return;
        }

        ContentDialog dialog = WorkspaceTemplate<ContentDialog>("AddProjectDialogTemplate");
        dialog.XamlRoot = XamlRoot;
        TextBox input = ShellUi.Part<TextBox>(dialog, "Directory");
        input.Text = live.Location?.Directory ?? "";
        dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(input.Text);
        input.TextChanged += (_, _) => dialog.IsPrimaryButtonEnabled = !string.IsNullOrWhiteSpace(input.Text);
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && !string.IsNullOrWhiteSpace(input.Text))
        {
            await live.OpenProjectAsync(input.Text).ConfigureAwait(true);
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => AddProjectButton.Focus(FocusState.Programmatic));
        }
    }

    private void TaskMenu_Click(object sender, RoutedEventArgs args)
    {
        MenuFlyout menu = new();
        if (CurrentTask is not null)
        {
            MenuFlyoutItem history = new() { Text = "Fork or revert…", Icon = new FontIcon { Glyph = ShellUi.Glyph("ShellIconHistory") } };
            history.Click += async (_, _) => await ShowHistoryAsync(null).ConfigureAwait(true);
            menu.Items.Add(history);
        }
        MenuFlyoutItem refresh = new() { Text = "Refresh task state", Icon = new FontIcon { Glyph = ShellUi.Glyph("ShellIconRefresh") } };
        refresh.Click += async (_, _) => await RefreshCurrentTaskAsync().ConfigureAwait(true);
        refresh.IsEnabled = _live?.SelectedSessionId is not null;
        menu.Items.Add(refresh);
        if (_live?.Tasks is { CanRetryRecovery: true })
        {
            MenuFlyoutItem retry = new() { Text = "Retry live recovery", Icon = new FontIcon { Glyph = ShellUi.Glyph("ShellIconRefresh") } };
            retry.Click += async (_, _) => await RetryRecoveryAsync().ConfigureAwait(true);
            menu.Items.Add(retry);
        }

        if (_live?.Location is not null)
        {
            MenuFlyoutItem sessions = new() { Text = "Refresh sessions", Icon = new FontIcon { Glyph = ShellUi.Glyph("ShellIconHistory") } };
            sessions.Click += async (_, _) => await _live.RefreshSessionsAsync().ConfigureAwait(true);
            sessions.IsEnabled = _live.IsConnected && !_live.IsLoading;
            menu.Items.Add(sessions);
        }

        if (menu.Items.Count == 0)
        {
            menu.Items.Add(new MenuFlyoutItem { Text = "No task actions available", IsEnabled = false });
        }

        menu.ShowAt(TaskMenuButton);
    }

    private void ProjectsLayout_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool inline = args.NewSize.Width >= ShellUi.Dimension("ShellProjectsInlineThreshold");
        if (_projectsInline != inline)
        {
            _projectsInline = inline;
            ProjectsLayout.DisplayMode = inline ? SplitViewDisplayMode.Inline : SplitViewDisplayMode.Overlay;
            ProjectsLayout.IsPaneOpen = inline;
        }
    }

    private void CentralWorkspace_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        Visibility labels = args.NewSize.Width < 700 ? Visibility.Collapsed : Visibility.Visible;
        TerminalLabel.Visibility = DetailsLabel.Visibility = labels;
    }

    private void ComposerToolbar_SizeChanged(object sender, SizeChangedEventArgs args) => UpdateComposerLayout(args.NewSize.Width);

    private void UpdateComposerLayout(double width)
    {
        // Reserve room only for the actions and selectors currently in use.
        bool variant = VariantSelector.Visibility == Visibility.Visible;
        bool stop = StopButton.Visibility == Visibility.Visible;
        double required = 460 + (variant ? 120 : 0) + (stop ? 110 : 0);
        double withIcons = 360 + (variant ? 100 : 0) + (stop ? 52 : 0);
        bool icons = QueuePanel.Visibility == Visibility.Visible && width < required && width >= withIcons;
        SendLabel.Visibility = StopLabel.Visibility = icons ? Visibility.Collapsed : Visibility.Visible;
        bool stacked = width < required && !icons;
        Grid.SetColumnSpan(TaskOptions, stacked ? 2 : 1);
        Grid.SetRow(TaskActions, stacked ? 1 : 0);
        Grid.SetColumn(TaskActions, stacked ? 0 : 1);
        Grid.SetColumnSpan(TaskActions, stacked ? 2 : 1);
        ComposerToolbar.RowSpacing = stacked ? ShellUi.Dimension("ShellSpaceSmall") : 0;
    }

    private void DraftBox_FocusChanged(object sender, RoutedEventArgs args)
    {
        if (DraftBox.FocusState == FocusState.Unfocused)
        {
            ComposerCard.ClearValue(Border.BorderBrushProperty);
        }
        else
        {
            ComposerCard.BorderBrush = ShellUi.Brush("ShellFocusBrush");
        }
    }

    private void UpdateComposerHintVisibility(double height)
    {
        // The conversation height itself changes when the hint appears.
        ComposerHint.Visibility = ComposerHint.Text.Length == 0 || height < 600 && ComposerHint.Text == ShellPresentation.SendShortcutHint
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void DetailsLayout_SizeChanged(object sender, SizeChangedEventArgs args)
    {
        bool compact = args.NewSize.Height < 600;
        UpdateQueueLayout(args.NewSize.Height);
        UpdateComposerHintVisibility(args.NewSize.Height);
        SessionTitle.MaxLines = compact ? 1 : 2;
        DraftBox.MaxHeight = compact ? 68 : 180;
        ComposerScroll.MaxHeight = Math.Min(ShellUi.Dimension("ShellComposerMaximumHeight"), args.NewSize.Height * (compact ? 0.5 : 0.4));
        bool inline = args.NewSize.Width >= ShellUi.Dimension("ShellInspectorInlineThreshold");
        if (_detailsInline != inline)
        {
            _detailsInline = inline;
            DetailsLayout.IsPaneOpen = inline;
        }

        UpdateDetailsLayout();
    }

    private void UpdateDetailsLayout()
    {
        DetailsLayout.DisplayMode = _expanded || _detailsInline == true ? SplitViewDisplayMode.Inline : SplitViewDisplayMode.Overlay;
        double available = Math.Max(0, DetailsLayout.ActualWidth);
        double reserved = _detailsInline == true ? ShellUi.Dimension("ShellConversationMinimumWidth") : 48;
        DetailsLayout.OpenPaneLength = _expanded ? available : Math.Min(_detailsWidth, Math.Max(0, available - reserved));
        DetailsRegion.Width = DetailsLayout.OpenPaneLength;
        CentralWorkspace.Visibility = _expanded ? Visibility.Collapsed : Visibility.Visible;
        if (ExpandButton.Content is FontIcon icon)
        {
            icon.Glyph = ShellUi.Glyph(_expanded ? "ShellIconRestore" : "ShellIconExpand");
        }

        AutomationProperties.SetName(ExpandButton, _expanded ? "Restore Details" : "Expand Details");
        DetailsGrip.IsEnabled = !_expanded && _detailsInline == true;
    }

    private void ResizeDetails(double delta)
    {
        double minimum = ShellUi.Dimension("ShellDetailsMinimumWidth");
        _detailsWidth = Math.Clamp(_detailsWidth - delta, minimum, Math.Max(minimum, DetailsLayout.ActualWidth - ShellUi.Dimension("ShellConversationMinimumWidth")));
        UpdateDetailsLayout();
    }

    private void DetailsGrip_DragDelta(object sender, DragDeltaEventArgs args) => ResizeDetails(args.HorizontalChange);

    private void DetailsGrip_KeyDown(object sender, KeyRoutedEventArgs args)
    {
        if (args.Key is VirtualKey.Left or VirtualKey.Right)
        {
            ResizeDetails(args.Key == VirtualKey.Left ? -24 : 24);
            args.Handled = true;
        }
    }
}
