using System.Text.Json;
using Google.Protobuf;
using UiAtlas.Catalog;
using UiAtlas.Core.Mapping.Atlas;
using UiAtlas.Core.Storage;
using UIMaps.Map.Core;
using UIMaps.Protocol.V3;

namespace UiAtlas.Core.Cli;

internal static class AtlasSharing
{
    internal static CatalogReply Export(LocalArtifactCatalog catalog, CatalogRequest request, CancellationToken token)
    {
        var graph = catalog.MapPath(request.MapId ?? throw new ArgumentException("Select a map."));
        var workspace = AtlasMapWorkspace.Open(graph);
        var revision = request.RevisionRef ?? throw new ArgumentException("Select a revision.");
        var row = AtlasCatalogCommand.LoadMap(catalog, request.MapId, true, token)
            .Select(m => MapLibraryEntry.Parser.ParseFrom(Convert.FromBase64String(m.Entry)))
            .FirstOrDefault(e => e.LatestMapRevisionRef == revision && e.IsReady && !e.Archived)
            ?? throw new IOException("The selected revision is no longer Ready. Refresh Maps.");
        if (string.IsNullOrEmpty(row.MapDraftRef)) throw new IOException("Publishing requires a local editable map.");
        var directory = request.SourcePath ?? throw new ArgumentException("Select an export directory.");
        var bytes = workspace.Service.Export(revision, false).PackageBytes;
        using (var file = new FileStream(Path.Combine(directory, "revision.uimap"), FileMode.CreateNew))
            bytes.WriteTo(file);
        if (request.IncludeRecordingSources)
        {
            // The archive carries the entire native authoring history.
            AtlasMapPackage.Export(graph, Path.Combine(directory, "workspace.atlasmap"), true, revision);
        }
        return new() { MapId = request.MapId, Revision = revision };
    }

    internal static CatalogReply Install(LocalArtifactCatalog catalog, CatalogRequest request, CancellationToken token)
    {
        var directory = request.SourcePath ?? throw new ArgumentException("Select a download.");
        var file = new FileInfo(Path.Combine(directory, "revision.uimap"));
        if (!file.Exists || file.Length is <= 0 or > 134217728) throw new InvalidDataException("Invalid revision size.");
        var bytes = ByteString.CopyFrom(File.ReadAllBytes(file.FullName));
        var revision = UiMapRevision.Parser.ParseFrom(bytes);
        if (revision.MapRevisionRef != request.RevisionRef || revision.Target is null ||
            revision.CanonicalPayloadHash.Length != 64 || !revision.CanonicalPayloadHash.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("The downloaded revision does not match the release.");
        var id = "shared-" + revision.CanonicalPayloadHash;
        var graph = catalog.MapPath(id);
        var stage = Path.Combine(catalog.Root, ".sharing-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        try
        {
            var stageGraph = Path.Combine(stage, "map.db");
            var root = AtlasMapWorkspace.RootFor(stageGraph);
            var generation = Guid.NewGuid().ToString("N");
            var path = Path.Combine(root, "generations", generation);
            Directory.CreateDirectory(path);
            var service = new UiMapService(Path.Combine(path, "map"));
            var result = service.Import(bytes, !request.IncludeRecordingSources);
            if (!result.Valid || result.MapRevisionRef != request.RevisionRef)
                throw new InvalidDataException("The native map integrity check failed.");
            if (request.IncludeRecordingSources)
                return AtlasCatalogImport.Import(catalog, Path.Combine(directory, "workspace.atlasmap"), token, revision);
            using var lease = new FileStream(Path.Combine(catalog.Root, "catalog-import.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (!File.Exists(graph))
            {
                var companion = AtlasMapWorkspace.RootFor(graph);
                if (!Directory.Exists(companion))
                {
                    service.SetLibraryReadiness(new() { RequestId = generation, ChangedBy = "local-user:sharing", Ready = true,
                        Entry = new MapLibraryEntry { LatestMapRevisionRef = revision.MapRevisionRef } });
                    var index = new AtlasMapIndex(AtlasMapWorkspace.Format, id, revision.Target.DisplayName, [], [], []);
                    File.WriteAllText(Path.Combine(path, "atlas-map.json"), JsonSerializer.Serialize(index));
                    File.WriteAllText(Path.Combine(root, "active.json"), JsonSerializer.Serialize(generation));
                    token.ThrowIfCancellationRequested();
                    Directory.Move(root, companion);
                }
                // Finish an interrupted install from the verified, content-addressed authority.
                var installed = AtlasMapWorkspace.Open(graph);
                _ = installed.Service.GetRevision(revision.MapRevisionRef);
                AtlasMapWorkspace.SaveProjection(AtlasMapProjection.FromSharedRevision(revision, id), stageGraph);
                File.Move(stageGraph, graph);
            }
            _ = AtlasMapWorkspace.Open(graph).Service.GetRevision(revision.MapRevisionRef);
            catalog.RestoreImportedLibraryEntry(id, revision.MapRevisionRef);
            return new() { Root = catalog.Root, MapId = id, Revision = revision.MapRevisionRef };
        }
        finally { Directory.Delete(stage, true); }
    }
}
