using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Google.Protobuf;
using UiAtlas.Catalog;
using UiAtlas.Core.Mapping.Atlas;
using UIMaps.Map.Core;
using UIMaps.Protocol;
using UIMaps.Protocol.V1;
using UIMaps.Protocol.V3;

namespace UiAtlas.Core.Cli;

internal static class AtlasRecorderSourceReview
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { AllowDuplicateProperties=false };
    private static void Need(bool test,string message) { if (!test) throw new InvalidDataException(message); }
    private static string Hash(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
    private static string Property(WorldObject obj,string key) =>
        obj.Properties.Concat(obj.ProcessEvidence).Where(p=>p.Key==key).Select(p=>p.Value).Distinct().ToArray() is [var value] ? value : "";
    private static byte[] VerifyFile(string path,string hash,int maximum)
    {
        var info=new FileInfo(path);
        Need(info.Exists && !info.Attributes.HasFlag(FileAttributes.ReparsePoint) && info.Length>0 && info.Length<=maximum,"Invalid staged Recorder input.");
        var bytes=File.ReadAllBytes(path);Need(Hash(bytes)==hash,"Staged Recorder input digest changed.");return bytes;
    }

    internal static CatalogReply Execute(AtlasMapWorkspace workspace,UiMapRevision parent,MapLibraryEntry? entry,
        string graph,CatalogRequest request,CancellationToken token)
    {
        var stamp=request.RecorderSourceStamp ?? "";
        Need(stamp.Length==64 && stamp.All(c=>c is >= '0' and <= '9' or >= 'a' and <= 'f'),"Invalid Recorder source stamp.");
        var dir=Path.Combine(request.Root,"recorder-intake",stamp);
        for (var part=new DirectoryInfo(dir);part!=null;part=part.Parent)
            Need(!part.Attributes.HasFlag(FileAttributes.ReparsePoint),"Linked Recorder source directory.");
        var workspaceFile=Path.Combine(dir,"candidate-workspace.json");
        Need(File.Exists(workspaceFile) && !File.GetAttributes(workspaceFile).HasFlag(FileAttributes.ReparsePoint) &&
            new FileInfo(workspaceFile).Length<=65536,"Missing isolated candidate workspace.");
        var bound=JsonSerializer.Deserialize<CatalogRecorderWorkspace>(File.ReadAllBytes(workspaceFile),Json);
        var comparer=OperatingSystem.IsWindows()?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal;
        Need(bound!=null && bound.SourceStamp==stamp && bound.ParentRevision==request.RevisionRef &&
            Path.GetFullPath(request.Root).Equals(Path.GetFullPath(bound.CandidateCatalog),comparer) &&
            !Path.GetFullPath(request.Root).Equals(Path.GetFullPath(bound.AuthorityCatalog),comparer),
            "The registered Recorder source must be examined in its isolated candidate catalog.");
        var manifest=JsonSerializer.Deserialize<CatalogRecorderManifest>(VerifyFile(Path.Combine(dir,"manifest.json"),stamp,131072),Json)
            ?? throw new InvalidDataException("Missing Recorder declaration.");
        var inspect=request.Operation=="recorder-source-inspect";
        if(inspect) Need(request.RecorderControls is null,"Source inspection accepts only the registered declaration.");
        var choices=inspect ? manifest.Controls.Select(control=>control.Id).ToArray() : request.RecorderControls ?? [];
        Need(entry is { IsReady:true, Archived:false } && request.RequireReady && request.MapId==Path.GetFileNameWithoutExtension(graph) &&
            request.MapId==manifest.Scope.MapId && request.Generation==Path.GetFileName(workspace.DirectoryPath) &&
            request.Generation==manifest.Scope.Generation && request.RevisionRef==parent.MapRevisionRef &&
            request.RevisionRef==manifest.Scope.ParentRevision && parent.ApplicationRef==manifest.ApplicationRef &&
            string.Equals(parent.Target.ExecutableName,manifest.Executable,StringComparison.OrdinalIgnoreCase),"Recorder source does not belong to this Ready map.");
        Need(choices.Length>=1 && choices.Length<=(inspect?64:4) && choices.Distinct().Count()==choices.Length &&
            manifest.Controls.Length is >=1 and <=64 && manifest.Controls.Select(c=>c.Id).Distinct().Count()==manifest.Controls.Length,"Invalid Recorder review selection.");
        var options=choices.Select(id=>manifest.Controls.SingleOrDefault(c=>c.Id==id)
            ?? throw new InvalidDataException("Recorder control was not admitted.")).ToArray();
        var scene=WorldStateSnapshot.Parser.ParseFrom(VerifyFile(Path.Combine(dir,"snapshot.pb"),manifest.SnapshotSha256,128<<20));
        var bundle=SensorEpisodeBundle.Parser.ParseFrom(VerifyFile(Path.Combine(dir,"episode.pb"),manifest.EpisodeSha256,256<<20));
        var packets=bundle.SensorPackets.Where(p=>p.EpisodeId==manifest.EpisodeId).Select(p=>p.PacketId).ToHashSet();
        Need(scene.EpisodeId==manifest.EpisodeId && bundle.EpisodeId==manifest.EpisodeId && scene.SourcePacketIds.Count>0 &&
            scene.SourcePacketIds.All(packets.Contains) && parent.Sources.All(s=>s.EpisodeId!=scene.EpisodeId && s.SourcePayloadHash!=manifest.SnapshotSha256),
            "Recorder episode is mismatched or already present.");
        var members=SourceWindowScope.Resolve(scene,manifest.WindowObject,manifest.Executable);
        var nodes=scene.WorldObjects.ToDictionary(o=>o.WorldObjectId);
        var win=nodes[manifest.WindowObject];
        Need(win.Name==manifest.Surface && win.ProcessInstanceEvidence==manifest.ProcessInstance && manifest.ProcessId>0 &&
            Property(win,"processId")==manifest.ProcessId.ToString() && Property(win,"windowHandleEvidence")==manifest.Window.ToString() &&
            (manifest.Owner>0 && (Property(win,"ownerWindowHandleEvidence")==manifest.Owner.ToString() ||
                Property(win,"rootOwnerWindowHandleEvidence")==manifest.Owner.ToString())),"Recorder surface or owner differs.");
        var picked=options.SelectMany(c=>c.ObjectIds).ToHashSet();
        Need(options.All(c=>c.ObjectIds.Length is >=1 and <=12 && c.ObjectIds.Distinct().Count()==c.ObjectIds.Length &&
            c.ObjectIds.All(id=>members.Contains(id) && nodes[id].ObjectKind==WorldObjectKind.AccessibilityElement &&
                nodes[id].Name==c.Label && Property(nodes[id],"providerId")==c.Provider && Property(nodes[id],"controlType")==c.Role))
            && picked.Count==options.Sum(c=>c.ObjectIds.Length),"Selected Recorder objects do not match their enrolled surface, role and identity.");
        if(inspect) return new(){VerifiedRecorderSourceStamp=stamp};
        var archivePath=Path.Combine(dir,"parent-publications.zip");
        using var archiveBytes=new MemoryStream(VerifyFile(archivePath,manifest.ParentArchiveSha256,512<<20),false);
        using var archive=new ZipArchive(archiveBytes,ZipArchiveMode.Read);
        var session=workspace.Service.GetSession(entry!.MappingSessionRef);
        var draft=workspace.Service.GetDraft(entry.MapDraftRef);
        Need(draft.Etag==request.ExpectedDraftEtag && AtlasWorkflowIdentityReview.MatchesPublication(draft,session,parent),"Recorder draft changed since review.");
        CatalogRecorderPublication? result=null;
        workspace.UpdateLibrary(service=>{
            token.ThrowIfCancellationRequested();
            draft=service.GetDraft(draft.MapDraftRef);session=service.GetSession(draft.MappingSessionRef);
            Need(draft.Etag==request.ExpectedDraftEtag && AtlasWorkflowIdentityReview.MatchesPublication(draft,session,parent),"Recorder draft changed under its lease.");
            var priorIds=draft.Entities.Select(e=>e.MapEntityRef).ToHashSet();
            service.BeginSelectedRecordingRevision(draft.MapDraftRef,draft.Etag,parent.MapRevisionRef);
            session=service.GetSession(draft.MappingSessionRef);
            var target=session.Target.Clone();target.ProcessIdentityEvidence.Clear();target.ProcessIdentityEvidence.Add(manifest.ProcessInstance);
            target.WindowIdentityEvidence.Clear();target.WindowIdentityEvidence.Add(manifest.Window.ToString());
            var pubRef=$"uimaps:world-state:{scene.PerceptionEpoch}:{scene.WorldStateVersion}";
            draft=service.AttachObservationFromSelectedRecording(new AttachObservationRequest {RequestId=Guid.NewGuid().ToString("N"),
                MappingSessionRef=session.MappingSessionRef,ExpectedEtag=session.Etag,Snapshot=scene,PublicationRef=pubRef,
                LocalizationSurfaceWorldObjectRef=manifest.WindowObject},target).Draft;
            var added=draft.Sources.Single(s=>s.PublicationRef==pubRef);
            Need(added.SourcePayloadHash==manifest.SnapshotSha256 && added.LocalizationSurfaceWorldObjectRef==manifest.WindowObject,
                "Atlas did not retain the exact selected Recorder observation.");
            var decisions=ReviewSelections(service,ref draft,priorIds,added.SourceObservationSetRef,options);
            var retained=ReadRetained(archive,parent);
            retained.Add(added.SourceObservationSetRef,nodes);
            service.SetControlIdentity(draft.MapDraftRef,parent.ControlIdentityPolicy==LogicalControlIdentity.Policy,
                retained,parent.ControlIdentityKnowledge.Select(ControlIdentityKnowledge.Parse).ToArray());
            draft=service.GetDraft(draft.MapDraftRef);
            var validation=service.ValidateDraft(draft.MapDraftRef,draft.Etag);
            Need(validation.PublicationEligible,"Atlas validation found unresolved Recorder review items.");
            var child=service.Publish(new PublishMapDraftRequest {RequestId=Guid.NewGuid().ToString("N"),MapDraftRef=draft.MapDraftRef,
                ExpectedEtag=draft.Etag,ValidationRunRef=validation.ValidationRunRef,PublishedBy="MapLock supervised Recorder review"}).Revision;
            var childEntityIds=child.Entities.Select(e=>e.MapEntityRef).ToHashSet(StringComparer.Ordinal);
            var publishedById=child.Entities.ToDictionary(e=>e.MapEntityRef);
            var reviewedClosure=new HashSet<string>();
            foreach(var decision in decisions)
                foreach(var reference in decision.MapEntityRefs)
                    for(var node=publishedById.GetValueOrDefault(reference);node!=null && reviewedClosure.Add(node.MapEntityRef);
                        node=publishedById.GetValueOrDefault(node.ParentEntityRef)) { }
            Need(childEntityIds.All(id=>priorIds.Contains(id) || reviewedClosure.Contains(id)),
                "The published recording contains an unreviewed new entity.");
            Need(child.Immutable && child.NotAuthorization && child.ParentRevisionRefs.Contains(parent.MapRevisionRef) &&
                child.Sources.Count==parent.Sources.Count+1 && parent.Sources.All(s=>child.Sources.Contains(s)) &&
                parent.Entities.All(e=>childEntityIds.Contains(e.MapEntityRef)) &&
                child.CanonicalPayloadHash==UiMapRevisionIntegrity.Hash(child),"Published child lost its parent, prior sources, or integrity.");
            service.SetLibraryReadiness(new SetMapLibraryReadinessRequest {RequestId=Guid.NewGuid().ToString("N"),Ready=true,
                ChangedBy="MapLock supervised Recorder review",Entry=new MapLibraryEntry {MapDraftRef=draft.MapDraftRef,MappingSessionRef=session.MappingSessionRef}});
            result=new(parent.MapRevisionRef,child.MapRevisionRef,added.SourceObservationSetRef,scene.EpisodeId,added.SourcePayloadHash,
                manifest.WindowObject,validation.ValidationRunRef,decisions);
        });
        File.Copy(archivePath,Path.Combine(dir,"child-publications.zip"),false);
        using(var output=ZipFile.Open(Path.Combine(dir,"child-publications.zip"),ZipArchiveMode.Update))
        {
            var index=output.GetEntry("sources.json")!; Dictionary<string,string> files;
            using(var stream=index.Open())files=JsonSerializer.Deserialize<Dictionary<string,string>>(stream,Json)!;
            index.Delete();var name=manifest.SnapshotSha256+".pb";Need(output.GetEntry(name)==null,"Duplicate Recorder publication member.");
            files.Add(result!.SourceRef,name);
            using(var stream=output.CreateEntry(name,CompressionLevel.Fastest).Open())
                new GetPublicationResponse {Snapshot=new SnapshotPublication{WorldStateSnapshot=scene}}.WriteTo(stream);
            using(var stream=output.CreateEntry("sources.json").Open())JsonSerializer.Serialize(stream,files,Json);
        }
        return new(){RecorderPublication=result};
    }

    private static Dictionary<string,IReadOnlyDictionary<string,WorldObject>> ReadRetained(ZipArchive archive,UiMapRevision parent)
    {
        var index=archive.GetEntry("sources.json") ?? throw new InvalidDataException("Missing source ledger.");
        Need(index.Length<=4<<20 && archive.Entries.Select(e=>e.FullName).Distinct().Count()==archive.Entries.Count,"Invalid Recorder archive index.");
        Dictionary<string,string> refs;using(var stream=index.Open())refs=JsonSerializer.Deserialize<Dictionary<string,string>>(stream,Json)!;
        Need(refs.Count==parent.Sources.Count && archive.Entries.Count==refs.Values.Distinct().Count()+1,"Recorder archive membership differs from the parent.");
        var records=new Dictionary<string,IReadOnlyDictionary<string,WorldObject>>();
        foreach(var src in parent.Sources)
        {
            Need(refs.TryGetValue(src.SourceObservationSetRef,out var name) && name==Path.GetFileName(name) && name!="sources.json","Unknown retained Recorder source.");
            var entry=archive.GetEntry(name!) ?? throw new InvalidDataException("Missing retained publication.");
            Need(entry.Length<=128<<20,"Oversize retained Recorder publication.");
            using var data=entry.Open();var publication=GetPublicationResponse.Parser.ParseFrom(data);
            IMessage payload=src.AcquisitionSemantic==AcquisitionSemantic.AcquisitionSnapshot ? publication.Snapshot.WorldStateSnapshot : publication.Survey;
            Need(Hash(payload.ToByteArray())==src.SourcePayloadHash,"Parent Recorder publication payload differs.");
            var scene=publication.Snapshot!=null ? publication.Snapshot.WorldStateSnapshot.WorldObjects.AsEnumerable() : publication.Survey.WorldObjects.Select(o=>o.WorldObject);
            records.Add(src.SourceObservationSetRef,scene.ToDictionary(o=>o.WorldObjectId));
        }
        return records;
    }

    private static CatalogRecorderDecision[] ReviewSelections(UiMapService service,ref UiMapDraft draft,HashSet<string> prior,
        string source,CatalogRecorderControl[] selected)
    {
        var entities=draft.Entities.ToDictionary(e=>e.MapEntityRef);
        var added=draft.Entities.Where(e=>!prior.Contains(e.MapEntityRef)).ToArray();
        var keep=new HashSet<string>();
        var decisions=selected.Select(option=>{
            var ids=option.ObjectIds.ToHashSet();
            var chosen=entities.Values.Where(e=>e.EntityKind==MapEntityKind.MapControl && e.ReviewState!=ReviewState.ReviewRejected &&
                e.EvidenceLinks.Any(l=>l.SourceObservationSetRef==source && ids.Contains(l.SourceObjectRef))).ToArray();
            var retainedObjects=chosen.SelectMany(e=>e.EvidenceLinks.Where(l=>l.SourceObservationSetRef==source && ids.Contains(l.SourceObjectRef)))
                .Select(l=>l.SourceObjectRef).ToHashSet();
            Need(chosen.Length>0 && chosen.All(e=>e.DisplayName==option.Label) && retainedObjects.SetEquals(ids),
                "Selected Recorder object did not produce its enrolled control.");
            foreach(var e in chosen)
                for(MapEntity? n=e;n!=null && keep.Add(n.MapEntityRef);n=entities.GetValueOrDefault(n.ParentEntityRef)) { }
            return new CatalogRecorderDecision(option.Id,option.ObjectIds,chosen.Select(e=>e.MapEntityRef).Order().ToArray());
        }).ToArray();
        var command=new ReviewCommand { RequestId=Guid.NewGuid().ToString("N"),MapDraftRef=draft.MapDraftRef,
            ExpectedEtag=draft.Etag,CommandKind=ReviewCommandKind.ReviewRecordedEntities,SubjectRef=source,
            ReviewedBy="MapLock supervised Recorder review",Reason="Explicit control selection in the enrolled Recorder surface." };
        command.RejectedEntityRoots.AddRange(added.Where(e=>!keep.Contains(e.MapEntityRef) &&
            (prior.Contains(e.ParentEntityRef)||keep.Contains(e.ParentEntityRef))).Select(e=>e.MapEntityRef));
        command.AcceptedEntityRefs.AddRange(added.Where(e=>keep.Contains(e.MapEntityRef)).Select(e=>e.MapEntityRef));
        if(command.AcceptedEntityRefs.Count+command.RejectedEntityRoots.Count>0)
            draft=service.ApplyReviewCommand(command).Draft;
        return decisions;
    }
}
