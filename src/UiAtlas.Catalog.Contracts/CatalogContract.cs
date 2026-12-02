namespace UiAtlas.Catalog;

// This versioned JSON boundary intentionally has no MapLock/Protobuf dependencies.
public sealed record CatalogRequest(string Operation, string Root, string? RecordingId = null,
    string? MapId = null, string? DraftRef = null, string? Entry = null, string? SourcePath = null,
    string? Generation = null, int Version = 1, string? KnownCatalogVersion = null,
    string? RevisionRef = null, bool RequireReady = false, string? ProfileId = null, bool IncludeRawWorld = false,
    long? ExpectedReviewRevision = null, string? ExpectedReviewSha256 = null,
    CatalogParameterConfirmation[]? ParameterConfirmations = null, string? ExpectedDraftEtag = null, string[]? IdentityConfirmations = null, string? ExpectedArtifactStamp = null,
    CatalogHeaderSettingsUpdate? HeaderSettingsUpdate = null, CatalogSimulationCaptureRequest? SimulationCapture = null,
    string? SemanticAfter = null, int SemanticLimit = 30, string? ExternalConsumerId = null, string? SemanticFieldId = null,
    CatalogSimulationCaptureRequest? SurfaceCapture = null, string? SurfaceCaptureId = null,
    CatalogMapBuildSettings? BuildSettings = null, bool AllowRetainedForReplay = false, string? FriendlyName = null, string? ExpectedFriendlyName = null)
{
    public string[]? RecordedEntryControls { get; init; }
    public bool IncludeRecordingSources { get; init; }
}
public sealed record CatalogMapBuildSettings(int MaxNodes, int MaxEdges, bool ExperimentalControlIdentity);
public sealed record CatalogRecordingBuild(string RecordingId, string MapId, string IdentityPolicy,
    int LogicalGroups, string[] PublishedRevisions, string PublicationProblem);
public sealed record CatalogRecordingAppend(string RecordingId, string MapId, int AddedObservations,
    int AddedEntities, int RetainedEntities, int PendingReviews, bool AlreadyAttached);
public sealed record CatalogLearnedSurface(string MapId, string MapPath, string RevisionRef, string Detail,
    string CaptureId = "", string Stage = "Ready");
public sealed record CatalogSimulationCaptureRequest(int ProcessId, long ProcessCreatedUtcTicks, long RootWindow);
public sealed record CatalogSimulationCapture(string Directory, string ObservationFile, CatalogEvidenceFile[] Files);
public sealed record CatalogHeaderSettings(bool Enabled, string Endpoint, string Deployment, bool HasKey,
    string Provider = "local", bool AutoAnalyze = false);
public sealed record CatalogHeaderProvider(string Id, string Model, string Endpoint, string CredentialReference);
// Only transported over redirected stdin to the local settings owner; keys never appear in replies or arguments.
public sealed record CatalogHeaderSettingsUpdate(bool Enabled, string Endpoint, string Deployment, string? ApiKey = null,
    string? Provider = null, bool AutoAnalyze = false, CatalogHeaderProvider[]? Providers = null);
public sealed record CatalogRecording(string Id, DateTimeOffset StartedUtc, string Outcome,
    string ProcessName, int FrameCount, string? MapId, bool Archived = false, string? Stamp = null);
public sealed record CatalogMap(string Id, string Path, string ApplicationGroup, string Generation,
    string Entry, string? Session, string? Draft, string? Revision, bool SummaryOnly = false, CatalogApplicationInfo? Application = null)
{
    public string? FriendlyName { get; init; }
}
public sealed record CatalogApplicationInfo(string ProductName, string Executable, string ApplicationVersion,
    string WindowTitle, string[] RecordingIds, DateTimeOffset? LastRecorded)
{
    public bool Equals(CatalogApplicationInfo? other) => other is not null && ProductName == other.ProductName
        && Executable == other.Executable && ApplicationVersion == other.ApplicationVersion && WindowTitle == other.WindowTitle
        && LastRecorded == other.LastRecorded && (RecordingIds ?? []).SequenceEqual(other.RecordingIds ?? [], StringComparer.Ordinal);
    public override int GetHashCode()
    {
        var hash = new HashCode(); hash.Add(ProductName); hash.Add(Executable); hash.Add(ApplicationVersion); hash.Add(WindowTitle); hash.Add(LastRecorded);
        foreach (var id in RecordingIds ?? []) hash.Add(id, StringComparer.Ordinal);
        return hash.ToHashCode();
    }
}
public sealed record CatalogImportCandidate(string Path, string Kind, long Bytes);
// Full immutable bytes with eligibility observed at this read, never a latest alias.
public sealed record CatalogRevision(string RevisionRef, string CanonicalPayloadHash, string Payload,
    string MapId, string Generation, string Entry, bool Ready, bool Archived, string ReadAtUtc, int Version = 1);
// NativeOriginEpisodeId is the captured episode itself, or the native base of a recorded popup delta.
public sealed record CatalogRecordingSource(string SourceRef, string RecordingId, string BundleSha256, string? NativeOriginEpisodeId = null);
public sealed record CatalogRevisionRecordings(string MapId, string Revision, string Generation, CatalogRecordingSource[] Sources)
{
    public string[] SingleClickEventRefs { get; init; } = [];
}
// Fresh eligibility of an integrity-checked immutable revision, without retransmitting its bytes.
public sealed record CatalogRevisionEligibility(string RevisionRef, string CanonicalPayloadHash,
    string MapId, string Generation, bool Ready, bool Archived, string ReadAtUtc, int Version = 1);
// A wire-state fact alone cannot authorize dispatch. It is useful only when the consumer
// compares it to the exact bytes of a previously canonically verified revision.
public sealed record CatalogRevisionWireState(string RevisionRef, string WireSha256,
    string MapId, string Generation, bool Ready, bool Archived, int Version = 1);
// Original canonical source payloads whose hashes are embedded in the revision.
// PayloadKind is "snapshot" (WorldStateSnapshot) or "survey" (SurveyScenePublication).
public sealed record CatalogRawWorldSource(string SourceObservationSetRef, string PayloadKind, string PayloadSha256, string Payload);
// Accepted scalar decisions, compiled against this exact revision and its original
// source objects. A rule varies one property (or one bounded part of a name).
public sealed record CatalogParameterRule(string ProposalId, string SourceFingerprint, string ParameterName,
    string TargetEntityRef, string SourceObservationSetRef, string SourcePayloadSha256,
    string OriginWorldObjectRef, string WorldObjectRef, string PropertyName, string ExpectedValue,
    string Prefix = "", string Suffix = "");
public sealed record CatalogParameterPolicy(int Version, string MapRevisionRef, string MapPayloadSha256,
    long ReviewRevision, string ReviewSha256, CatalogParameterRule[] Rules);
public sealed record CatalogParameterCandidate(string ProposalId, string SourceFingerprint, string ParameterName,
    string DisplayName, string PropertyName, string Scope, string Evidence, int EquivalentControlCount = 1);
public sealed record CatalogParameterConfirmation(string ProposalId, string SourceFingerprint, string Note);
// Current authoring suggestions for comparison only. Preview must never be admitted
// as an accepted matching policy or substituted into a saved analysis.
public sealed record CatalogParameterReview(string MapId, string Generation, CatalogParameterPolicy Accepted,
    CatalogParameterPolicy Preview, CatalogParameterCandidate[] Candidates, int ReusedParameterCount = 0);
public sealed record CatalogIdentityCandidate(string Fingerprint, string CanonicalRef, string[] Members, string Label, string Evidence);
public sealed record CatalogIdentityReview(string MapId, string Generation, string RevisionRef, string DraftRef, string DraftEtag, CatalogIdentityCandidate[] Candidates);
public sealed record CatalogFieldCapability(string Control, string Access, string Caption)
{
    public string[]? EnabledSources { get; init; }
    // A visible, enabled occurrence of a recorded field. This is not a writable capability.
    public string[]? EntryLocationSources { get; init; }
}
public sealed record CatalogFieldCapabilities(string MapId, string Generation, string Revision, CatalogFieldCapability[] Fields);

public sealed record CatalogReply
{
    public CatalogFieldCapabilities? FieldCapabilities { get; init; }
    public CatalogSurfaceObservations? SurfaceObservations { get; init; }
    public CatalogLearnedSurface? LearnedSurface { get; init; }
    public CatalogSemanticPage? SemanticSource { get; init; }
    public CatalogExternalReference? ExternalReference { get; init; }
    public CatalogRetainedFieldInspection? RetainedField { get; init; }
    public CatalogSimulationEvidence? SimulationEvidence { get; init; }
    public CatalogSimulationCapture? SimulationCapture { get; init; }
    public CatalogHeaderSettings? HeaderSettings { get; init; }
    public int Version { get; init; } = 1;
    public bool Success { get; init; } = true;
    public string Message { get; init; } = "";
    public string Root { get; init; } = "";
    public CatalogRecording[] Recordings { get; init; } = [];
    public CatalogMap[] Maps { get; init; } = [];
    public string? CatalogVersion { get; init; }
    public bool NotModified { get; init; }
    public CatalogImportCandidate[] Imports { get; init; } = [];
    public string? Revision { get; init; }
    public CatalogRevision? ExactRevision { get; init; }
    public CatalogRevisionRecordings? RecordingSources { get; init; }
    public CatalogRevisionEligibility? RevisionEligibility { get; init; }
    public CatalogRevisionWireState? RevisionWireState { get; init; }
    public CatalogRawWorldSource[] RawWorldSources { get; init; } = [];
    public int RawWorldContractVersion { get; init; }
    public CatalogParameterPolicy? Parameterization { get; init; }
    public CatalogParameterReview? ParameterReview { get; init; }
    public CatalogIdentityReview? IdentityReview { get; init; }
    public string? IdentityRevisionRef { get; init; }
    public string? CaptureRequest { get; init; }
    public string? MapId { get; init; }
    public int Nodes { get; init; }
    public int Edges { get; init; }
    public CatalogMapBuildSettings? BuildSettings { get; init; }
    public CatalogRecordingBuild? RecordingBuild { get; init; }
    public CatalogRecordingAppend? RecordingAppend { get; init; }
    public string? PreviewPng { get; init; }
}
// Local immutable export. Paths are relative to Directory; originals never become AI inputs implicitly.
public sealed record CatalogEvidenceFile(string Path, string Sha256, long Bytes, string Kind);
public sealed record CatalogSimulationObservation(string SourceRef, string BundleId, long Frame,
    string ObservationFile, string? EpisodeFile, string[] ImageFiles, string[] Gaps);
public sealed record CatalogSimulationEvidence(string Directory, string MapId, string RevisionRef,
    string RevisionHash, string Generation, CatalogSimulationObservation[] Observations,
    CatalogEvidenceFile[] Files, string[] Gaps, string Format = "atlas-simulation-evidence/1");
public static class AtlasCatalogLocation
{
    public static string Resolve(string? root = null) => Path.GetFullPath(root
        ?? Environment.GetEnvironmentVariable("UI-ATLAS_DATA_HOME")
        ?? Path.Combine((Environment.GetEnvironmentVariable("UIMAPS_LOCAL_DATA") ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)), "UiAtlas", "Core"));
}
