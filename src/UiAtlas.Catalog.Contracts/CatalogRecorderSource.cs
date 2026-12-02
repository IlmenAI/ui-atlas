namespace UiAtlas.Catalog;

// Written by the host for an already admitted public recording. Worker arguments carry opaque IDs only.
public sealed record CatalogRecorderWorkspace(string CandidateCatalog, string AuthorityCatalog, string SourceStamp, string ParentRevision);
public sealed record CatalogRecorderScope(string Org, string Unit, string App, string SuiteRevision, string TargetId,
    string MapId, string Generation, string ParentRevision);
public sealed record CatalogRecorderControl(string Id, string Label, string Provider, string Role, string[] ObjectIds);
public sealed record CatalogRecorderManifest(CatalogRecorderScope Scope, string EpisodeId, string EpisodeSha256,
    string SnapshotSha256, string ParentArchiveSha256, string ApplicationRef, string Executable, string WindowObject, long Window, long Owner,
    int ProcessId, string ProcessInstance, string Surface, CatalogRecorderControl[] Controls);
public sealed record CatalogRecorderDecision(string Option, string[] SourceObjectIds, string[] MapEntityRefs);
public sealed record CatalogRecorderPublication(string ParentRevision, string Revision, string SourceRef, string EpisodeId,
    string SnapshotSha256, string WindowObject, string ValidationRef, CatalogRecorderDecision[] Decisions);
