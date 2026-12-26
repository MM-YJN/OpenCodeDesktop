using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using OpenCodeDesktop.Core.Workspaces;

namespace OpenCodeDesktop.Infrastructure.Workspaces;

public sealed partial class OpenCodeWorkspaceConnection : ISessionHistoryConnection
{
    public Task<WorkspaceSession> ForkAsync(string sessionId, string? before, CancellationToken cancellationToken)
    {
        return RequestAsync(HttpMethod.Post, HistoryPath(sessionId) + "/fork", before is null ? "{}" : JsonSerializer.Serialize(new { before }),
            ReviewLimits.ResponseBytes, root => Session(root.GetProperty("data")), cancellationToken);
    }

    public Task<SessionRevert> StageRevertAsync(string sessionId, string messageId, bool files, CancellationToken cancellationToken)
    {
        return RequestAsync(HttpMethod.Post, HistoryPath(sessionId) + "/revert/stage", JsonSerializer.Serialize(new { messageID = messageId, files }),
            ReviewLimits.ResponseBytes, root => ReadRevert(root.GetProperty("data")), cancellationToken);
    }

    public Task ClearRevertAsync(string sessionId, CancellationToken cancellationToken)
    {
        return Mutation(HttpMethod.Delete, HistoryPath(sessionId) + "/revert", null, cancellationToken);
    }

    public Task CommitRevertAsync(string sessionId, CancellationToken cancellationToken)
    {
        return Mutation(HttpMethod.Post, HistoryPath(sessionId) + "/revert/commit", null, cancellationToken);
    }

    private static string HistoryPath(string id) => string.IsNullOrWhiteSpace(id) || id is "." or ".." ? throw Protocol() : Path(id);

    private static SessionFork ReadFork(JsonElement fork)
    {
        JsonElement boundary = fork.GetProperty("boundary");
        return new(Required(fork, "sessionID"), Required(boundary, "type"), Required(boundary, "messageID"));
    }

    private static SessionRevert ReadRevert(JsonElement stage)
    {
        string? snapshot = Optional(stage, "snapshot");
        bool hasFiles = stage.TryGetProperty("files", out JsonElement files) && files.ValueKind == JsonValueKind.Array;
        ReviewResult result = hasFiles ? ReviewFiles(files, "") : new("", [], true);
        bool supported = !result.Limited && !result.Files.Any(file => file.Truncated) &&
            (result.Files.Count == 0 || !string.IsNullOrWhiteSpace(snapshot)) &&
            stage.EnumerateObject().All(f => f.Name is "messageID" or "snapshot" or "files");
        return new(Required(stage, "messageID"), snapshot, result.Files, supported);
    }

    public async Task<bool> MatchesWorkingFilesAsync(string directory, IReadOnlyList<ReviewFile> files, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(files);
        foreach (ReviewFile file in files)
        {
            string path = file.Path.Replace('\\', '/');
            if (path.Contains(':', StringComparison.Ordinal) || path.Any(char.IsControl) || path.Split('/').Any(p => p is "" or "." or ".." ||
                p.Equals(".git", StringComparison.OrdinalIgnoreCase)) || ExpectedBlob(file) is not { } expected)
            {
                return false;
            }

            if (file.Status == "deleted")
            {
                int separator = path.LastIndexOf('/');
                ProjectFileList listing = await ListFilesAsync(directory, separator < 0 ? "" : path[..separator], cancellationToken).ConfigureAwait(false);
                if (listing.Limited || listing.Entries.Any(entry => entry.Path.Replace('\\', '/').Equals(path, StringComparison.OrdinalIgnoreCase)))
                {
                    return false;
                }
            }
            else if (!await ReadServerFileAsync(directory, path, (bytes, truncated) =>
                !truncated && !bytes.Span.Contains((byte)0) && MatchesBlob(bytes.Span, expected), _ => false, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }
        }
        return true;
    }

    // The pinned server emits ordinary Git patches. Reject incomplete, binary, mode-change and unknown formats.
    private static string? ExpectedBlob(ReviewFile file)
    {
        if (file.Truncated || file.Patch.Contains("Binary files", StringComparison.Ordinal))
        {
            return null;
        }
        string[] lines = file.Patch.Split('\n', 5);
        int index = file.Status == "modified" ? 1 : 2;
        if (lines.Length <= index || !lines[0].StartsWith("diff --git ", StringComparison.Ordinal) ||
            (index == 2 && lines[1] != (file.Status == "deleted" ? "deleted file mode 100644" : "new file mode 100644")) ||
            !lines[index].StartsWith("index ", StringComparison.Ordinal))
        {
            return null;
        }
        string[] fields = lines[index][6..].Split(' ');
        if (index == 1 && fields is not [_, "100644"] || index == 2 && fields.Length != 1)
        {
            return null;
        }
        string[] ids = fields[0].Split("..", StringSplitOptions.None);
        return ids.Length == 2 && ids[1].Length is >= 7 and <= 40 && ids[1].All(Uri.IsHexDigit) &&
            (file.Status == "deleted") == ids[1].All(c => c == '0') ? ids[1] : null;
    }

    // Git's object format is fixed. Compare the exact server bytes, including BOM and line endings.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms", Justification = "Git blob ID interoperability only.")]
    private static bool MatchesBlob(ReadOnlySpan<byte> data, string expected)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        hash.AppendData(Encoding.ASCII.GetBytes("blob " + data.Length.ToString(CultureInfo.InvariantCulture) + "\0"));
        hash.AppendData(data);
        return Convert.ToHexString(hash.GetHashAndReset()).StartsWith(expected, StringComparison.OrdinalIgnoreCase);
    }
}
