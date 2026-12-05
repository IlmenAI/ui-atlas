using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace UiAtlas.Shell.Catalog;

internal sealed record MapAsset(string Name, long Bytes, string Sha256);
internal sealed record MapManifest(int Version, string Application, string Revision, MapAsset[] Assets, string? Notes = null);
internal sealed record MapRelease(string Repository, MapManifest Manifest, Dictionary<string, long> AssetIds)
{
    public bool Editable => AssetIds.ContainsKey(GitHubMaps.WorkspaceFile);
}

internal sealed class GitHubMaps(HttpClient client, string? credential)
{
    public const string RevisionFile = "revision.uimap", WorkspaceFile = "workspace.atlasmap";
    private const string Prefix = "uimaps:map-revision:sha256:", TagPrefix = "uimap-v1-";
    private const long RevisionLimit = 128L << 20, WorkspaceLimit = (2L << 30) - 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string RepositoryName(string input)
    {
        var name = input.Trim();
        if (name.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)) name = name[19..].TrimEnd('/');
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (!Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9-]{0,38}/[A-Za-z0-9_.-]{1,100}\z") || name.Split('/')[1] is "." or "..")
            throw new ArgumentException("Enter a GitHub repository as owner/name.");
        return name.ToLowerInvariant();
    }

    private static bool Digest(string? s) => s is { Length: 64 } && s.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static string Tag(string revision)
    {
        if (!revision.StartsWith(Prefix, StringComparison.Ordinal) || !Digest(revision[Prefix.Length..]))
            throw new InvalidDataException("Invalid map revision identity.");
        return TagPrefix + revision[Prefix.Length..];
    }

    private HttpRequestMessage Request(HttpMethod method, string path, bool binary = false)
    {
        var req = new HttpRequestMessage(method, "https://" + path);
        req.Headers.UserAgent.ParseAdd("UIAtlas-MapSharing/1.0");
        req.Headers.Accept.Add(new(binary ? "application/octet-stream" : "application/vnd.github+json"));
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (credential is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        return req;
    }

    private static string Api(string repo) => "api.github.com/repos/" + RepositoryName(repo);
    private async Task<JsonElement> Call(HttpMethod method, string path, CancellationToken token, object? body = null)
    {
        using var req = Request(method, path);
        if (body is not null) req.Content = JsonContent.Create(body);
        using var reply = await client.SendAsync(req, token);
        Check(reply);
        if (reply.StatusCode == HttpStatusCode.NoContent) return default;
        using var doc = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(token));
        return doc.RootElement.Clone();
    }

    private static void Check(HttpResponseMessage reply)
    {
        if (reply.IsSuccessStatusCode) return;
        throw new HttpRequestException(reply.StatusCode switch {
            HttpStatusCode.NotFound => "GitHub could not find this resource for the selected account.",
            HttpStatusCode.Unauthorized => "GitHub sign-in expired. Sign in again.",
            HttpStatusCode.Forbidden => "GitHub denied this request. Check repository access, organization SSO and the API rate limit.",
            HttpStatusCode.UnprocessableEntity => "GitHub rejected the release. Check for an existing revision tag or an empty repository.",
            _ => $"GitHub returned {(int)reply.StatusCode} ({reply.ReasonPhrase})." }, null, reply.StatusCode);
    }

    public async Task<string> Account(CancellationToken token) =>
        (await Call(HttpMethod.Get, "api.github.com/user", token)).GetProperty("login").GetString()!;

    public async Task<MapRepository> Repository(string name, CancellationToken token)
    {
        var repo = await Call(HttpMethod.Get, Api(name), token);
        return new(RepositoryName(repo.GetProperty("full_name").GetString()!), repo.GetProperty("visibility").GetString()!,
            repo.TryGetProperty("permissions", out var p) && p.TryGetProperty("push", out var push) && push.GetBoolean());
    }

    public async Task<List<MapRelease>> Discover(string repo, CancellationToken token)
    {
        var releases = new List<MapRelease>();
        for (var page = 1; ; page++)
        {
            var batch = await Call(HttpMethod.Get, Api(repo) + $"/releases?per_page=50&page={page}", token);
            foreach (var item in batch.EnumerateArray())
            {
                var tag = item.GetProperty("tag_name").GetString() ?? "";
                if (item.GetProperty("draft").GetBoolean() || !tag.StartsWith(TagPrefix, StringComparison.Ordinal)) continue;
                var manifest = JsonSerializer.Deserialize<MapManifest>(item.GetProperty("body").GetString() ?? "", Json);
                if (manifest is null || manifest.Version != 1 || string.IsNullOrWhiteSpace(manifest.Application) || manifest.Application.Length > 256 ||
                    manifest.Revision is null || Tag(manifest.Revision) != tag || manifest.Assets is not { Length: 1 or 2 } ||
                    !manifest.Assets.Any(asset => asset?.Name == RevisionFile))
                    throw new InvalidDataException($"Invalid map release {tag}.");
                var ids = new Dictionary<string, long>();
                foreach (var asset in manifest.Assets)
                {
                    if (asset is null || asset.Name is not (RevisionFile or WorkspaceFile) || !Digest(asset.Sha256) ||
                        asset.Bytes < 1 || asset.Bytes > (asset.Name == RevisionFile ? RevisionLimit : WorkspaceLimit))
                        throw new InvalidDataException("Invalid map release asset.");
                    var attachment = item.GetProperty("assets").EnumerateArray().Single(a => a.GetProperty("name").GetString() == asset.Name);
                    if (attachment.GetProperty("size").GetInt64() != asset.Bytes || !ids.TryAdd(asset.Name, attachment.GetProperty("id").GetInt64()))
                        throw new InvalidDataException("Release assets do not match the manifest.");
                }
                releases.Add(new(repo, manifest, ids));
            }
            if (batch.GetArrayLength() < 50) return releases;
        }
    }

    public async Task Download(MapRelease release, string directory, bool editable, CancellationToken token)
    {
        if (editable && !release.Editable) throw new InvalidOperationException("This release contains only the immutable revision.");
        foreach (var asset in release.Manifest.Assets.Where(a => editable || a.Name == RevisionFile))
        {
            using var req = Request(HttpMethod.Get, Api(release.Repository) + "/releases/assets/" + release.AssetIds[asset.Name], true);
            using var response = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
            Check(response);
            using var input = await response.Content.ReadAsStreamAsync(token);
            using var output = new FileStream(Path.Combine(directory, asset.Name), FileMode.CreateNew, FileAccess.Write);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long count = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, token)) > 0)
            {
                count += read;
                if (count > asset.Bytes) throw new InvalidDataException("Downloaded asset exceeds its declared size.");
                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), token);
            }
            if (count != asset.Bytes || Convert.ToHexStringLower(hash.GetHashAndReset()) != asset.Sha256)
                throw new InvalidDataException("Downloaded asset failed its SHA-256 or size check.");
        }
    }

    public async Task Publish(string repo, string application, string revision, string directory, bool editable, CancellationToken token, string? notes = null)
    {
        var tag = Tag(revision);
        if (string.IsNullOrWhiteSpace(application) || application.Length > 256) throw new ArgumentException("Application name must be 1–256 characters.");
        if (!(await Repository(repo, token)).CanPublish) throw new InvalidOperationException("This account needs write access to publish.");
        var assets = new List<MapAsset>();
        foreach (var name in editable ? new[] { RevisionFile, WorkspaceFile } : [RevisionFile])
        {
            using var input = File.OpenRead(Path.Combine(directory, name));
            if (input.Length < 1 || input.Length > (name == RevisionFile ? RevisionLimit : WorkspaceLimit))
                throw new InvalidDataException("The export exceeds the supported release asset size.");
            assets.Add(new(name, input.Length, Convert.ToHexStringLower(await SHA256.HashDataAsync(input, token))));
        }
        var api = Api(repo) + "/releases";
        try
        {
            await Call(HttpMethod.Get, api + "/tags/" + tag, token);
            throw new InvalidOperationException("This revision is already published in this repository.");
        }
        catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.NotFound) { }
        var manifest = new MapManifest(1, application, revision, assets.ToArray(), notes);
        var draft = await Call(HttpMethod.Post, api, token, new { tag_name = tag, name = application, draft = true, body = JsonSerializer.Serialize(manifest, Json) });
        var id = draft.GetProperty("id").GetInt64();
        var finalizing = false;
        try
        {
            foreach (var asset in assets)
            {
                using var req = Request(HttpMethod.Post, $"uploads.github.com/repos/{RepositoryName(repo)}/releases/{id}/assets?name={asset.Name}");
                req.Content = new StreamContent(File.OpenRead(Path.Combine(directory, asset.Name)));
                req.Content.Headers.ContentType = new("application/octet-stream");
                using var result = await client.SendAsync(req, token);
                Check(result);
            }
            finalizing = true;
            var published = await Call(HttpMethod.Patch, api + "/" + id, token, new { draft = false, make_latest = "false" });
            if (published.GetProperty("draft").GetBoolean()) throw new IOException("The release is still a draft.");
        }
        catch (Exception cause)
        {
            if (finalizing) throw new IOException($"Verify release {id} on GitHub before retrying publication.", cause);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                if ((await Call(HttpMethod.Get, api + "/" + id, cleanup.Token)).GetProperty("draft").GetBoolean())
                    await Call(HttpMethod.Delete, api + "/" + id, cleanup.Token);
            }
            catch (Exception e) { throw new IOException($"Upload failed. Verify draft {id} on GitHub. {cause.Message}", e); }
            throw;
        }
    }
}
