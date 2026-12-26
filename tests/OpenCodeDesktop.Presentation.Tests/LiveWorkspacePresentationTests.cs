using OpenCodeDesktop.Core.Connections;
using OpenCodeDesktop.Core.Workspaces;
using OpenCodeDesktop.Presentation;

namespace OpenCodeDesktop.Presentation.Tests;

public sealed class LiveWorkspacePresentationTests
{
    [Fact]
    public void StartActionsReflectAvailableWorkspaceAndPreserveProjectErrors()
    {
        var disconnected = WorkspaceStartPresentation.From(false, true, false, "Previous server error");
        Assert.Equal(WorkspaceStartAction.Connect, disconnected.Action);
        Assert.Contains("Settings > Connections", disconnected.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Previous server", disconnected.Message, StringComparison.Ordinal);

        var loading = WorkspaceStartPresentation.From(true, false, true, null);
        Assert.Equal(WorkspaceStartAction.None, loading.Action);
        Assert.Empty(loading.Label);

        var empty = WorkspaceStartPresentation.From(true, false, false, null);
        Assert.Equal(WorkspaceStartAction.AddProject, empty.Action);
        var projects = WorkspaceStartPresentation.From(true, true, false, "Directory not found");
        Assert.Equal(WorkspaceStartAction.BrowseProjects, projects.Action);
        Assert.Equal("Directory not found", projects.Message);
    }

    [Fact]
    public async Task ProjectListShowsNamesFullServerPathsSelectionErrorsAndEmptyState()
    {
        Service service = new();
        using ServerConnections connections = new(service);
        using LiveWorkspace workspace = new(connections);
        ServerProfile profile = connections.Save(null, "Projects server", "http://127.0.0.1:4096")!;
        await connections.ConnectAsync(profile.Id, "secret", TestContext.Current.CancellationToken);
        Assert.Empty(LiveWorkspacePresentation.ProjectList(workspace));
        Assert.Contains("Add", LiveWorkspacePresentation.EmptyProjects, StringComparison.Ordinal);
        await workspace.OpenProjectAsync("/server/项目 with spaces");
        await workspace.OpenProjectAsync("C:\\server\\other");
        IReadOnlyList<ProjectListPresentation> rows = LiveWorkspacePresentation.ProjectList(workspace);
        Assert.Equal("项目 with spaces", rows[0].Name);
        Assert.Equal("/server/项目 with spaces", rows[0].Path);
        Assert.False(rows[0].IsSelected);
        Assert.Equal("other", rows[1].Name);
        Assert.Contains("Selected project", rows[1].Label, StringComparison.Ordinal);
        Assert.Contains("Projects server", LiveWorkspacePresentation.From(workspace).Path, StringComparison.Ordinal);
        service.Api.Unavailable = true;
        await workspace.OpenProjectAsync(rows[0].Path);
        Assert.Contains("retry", LiveWorkspacePresentation.ProjectList(workspace)[0].Label, StringComparison.Ordinal);
        Assert.True(LiveWorkspacePresentation.ProjectList(workspace)[1].IsSelected);
        workspace.RemoveProject(rows[1].Path);
        Assert.All(LiveWorkspacePresentation.ProjectList(workspace), row => Assert.False(row.IsSelected));
    }

    [Fact]
    public async Task LiveStatesShowOwnershipLoadingFailureEmptyHistoryAndDisconnectedWithoutSampleContent()
    {
        Service service = new();
        using ServerConnections connections = new(service);
        using LiveWorkspace workspace = new(connections);
        var disconnected = LiveWorkspacePresentation.From(workspace);
        Assert.Contains("Settings > Connections", disconnected.ConversationNotice, StringComparison.Ordinal);
        Assert.Equal("Disconnected · No server connected", disconnected.Path);
        Assert.Empty(workspace.Sessions);
        Assert.Empty(workspace.History);
        ServerProfile profile = connections.Save(null, "Test server", "http://127.0.0.1:4096")!;
        await connections.ConnectAsync(profile.Id, "secret");
        var start = LiveWorkspacePresentation.From(workspace);
        Assert.Contains("Open a server-side directory", start.ConversationNotice, StringComparison.Ordinal);
        Assert.Contains("Test server", start.Path, StringComparison.Ordinal);
        await workspace.OpenProjectAsync("/real");
        Task loading = workspace.SelectSessionAsync("a");
        Assert.Contains("Loading", LiveWorkspacePresentation.From(workspace).ConversationNotice, StringComparison.Ordinal);
        Assert.DoesNotContain("Sample", LiveWorkspacePresentation.From(workspace).ToString(), StringComparison.OrdinalIgnoreCase);
        service.Api.Pending.SetException(new WorkspaceException(WorkspaceFailure.Transport, "Retry"));
        await loading.ConfigureAwait(true);
        Assert.Contains("unavailable", LiveWorkspacePresentation.From(workspace).ConversationNotice, StringComparison.Ordinal);
        Assert.True(workspace.CanRetry);
        service.Api.Pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        service.Api.Pending.SetResult(new([], null));
        await workspace.RetryAsync();
        Assert.Contains("no recorded messages", LiveWorkspacePresentation.From(workspace).ConversationNotice, StringComparison.Ordinal);
        Assert.Contains("/real", LiveWorkspacePresentation.From(workspace).Path, StringComparison.Ordinal);
        Assert.Contains("unavailable", LiveWorkspacePresentation.UnavailableDetails, StringComparison.Ordinal);
        connections.Disconnect();
        Assert.Contains("Disconnected", LiveWorkspacePresentation.From(workspace).ConversationNotice, StringComparison.Ordinal);
        Assert.True(workspace.HasConnected);
    }

    [Fact]
    public async Task LoadReportsPlacementAndStatusLabelOnlyWhileLoading()
    {
        Service service = new();
        using ServerConnections connections = new(service);
        using LiveWorkspace workspace = new(connections);
        Assert.Same(WorkspaceLoadPresentation.None, LiveWorkspacePresentation.Load(workspace));
        ServerProfile profile = connections.Save(null, "Test server", "http://127.0.0.1:4096")!;
        await connections.ConnectAsync(profile.Id, "secret");
        service.Api.PendingValidation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task opening = workspace.OpenProjectAsync("/real");
        WorkspaceLoadPresentation projectLoad = LiveWorkspacePresentation.Load(workspace);
        Assert.Equal(WorkspaceLoadKind.ProjectList, projectLoad.Placement);
        Assert.Equal("Opening server directory…", projectLoad.Label);
        service.Api.PendingValidation.SetResult(true);
        await opening;
        Assert.Same(WorkspaceLoadPresentation.None, LiveWorkspacePresentation.Load(workspace));
        Task selection = workspace.SelectSessionAsync("a");
        WorkspaceLoadPresentation sessionLoad = LiveWorkspacePresentation.Load(workspace);
        Assert.Equal(WorkspaceLoadKind.Conversation, sessionLoad.Placement);
        Assert.Equal("Loading conversation history…", sessionLoad.Label);
        service.Api.Pending.SetResult(new([], null));
        await selection;
        Assert.Same(WorkspaceLoadPresentation.None, LiveWorkspacePresentation.Load(workspace));
    }

    private sealed class Service : IServerConnectionService, IWorkspaceConnectionFactory
    {
        public Api Api { get; } = new();
        public IWorkspaceConnection Create(ServerAddress address, string password) => Api;
        public Task<ConnectionResult> ProbeAsync(ServerAddress address, string password, CancellationToken cancellationToken) => Task.FromResult(new ConnectionResult(ConnectionOutcome.Ready, "Ready", "2.1.4"));
    }
    private sealed class Api : IWorkspaceConnection
    {
        public bool Unavailable { get; set; }
        public TaskCompletionSource<bool>? PendingValidation { get; set; }
        public TaskCompletionSource<WorkspacePage<HistoryMessage>> Pending { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<ProjectLocation> ResolveAsync(string directory, CancellationToken cancellationToken) => Task.FromResult(new ProjectLocation(directory, "global"));
        public Task ValidateDirectoryAsync(string directory, CancellationToken cancellationToken) => PendingValidation is { } pending ? pending.Task : Unavailable
            ? throw new WorkspaceException(WorkspaceFailure.Http, "Unavailable") : Task.CompletedTask;
        public Task<WorkspacePage<WorkspaceSession>> SessionsAsync(string directory, string? cursor, CancellationToken cancellationToken) => Task.FromResult(new WorkspacePage<WorkspaceSession>([new("a", directory, "global", "Real session")], null));
        public Task<WorkspaceSession> CreateAsync(string directory, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<WorkspaceSession> SessionAsync(string id, CancellationToken cancellationToken) => Task.FromResult(new WorkspaceSession(id, "/real", "global", "Real session"));
        public Task<WorkspacePage<HistoryMessage>> HistoryAsync(string id, string? cursor, CancellationToken cancellationToken) => Pending.Task;
        public void Dispose() { }
    }
}
