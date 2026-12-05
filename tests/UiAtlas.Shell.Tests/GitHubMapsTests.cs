using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using UiAtlas.Shell.Catalog;
using Xunit;

namespace UiAtlas.Shell.Tests;

public sealed class GitHubMapsTests
{
    private const string Repo = "team/maps";
    private static readonly string Revision = "uimaps:map-revision:sha256:" + new string('a', 64);
    private static readonly string Tag = "uimap-v1-" + new string('a', 64);
    private static readonly byte[] Payload = [3, 4, 5];
    private static readonly CancellationToken Token = CancellationToken.None;

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => reply(request);
    }
    private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };

    [Theory]
    [InlineData("public", null)]
    [InlineData("private", "fixture")]
    public async Task DiscoverAndInstallFromTheSelectedRepository(string visibility, string? credential)
    {
        var manifest = new MapManifest(1, "Editor", Revision, [new(GitHubMaps.RevisionFile, Payload.Length,
            Convert.ToHexStringLower(SHA256.HashData(Payload)))], "Reviewed");
        var corrupt = false;
        using var client = new HttpClient(new Handler(request =>
        {
            Assert.Equal(credential, request.Headers.Authorization?.Parameter);
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            var path = request.RequestUri.PathAndQuery;
            if (path == "/repos/team/maps") return Task.FromResult(Json(new { full_name = Repo, visibility }));
            if (path.EndsWith("/assets/123"))
            {
                Assert.Equal("application/octet-stream", request.Headers.Accept.Single().MediaType);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(corrupt ? [0, 0, 0] : Payload) });
            }
            Assert.Equal("/repos/team/maps/releases?per_page=50&page=1", path);
            return Task.FromResult(Json(new object[] { new { tag_name = "v1", draft = false },
                new { tag_name = Tag, draft = true }, new { tag_name = Tag, draft = false,
                    body = JsonSerializer.Serialize(manifest, JsonSerializerOptions.Web),
                    assets = new[] { new { name = GitHubMaps.RevisionFile, id = 123, size = Payload.Length } } } }));
        }));
        var api = new GitHubMaps(client, credential);
        Assert.Equal(visibility, (await api.Repository("https://github.com/team/maps.git", Token)).Visibility);
        var release = Assert.Single(await api.Discover(Repo, Token));
        Assert.False(release.Editable);
        Assert.Equal("Reviewed", release.Manifest.Notes);
        var stage = Directory.CreateTempSubdirectory();
        try
        {
            await api.Download(release, stage.FullName, false, Token);
            var path = Path.Combine(stage.FullName, GitHubMaps.RevisionFile);
            Assert.Equal(Payload, File.ReadAllBytes(path));
            File.Delete(path);
            corrupt = true;
            await Assert.ThrowsAsync<InvalidDataException>(() => api.Download(release, stage.FullName, false, Token));
        }
        finally { stage.Delete(true); }
    }

    [Theory]
    [InlineData("complete")]
    [InlineData("conflict")]
    [InlineData("upload fails")]
    [InlineData("finalize uncertain")]
    public async Task PublishesBothReviewedAssetsBeforeReleasingTheDraft(string scenario)
    {
        var calls = new List<string>();
        using var client = new HttpClient(new Handler(async request =>
        {
            Assert.Equal("fixture", request.Headers.Authorization?.Parameter);
            var uri = request.RequestUri!;
            calls.Add(request.Method + " " + uri.PathAndQuery);
            if (uri.AbsolutePath == "/repos/team/maps") return Json(new { full_name = Repo, visibility = "private", permissions = new { push = true } });
            if (uri.AbsolutePath.Contains("/tags/")) return scenario == "conflict" ? Json(new { id = 1 }) : new(HttpStatusCode.NotFound);
            if (uri.Host == "uploads.github.com")
            {
                Assert.Equal(Payload, await request.Content!.ReadAsByteArrayAsync());
                return scenario == "upload fails" ? new(HttpStatusCode.ServiceUnavailable) : Json(new { });
            }
            if (request.Method == HttpMethod.Delete) return new(HttpStatusCode.NoContent);
            if (request.Method == HttpMethod.Get) return Json(new { draft = true });
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>();
            if (request.Method == HttpMethod.Post)
            {
                Assert.True(body.GetProperty("draft").GetBoolean());
                Assert.Equal(Tag, body.GetProperty("tag_name").GetString());
                var manifest = JsonSerializer.Deserialize<MapManifest>(body.GetProperty("body").GetString()!, JsonSerializerOptions.Web)!;
                Assert.Equal(Revision, manifest.Revision);
                Assert.Equal(2, manifest.Assets.Length);
                Assert.All(manifest.Assets, a => Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Payload)), a.Sha256));
                return Json(new { id = 77 });
            }
            Assert.Equal(HttpMethod.Patch, request.Method);
            Assert.False(body.GetProperty("draft").GetBoolean());
            return scenario == "finalize uncertain" ? new(HttpStatusCode.BadGateway) : Json(new { draft = false });
        }));
        var stage = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var name in new[] { GitHubMaps.RevisionFile, GitHubMaps.WorkspaceFile }) File.WriteAllBytes(Path.Combine(stage.FullName, name), Payload);
            var publish = new GitHubMaps(client, "fixture").Publish(Repo, "Editor", Revision, stage.FullName, true, Token);
            if (scenario == "complete") await publish;
            if (scenario == "conflict") { await Assert.ThrowsAsync<InvalidOperationException>(() => publish); Assert.Equal(2, calls.Count); }
            if (scenario == "upload fails") { await Assert.ThrowsAsync<HttpRequestException>(() => publish); Assert.Equal("DELETE /repos/team/maps/releases/77", calls.Last()); }
            if (scenario == "finalize uncertain") await Assert.ThrowsAsync<IOException>(() => publish);
            if (scenario is "complete" or "finalize uncertain")
                Assert.Equal(["POST /repos/team/maps/releases/77/assets?name=revision.uimap", "POST /repos/team/maps/releases/77/assets?name=workspace.atlasmap",
                    "PATCH /repos/team/maps/releases/77"], calls.TakeLast(3));
        }
        finally { stage.Delete(true); }
    }

    [Fact]
    public void DisconnectPreservesDualSourceReceiptsAcrossRestart()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var store = new SharingStore(root.FullName);
            var receipt = new MapReceipt(Repo, "Editor", Revision, false, "shared-same-hash", DateTimeOffset.UtcNow);
            store.Update(s => s with { Repositories = [new(Repo, "private", false), new("atlas/maps", "public", true)],
                Receipts = [receipt, receipt with { Repository = "atlas/maps" }] });
            store.Update(s => s with { Repositories = s.Repositories.Where(r => r.Name != Repo).ToArray() });
            var restored = new SharingStore(root.FullName).Read();
            Assert.Equal("atlas/maps", Assert.Single(restored.Repositories).Name);
            Assert.Equal([Repo, "atlas/maps"], restored.Receipts.Select(r => r.Repository));
            Assert.Single(restored.Receipts.Select(r => r.MapId).Distinct());
        }
        finally { root.Delete(true); }
    }
}
