using System.Net;
using System.Text;
using System.Text.Json;

using OpenCodeDesktop.Core.Workspaces;
using OpenCodeDesktop.Infrastructure.Workspaces;

namespace OpenCodeDesktop.Infrastructure.Tests;

public sealed partial class OpenCodeTaskConnectionTests
{
    private static HttpClient InboxClient(string inbox) => new(new Handler((request, _) =>
        Task.FromResult(Json(request.RequestUri!.AbsolutePath switch
        {
            "/api/session/s/inbox" => inbox,
            "/api/session/active" => """{"data":{}}""",
            "/api/session/s/permission" or "/api/session/s/form" => """{"data":[]}""",
            "/api/session/s" => """{"data":{"id":"s","location":{"directory":"/dir"},"projectID":"global","title":"Task"}}""",
            _ => throw new InvalidOperationException(),
        }))));

    [Fact]
    public async Task InboxEventsUseTheStableInputIdentityAndSession()
    {
        const string data = """
            data: {"id":"evt","type":"session.inbox.cancelled","data":{"inboxID":"msg_1","sessionID":"s"}}
            """;
        using var stream = new ChunkStream(Encoding.UTF8.GetBytes(data + "\n\n"), 7);
        using HttpClient client = new(new Handler((_, _) => Task.FromResult(Sse(stream))));
        using OpenCodeWorkspaceConnection api = Create(client);
        List<TaskEvent> received = [];
        await Assert.ThrowsAsync<WorkspaceException>(() => api.WatchAsync(e =>
        {
            received.Add(e);
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken));
        Assert.Equal(new TaskEvent("evt", "session.inbox.cancelled", "s", "msg_1", 0, null), Assert.Single(received));
    }

    [Fact]
    public async Task InboxPreservesOrderAndOnlyProjectsTextAndSafeFileLabels()
    {
        using HttpClient client = InboxClient("""
            {"data":[
              {"id":"msg_a","sessionID":"s","type":"user","time":{"created":1},"delivery":"steer",
               "payload":{"text":"Line one\n第二行","files":[{"name":"file.txt","source":{"type":"uri","uri":"file:///private.txt"},"data":"c2VjcmV0","mime":"text/plain"}]}},
              {"id":"msg_b","sessionID":"s","type":"synthetic","time":{"created":2},"delivery":"queue","payload":{"text":"private"}},
              {"id":"msg_c","sessionID":"s","type":"user","time":{"created":3},"delivery":"queue","payload":{"text":"Readable","metadata":{"private":"data"}}},
              {"id":"msg_d","sessionID":"s","type":"user","time":{"created":4},"delivery":"future","payload":{"text":"Unknown mode"}},
              {"id":"msg_e","sessionID":"s","type":"user","time":{"created":5},"delivery":"queue","payload":{"text":"Image","files":[{"name":"C:\\private.png","mime":"image/png","source":{"type":"inline"},"data":"c2VjcmV0"}]}},
              {"id":"msg_f","sessionID":"s","type":"future","time":{"created":6},"delivery":"queue","payload":[1,2,3]},
              {"id":"msg_g","sessionID":"s","type":"user","time":{"created":7},"delivery":"queue","payload":{"text":"Unknown source","files":[{"source":{"type":"inline","extra":"private"},"data":"c2VjcmV0","mime":"text/plain"}]}}
            ]}
            """);
        using OpenCodeWorkspaceConnection api = Create(client);
        IReadOnlyList<QueuedInput> inputs = (await api.TaskSnapshotAsync("s", TestContext.Current.CancellationToken)).Inbox;
        Assert.Equal(["msg_a", "msg_b", "msg_c", "msg_d", "msg_e", "msg_f", "msg_g"], inputs.Select(i => i.Id));
        Assert.True(inputs[0].IsSupported);
        Assert.Equal(InputDelivery.Steer, inputs[0].Delivery);
        Assert.Equal("Line one\n第二行", inputs[0].Text);
        Assert.Equal("file.txt", Assert.Single(inputs[0].FileNames));
        Assert.All(inputs.Skip(1), i => Assert.False(i.IsSupported));
        Assert.Null(inputs[1].Text);
        Assert.Equal("Readable", inputs[2].Text);
        Assert.Equal(InputDelivery.Unknown, inputs[3].Delivery);
        string projected = JsonSerializer.Serialize(inputs);
        Assert.DoesNotContain("private", projected, StringComparison.Ordinal);
        Assert.DoesNotContain("c2VjcmV0", projected, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"data":[{"id":"msg_1","sessionID":"other"}]}""")]
    [InlineData("""{"data":[{"id":"msg_1","sessionID":"s"},{"id":"msg_1","sessionID":"s"}]}""")]
    [InlineData("""{"data":[{"id":"msg_1"}]}""")]
    public async Task AmbiguousInboxOwnershipFailsClosed(string inbox)
    {
        using HttpClient client = InboxClient(inbox);
        using OpenCodeWorkspaceConnection api = Create(client);
        WorkspaceException error = await Assert.ThrowsAsync<WorkspaceException>(() => api.TaskSnapshotAsync("s", TestContext.Current.CancellationToken));
        Assert.Equal(WorkspaceFailure.Protocol, error.Failure);
    }

    [Fact]
    public async Task InboxChangesUseEscapedIdentityAndOnlyTheSupportedDeliveryField()
    {
        List<HttpMethod> methods = [];
        using HttpClient client = new(new Handler(async (request, token) =>
        {
            methods.Add(request.Method);
            Assert.Equal("/api/session/ses_a%23/inbox/msg_a%2Fb%20%25", request.RequestUri!.AbsolutePath);
            if (request.Method == HttpMethod.Patch)
            {
                Assert.Equal(methods.Count == 1 ? """{"delivery":"queue"}""" : """{"delivery":"steer"}""",
                    await request.Content!.ReadAsStringAsync(token));
            }
            else
            {
                Assert.Null(request.Content);
            }
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        }));
        using OpenCodeWorkspaceConnection api = Create(client);
        CancellationToken token = TestContext.Current.CancellationToken;
        await api.UpdateDeliveryAsync("ses_a#", "msg_a/b %", InputDelivery.Queue, token);
        await api.UpdateDeliveryAsync("ses_a#", "msg_a/b %", InputDelivery.Steer, token);
        await api.CancelInputAsync("ses_a#", "msg_a/b %", token);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => api.UpdateDeliveryAsync("s", "msg_x", InputDelivery.Unknown, token));
        Assert.Equal([HttpMethod.Patch, HttpMethod.Patch, HttpMethod.Delete], methods);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.Conflict)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.OK)]
    public async Task UnexpectedQueueResponsesAreNotRetried(HttpStatusCode status)
    {
        int calls = 0;
        using HttpClient client = new(new Handler((_, _) =>
        {
            calls++;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("private") });
        }));
        using OpenCodeWorkspaceConnection api = Create(client);
        WorkspaceException failure = await Assert.ThrowsAsync<WorkspaceException>(() =>
            api.UpdateDeliveryAsync("s", "msg_a", InputDelivery.Queue, TestContext.Current.CancellationToken));
        Assert.DoesNotContain("private", failure.Message, StringComparison.Ordinal);
        Assert.Equal(1, calls);
    }
}
