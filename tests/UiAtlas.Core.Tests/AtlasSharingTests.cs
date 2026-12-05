using Google.Protobuf;
using UiAtlas.Catalog;
using UiAtlas.Core.Cli;
using UiAtlas.Core.Mapping.Atlas;
using UIMaps.Protocol.V3;

namespace UiAtlas.Core.Tests;

public sealed class AtlasSharingTests
{
    [Fact]
    public async Task TwoCatalogsInstallExactAndEditableReleasesAndRejectTampering()
    {
        using var temp = new TempDirectory();
        var producer = Path.Combine(temp.Path, "producer");
        var consumer = Path.Combine(temp.Path, "consumer");
        var recording = Path.Combine(temp.Path, "capture.mlrec");
        Assert.Equal(0, await Program.Main(["synthetic-record", "--out", recording]));
        await AtlasCatalogCommand.ExecuteAsync(new("import", producer, SourcePath: recording));
        var source = Assert.Single((await AtlasCatalogCommand.ExecuteAsync(new("recordings", producer))).Recordings);
        await AtlasCatalogCommand.ExecuteAsync(new("build", producer, RecordingId: source.Id));
        var row = (await AtlasCatalogCommand.ExecuteAsync(new("maps", producer))).Maps[0];
        var ws = AtlasMapWorkspace.Open(row.Path);
        var revision = ws.MarkReady(ws.Drafts[0].MapDraftRef, "sharing-test", false).MapRevisionRef;
        var stage = Directory.CreateDirectory(Path.Combine(temp.Path, "release")).FullName;
        var export = new CatalogRequest("sharing-export", producer, MapId: row.Id, RevisionRef: revision, SourcePath: stage);
        await AtlasCatalogCommand.ExecuteAsync(export);
        Assert.Equal(["revision.uimap"], Directory.GetFiles(stage).Select(Path.GetFileName));
        var install = new CatalogRequest("sharing-install", consumer, SourcePath: stage, RevisionRef: revision);
        var installed = (await AtlasCatalogCommand.ExecuteAsync(install)).MapId;
        Assert.Equal(installed, (await AtlasCatalogCommand.ExecuteAsync(install)).MapId);
        var read = new CatalogRequest("revision-read", consumer, RevisionRef: revision, MapId: installed, RequireReady: true);
        var exact = (await AtlasCatalogCommand.ExecuteAsync(read)).ExactRevision!;
        Assert.Equal(File.ReadAllBytes(Path.Combine(stage, "revision.uimap")), Convert.FromBase64String(exact.Payload));
        var wire = await AtlasCatalogCommand.ExecuteAsync(read with { Operation = "revision-wire-state" });
        Assert.True(wire.RevisionWireState?.Ready ?? wire.RevisionEligibility?.Ready);
        var immutable = Assert.Single((await AtlasCatalogCommand.ExecuteAsync(new("maps-summary", consumer))).Maps);
        Assert.Null(immutable.Draft);
        var lifecycle = new CatalogRequest("archive", consumer, MapId: installed, DraftRef: "", Entry: immutable.Entry, Generation: immutable.Generation);
        await AtlasCatalogCommand.ExecuteAsync(lifecycle);
        await Assert.ThrowsAsync<InvalidOperationException>(() => AtlasCatalogCommand.ExecuteAsync(read));
        await AtlasCatalogCommand.ExecuteAsync(lifecycle with { Operation = "restore" });
        await AtlasCatalogCommand.ExecuteAsync(lifecycle with { Operation = "draft" });
        await AtlasCatalogCommand.ExecuteAsync(lifecycle with { Operation = "ready" });
        var refreshed = Assert.Single((await AtlasCatalogCommand.ExecuteAsync(new("maps", consumer))).Maps);
        await AtlasCatalogCommand.ExecuteAsync(lifecycle with { Operation = "map-delete", Entry = refreshed.Entry });
        Assert.Empty((await AtlasCatalogCommand.ExecuteAsync(new("maps", consumer))).Maps);
        Assert.Equal(installed, (await AtlasCatalogCommand.ExecuteAsync(install)).MapId);
        Assert.Equal(exact.Payload, (await AtlasCatalogCommand.ExecuteAsync(read)).ExactRevision!.Payload);
        await Assert.ThrowsAsync<IOException>(() => AtlasCatalogCommand.ExecuteAsync(export with { Root = consumer, MapId = installed }));
        File.Delete(Path.Combine(stage, "revision.uimap"));
        await AtlasCatalogCommand.ExecuteAsync(export with { IncludeRecordingSources = true });
        var editable = (await AtlasCatalogCommand.ExecuteAsync(install with { IncludeRecordingSources = true })).MapId;
        Assert.NotEqual(installed, editable);
        var rows = (await AtlasCatalogCommand.ExecuteAsync(new("maps", consumer))).Maps;
        Assert.Contains(rows, m => m.Id == editable && m.Draft is not null);
        Assert.Equal(editable, (await AtlasCatalogCommand.ExecuteAsync(install with { IncludeRecordingSources = true })).MapId);
        var edited = AtlasMapWorkspace.Open(rows.First(m => m.Id == editable).Path);
        var draft = edited.Drafts[0];
        edited.Review(new ReviewCommand { RequestId = Guid.NewGuid().ToString("N"), MapDraftRef = draft.MapDraftRef,
            ExpectedEtag = draft.Etag, CommandKind = ReviewCommandKind.ReviewRenameEntity, SubjectRef = draft.Entities[0].MapEntityRef,
            Value = "Reviewed on the second machine", ReviewedBy = "second-user", Reason = "Test edit after import." });
        var nextRevision = edited.MarkReady(draft.MapDraftRef, "second-user", false).MapRevisionRef;
        Assert.NotEqual(revision, nextRevision);
        var nextDirectory = Directory.CreateDirectory(Path.Combine(temp.Path, "updated-release")).FullName;
        await AtlasCatalogCommand.ExecuteAsync(new("sharing-export", consumer, MapId: editable, RevisionRef: nextRevision, SourcePath: nextDirectory));
        Assert.Equal(nextRevision, UiMapRevision.Parser.ParseFrom(File.ReadAllBytes(Path.Combine(nextDirectory, "revision.uimap"))).MapRevisionRef);
        Assert.Equal(editable, (await AtlasCatalogCommand.ExecuteAsync(install with { IncludeRecordingSources = true })).MapId);
        Assert.Equal(nextRevision, AtlasMapWorkspace.Open(rows.First(m => m.Id == editable).Path).Service.GetSession(draft.MappingSessionRef).PublishedMapRevisionRef);
        Assert.Equal(exact.Payload, (await AtlasCatalogCommand.ExecuteAsync(read)).ExactRevision!.Payload);
        var bytes = Path.Combine(stage, "revision.uimap");
        var tampered = UiMapRevision.Parser.ParseFrom(File.ReadAllBytes(bytes));
        tampered.Immutable = false;
        File.WriteAllBytes(bytes, tampered.ToByteArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => AtlasCatalogCommand.ExecuteAsync(install));
        Assert.Equal(2, (await AtlasCatalogCommand.ExecuteAsync(new("maps", consumer))).Maps.Select(m => m.Id).Distinct().Count());
    }
}
