using System.Net;
using System.Text;

using OpenCodeDesktop.Core.Workspaces;
using OpenCodeDesktop.Infrastructure.Workspaces;

namespace OpenCodeDesktop.Infrastructure.Tests;

public sealed partial class OpenCodeTaskConnectionTests
{
    [Fact]
    public async Task ForkStageClearAndCommitUseSeparateWireContracts()
    {
        const string fork = """
            {"data":{"id":"child","projectID":"p","location":{"directory":"dir"},"fork":{"sessionID":"s","boundary":{"type":"before","messageID":"m"}}}}
            """;
        const string stage = """
            {"data":{"messageID":"m","snapshot":"opaque","files":[{"file":"file.txt","status":"modified","patch":"patch","additions":2,"deletions":1}]}}
            """;
        List<(string Method, string Path, string? Body)> sent = [];
        using HttpClient client = new(new Handler(async (request, token) =>
        {
            sent.Add((request.Method.Method, request.RequestUri!.AbsolutePath,
                request.Content is null ? null : await request.Content.ReadAsStringAsync(token)));
            return sent.Count switch
            {
                1 or 2 => Json(fork),
                3 or 4 => Json(stage),
                _ => new(HttpStatusCode.NoContent),
            };
        }));
        using OpenCodeWorkspaceConnection api = Create(client);
        CancellationToken token = TestContext.Current.CancellationToken;
        WorkspaceSession child = await api.ForkAsync("s", "m", token);
        Assert.Equal(new SessionFork("s", "before", "m"), child.Fork);
        await api.ForkAsync("s", null, token);
        SessionRevert result = await api.StageRevertAsync("s", "m", true, token);
        Assert.Equal("opaque", result.Snapshot);
        Assert.True(result.Supported);
        Assert.Equal(new ReviewFile("file.txt", "modified", 2, 1, "patch", false), Assert.Single(result.Files));
        await api.StageRevertAsync("s", "m", false, token);
        await api.ClearRevertAsync("s", token);
        await api.CommitRevertAsync("s", token);
        Assert.Equal([
            ("POST", "/api/session/s/fork", """{"before":"m"}"""),
            ("POST", "/api/session/s/fork", "{}"),
            ("POST", "/api/session/s/revert/stage", """{"messageID":"m","files":true}"""),
            ("POST", "/api/session/s/revert/stage", """{"messageID":"m","files":false}"""),
            ("DELETE", "/api/session/s/revert", null),
            ("POST", "/api/session/s/revert/commit", null),
        ], sent);
    }

    [Theory]
    [InlineData("""{"messageID":"m","snapshot":"opaque","files":[]}""", true)]
    [InlineData("""{"messageID":"m","files":[]}""", true)]
    [InlineData("""{"messageID":"m","partID":"unknown","files":[]}""", false)]
    [InlineData("""{"messageID":"m"}""", false)]
    [InlineData("""{"messageID":"m","files":[{"file":"a","status":"added","patch":"","additions":1,"deletions":0}]}""", false)]
    public async Task SessionReadsKeepUnknownStagesBlocked(string stage, bool supported)
    {
        string data = """{"data":{"id":"s","projectID":"project","location":{"directory":"dir"},"revert":""" + stage + "}}";
        using HttpClient client = new(new Handler((_, _) => Task.FromResult(Json(data))));
        using OpenCodeWorkspaceConnection api = Create(client);
        WorkspaceSession session = await api.SessionAsync("s", TestContext.Current.CancellationToken);
        Assert.Equal("m", session.Revert!.MessageId);
        Assert.Equal(supported, session.Revert.Supported);
    }

    [Theory]
    [InlineData("controlled turn 1\n", true)]
    [InlineData("controlled turn 1\r\n", false)]
    [InlineData("controlled turn 3\n", false)]
    [InlineData("edited", false)]
    public async Task FileCheckUsesExactPostImageBytesFromTheOwningServer(string contents, bool match)
    {
        const string patch = "diff --git a/modified.txt b/modified.txt\nindex 466244f..df6c0c8 100644\n--- a/modified.txt\n+++ b/modified.txt\n@@ -1 +1 @@\n-controlled turn 3\n+controlled turn 1\n";
        using HttpClient client = new(new Handler((request, _) =>
        {
            Assert.Equal("/api/fs/read/modified.txt?location%5Bdirectory%5D=dir", request.RequestUri!.PathAndQuery);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(contents)) });
        }));
        using OpenCodeWorkspaceConnection api = Create(client);
        ReviewFile file = new("modified.txt", "modified", 1, 1, patch, false);
        CancellationToken token = TestContext.Current.CancellationToken;
        Assert.Equal(match, await api.MatchesWorkingFilesAsync("dir", [file], token));
        Assert.False(await api.MatchesWorkingFilesAsync("dir", [file with { Truncated = true }], token));
        Assert.False(await api.MatchesWorkingFilesAsync("dir", [file with { Path = "../outside" }], token));
        Assert.False(await api.MatchesWorkingFilesAsync("dir", [file with { Patch = "unknown" }], token));
    }
}
