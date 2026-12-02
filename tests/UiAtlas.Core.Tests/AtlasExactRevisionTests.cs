using Google.Protobuf;
using UiAtlas.Catalog;
using UiAtlas.Core.Cli;
using UiAtlas.Core.Contracts;
using UiAtlas.Core.Mapping.Atlas;
using UiAtlas.Core.Recording;
using UIMaps.Protocol;
using UIMaps.Protocol.V3;

namespace UiAtlas.Core.Tests;

public sealed class AtlasExactRevisionTests
{
    [Fact]
    public void CanonicalEligibilityPreservesImportedPayloadAndRejectsTamperedContentAndIdentity()
    {
        using var temp = new TempDirectory();
        var store = new UIMaps.Map.Core.UiMapStore(temp.Path);
        var service = new UIMaps.Map.Core.UiMapService(temp.Path);
        var revision = new UiMapRevision { Immutable = true, NotAuthorization = true,
            Entities = { new MapEntity { MapEntityRef = "z" }, new MapEntity { MapEntityRef = "a" } } };
        revision.CanonicalPayloadHash = UiMapRevisionIntegrity.Hash(revision);
        var reference = revision.MapRevisionRef = "uimaps:map-revision:sha256:" + revision.CanonicalPayloadHash;
        store.SaveRevision(revision);
        var original = revision.ToByteArray();
        var validated = service.GetRevisionInCanonicalOrder(reference);
        Assert.Equal(["a", "z"], validated.Entities.Select(e => e.MapEntityRef).ToArray());
        Assert.Equal(revision.CanonicalPayloadHash, validated.CanonicalPayloadHash);
        validated.Entities.Clear();
        Assert.Equal(original, service.GetRevision(reference).ToByteArray());

        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=" + Path.Combine(temp.Path, "map.db") + ";Pooling=false");
        connection.Open();
        foreach (var contentChange in new[] { true, false })
        {
            var altered = revision.Clone();
            if (contentChange) altered.Entities[0].DisplayName = "changed";
            else altered.MapRevisionRef = "another revision";
            using var update = connection.CreateCommand();
            update.CommandText = "UPDATE revisions SET payload = $payload WHERE revision_ref = $ref";
            update.Parameters.AddWithValue("$payload", altered.ToByteArray());
            update.Parameters.AddWithValue("$ref", reference);
            Assert.Equal(1, update.ExecuteNonQuery());
            Assert.Equal("MAP_REVISION_INTEGRITY_FAILED", Assert.Throws<UIMaps.Map.Core.UiMapException>(() => service.GetRevisionInCanonicalOrder(reference)).Code);
            Assert.Equal("MAP_REVISION_INTEGRITY_FAILED", Assert.Throws<UIMaps.Map.Core.UiMapException>(() => service.GetRevision(reference)).Code);
        }
    }

    [Fact]
    public async Task OnlySupplementaryPopupWithProvenNativeBaseCanInheritAcquisitionEvidence()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "source.mlrec");
        Assert.Equal(0, await Program.Main(["synthetic-record", "--out", path]));
        using var retained = RecordingBundle.Open(path);
        var manifest = retained.ReadJson<RecordingManifest>("manifest.json");
        var frame = retained.ReadJson<FrameObservation>("raw/observations/frame-000002.json");
        var compatibleEpisode = AtlasEpisodeAdapter.Convert(retained, manifest, frame);
        var knownBase = new Dictionary<long, string?> { [1] = "verified-native-origin" };
        var popup = frame with { BaseFrameSequence = 1, Trigger = "adaptive-popup", ObservationScope = "popup-delta" };
        Assert.Null(AtlasRecordingProvenance.NativeOrigin(retained, manifest, frame, compatibleEpisode.EpisodeId, knownBase));
        Assert.Null(AtlasRecordingProvenance.NativeOrigin(retained, manifest, popup, compatibleEpisode.EpisodeId, new Dictionary<long, string?>()));
        Assert.Equal("verified-native-origin", AtlasRecordingProvenance.NativeOrigin(retained, manifest, popup, compatibleEpisode.EpisodeId, knownBase));
        Assert.Throws<InvalidDataException>(() => AtlasRecordingProvenance.NativeOrigin(retained, manifest, popup, "wrong-episode", knownBase));

        const string entry = "raw/native/frame-000002.episode.pb";
        var wrapped = Path.Combine(temp.Path, "wrapped.mlrec");
        using var writer = new RecordingBundleWriter(Path.Combine(temp.Path, "wrapped-staging"));
        writer.WriteBytes(entry, compatibleEpisode.ToByteArray());
        writer.Complete(wrapped);
        using var wrapper = RecordingBundle.Open(wrapped);
        Assert.Null(AtlasRecordingProvenance.NativeOrigin(wrapper, manifest, frame with { NativeEpisodeEntry = entry },
            compatibleEpisode.EpisodeId, knownBase));
    }

    [Fact]
    public async Task AtlasProducedRevisionMatchesCanonicalHashAndRemainsExactAfterArchivalAndNewPublication()
    {
        using var temp = new TempDirectory(); var root = Path.Combine(temp.Path, "catalog"); var source = Path.Combine(temp.Path, "source.mlrec");
        Assert.Equal(0, await Program.Main(["synthetic-record", "--out", source]));
        await AtlasCatalogCommand.ExecuteAsync(new("import", root, SourcePath: source));
        var recording = Assert.Single((await AtlasCatalogCommand.ExecuteAsync(new("recordings", root))).Recordings);
        await AtlasCatalogCommand.ExecuteAsync(new("build", root, RecordingId: recording.Id));
        var selected = (await AtlasCatalogCommand.ExecuteAsync(new("maps", root))).Maps[0];
        var workspace = AtlasMapWorkspace.Open(selected.Path);
        foreach (var draft in workspace.Drafts)
            workspace.Review(new ReviewCommand { RequestId = Guid.NewGuid().ToString("N"), MapDraftRef = draft.MapDraftRef,
                ExpectedEtag = draft.Etag, CommandKind = ReviewCommandKind.ReviewAcceptAllBlocking, ReviewedBy = "qualification", Reason = "Synthetic fixture review." });
        var revision = workspace.Publish("qualification")[0];
        var before = revision.ToByteArray();
        Assert.Equal(revision.CanonicalPayloadHash, UiMapRevisionIntegrity.Hash(revision));
        Assert.Equal("uimaps:map-revision:sha256:" + revision.CanonicalPayloadHash, revision.MapRevisionRef);
        selected = (await AtlasCatalogCommand.ExecuteAsync(new("maps", root))).Maps.Single(value => value.Revision is not null
            && UiMapRevision.Parser.ParseFrom(Convert.FromBase64String(value.Revision)).MapRevisionRef == revision.MapRevisionRef);
        var entry = MapLibraryEntry.Parser.ParseFrom(Convert.FromBase64String(selected.Entry));
        await AtlasCatalogCommand.ExecuteAsync(new("ready", root, MapId: selected.Id, DraftRef: entry.MapDraftRef, Entry: selected.Entry, Generation: selected.Generation));
        var read = new CatalogRequest("revision-read", root, RevisionRef: revision.MapRevisionRef, RequireReady: true);
        var exactReply = await AtlasCatalogCommand.ExecuteAsync(read);
        var exact = exactReply.ExactRevision!;
        Assert.Null(exactReply.RecordingSources);
        Assert.True(exact.Ready); Assert.Equal(before, Convert.FromBase64String(exact.Payload));
        var provenance = (await AtlasCatalogCommand.ExecuteAsync(read with { IncludeRecordingSources = true, MapId = selected.Id })).RecordingSources!;
        Assert.Equal((selected.Id, revision.MapRevisionRef, selected.Generation), (provenance.MapId, provenance.Revision, provenance.Generation));
        Assert.Equal(revision.Sources.Select(s => s.SourceObservationSetRef).Order(StringComparer.Ordinal), provenance.Sources.Select(s => s.SourceRef));
        var originalHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(source)));
        Assert.NotEmpty(provenance.Sources);
        Assert.All(provenance.Sources, s => { Assert.Equal(recording.Id, s.RecordingId); Assert.Equal(originalHash, s.BundleSha256); });
        Assert.All(provenance.Sources, s => Assert.Null(s.NativeOriginEpisodeId)); // Compatibility-only .mlrec built by synthetic-record.
        var eligibilityRead = read with { Operation = "revision-eligibility", MapId = selected.Id };
        var eligibilityReply = await AtlasCatalogCommand.ExecuteAsync(eligibilityRead);
        var eligibility = Assert.IsType<CatalogRevisionEligibility>(eligibilityReply.RevisionEligibility);
        Assert.True(eligibility.Ready); Assert.False(eligibility.Archived);
        Assert.Equal(exact.RevisionRef, eligibility.RevisionRef); Assert.Equal(exact.CanonicalPayloadHash, eligibility.CanonicalPayloadHash);
        Assert.Equal(exact.MapId, eligibility.MapId); Assert.Equal(exact.Generation, eligibility.Generation);
        Assert.Null(eligibilityReply.ExactRevision); Assert.Empty(eligibilityReply.RawWorldSources);
        var processEligibility = await new AtlasCatalogProcessClient(root, typeof(Program).Assembly.Location).RequestAsync(eligibilityRead);
        Assert.Equal(eligibility.RevisionRef, processEligibility.RevisionEligibility!.RevisionRef);
        Assert.True(processEligibility.RevisionEligibility.Ready); Assert.Null(processEligibility.ExactRevision);
        var semantic = await new AtlasCatalogProcessClient(root, typeof(Program).Assembly.Location).RequestAsync(
            eligibilityRead with { Operation = "semantic-source-read", SemanticLimit = 5 });
        Assert.NotNull(semantic.SemanticSource); Assert.Equal(revision.MapRevisionRef, semantic.SemanticSource.RevisionRef);
        Assert.Equal(revision.CanonicalPayloadHash, semantic.SemanticSource.CanonicalPayloadHash);
        Assert.True(semantic.SemanticSource.Fields.Length <= 5); Assert.Null(semantic.ExactRevision); Assert.Empty(semantic.RawWorldSources);

        var grounding = await AtlasCatalogCommand.ExecuteAsync(read with { IncludeRawWorld = true });
        Assert.Equal(1, grounding.RawWorldContractVersion);
        Assert.Equal(revision.Sources.Count, grounding.RawWorldSources.Length);
        foreach (var raw in grounding.RawWorldSources)
        {
            var declared = Assert.Single(revision.Sources, value => value.SourceObservationSetRef == raw.SourceObservationSetRef);
            var bytes = Convert.FromBase64String(raw.Payload);
            Assert.Equal(declared.SourcePayloadHash, raw.PayloadSha256);
            Assert.Equal(raw.PayloadSha256, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant());
            Assert.Contains(raw.PayloadKind, new[] { "snapshot", "survey" });
        }
        selected = (await AtlasCatalogCommand.ExecuteAsync(new("maps", root))).Maps.Single(value => value.Id == selected.Id && MapLibraryEntry.Parser.ParseFrom(Convert.FromBase64String(value.Entry)).MapDraftRef == entry.MapDraftRef);
        await AtlasCatalogCommand.ExecuteAsync(new("archive", root, MapId: selected.Id, DraftRef: entry.MapDraftRef, Entry: selected.Entry, Generation: selected.Generation));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AtlasCatalogCommand.ExecuteAsync(read));
        await Assert.ThrowsAsync<InvalidOperationException>(() => AtlasCatalogCommand.ExecuteAsync(eligibilityRead));
        var archivedEligibility = (await AtlasCatalogCommand.ExecuteAsync(eligibilityRead with { RequireReady = false })).RevisionEligibility!;
        Assert.True(archivedEligibility.Archived); Assert.False(archivedEligibility.Ready);
        var archived = (await AtlasCatalogCommand.ExecuteAsync(read with { RequireReady = false })).ExactRevision!;
        Assert.True(archived.Archived); Assert.False(archived.Ready); Assert.Equal(before, Convert.FromBase64String(archived.Payload));
        // Publication changes the current reference, never the old immutable bytes.
        workspace = AtlasMapWorkspace.Open(selected.Path);
        var changed = workspace.Drafts.First(value => value.MapDraftRef == entry.MapDraftRef);
        workspace.Review(new ReviewCommand { RequestId = Guid.NewGuid().ToString("N"), MapDraftRef = changed.MapDraftRef, ExpectedEtag = changed.Etag,
            CommandKind = ReviewCommandKind.ReviewRenameEntity, SubjectRef = changed.Entities[0].MapEntityRef, Value = "New reviewed label", ReviewedBy = "qualification", Reason = "Fixture second revision." });
        _ = workspace.Publish("qualification");
        var old = (await AtlasCatalogCommand.ExecuteAsync(read with { RequireReady = false })).ExactRevision!;
        await Assert.ThrowsAsync<InvalidOperationException>(() => AtlasCatalogCommand.ExecuteAsync(eligibilityRead));
        Assert.Equal(before, Convert.FromBase64String(old.Payload));
        var retainedSource = workspace.Index.Sources.First(value => revision.Sources.Any(source => source.SourceObservationSetRef == value.SourceRef));
        File.Delete(workspace.Resolve(retainedSource.PublicationFile));
        await Assert.ThrowsAsync<FileNotFoundException>(() => AtlasCatalogCommand.ExecuteAsync(read with { RequireReady = false, IncludeRawWorld = true }));
        // Missing source material cannot silently produce a direct-match handoff.
        Assert.Equal(before, Convert.FromBase64String((await AtlasCatalogCommand.ExecuteAsync(read with { RequireReady = false })).ExactRevision!.Payload));
        var original = workspace.Resolve($"recordings/{originalHash}.mlrec");
        using (var altered = File.Open(original, FileMode.Append, FileAccess.Write)) altered.WriteByte(0);
        await Assert.ThrowsAsync<InvalidDataException>(() => AtlasCatalogCommand.ExecuteAsync(read with { RequireReady = false, IncludeRecordingSources = true }));
    }
}
