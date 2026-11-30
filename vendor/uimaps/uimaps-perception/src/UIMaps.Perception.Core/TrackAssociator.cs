using UIMaps.Protocol.V1;

namespace UIMaps.Perception.Core;

public sealed class TrackAssociator(AssociationPolicyV1 policy)
{
    public IReadOnlyList<Track> Associate(IReadOnlyList<WorldObject> current, WorldStateSnapshot? previous)
    {
        var tracks = new List<Track>();
        var previousObjects = previous?.WorldObjects.ToList() ?? [];
        var currentByWorldId = current.ToDictionary(x => x.WorldObjectId, StringComparer.Ordinal);
        var previousByWorldId = previousObjects.ToDictionary(x => x.WorldObjectId, StringComparer.Ordinal);
        var assignedPrevious = new HashSet<string>(StringComparer.Ordinal);
        var currentWorldToTrack = new Dictionary<string, string>(StringComparer.Ordinal);
        var providerIds = new Dictionary<WorldObject, string?>(ReferenceEqualityComparer.Instance);
        foreach (var value in current) providerIds[value] = ProviderIdentity(value, currentByWorldId);
        foreach (var value in previousObjects) providerIds[value] = ProviderIdentity(value, previousByWorldId);
        var currentProviderIds = current.Select(value => providerIds[value]).Where(id => id is not null)
            .GroupBy(id => id!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var previousProviderIds = previousObjects.Select(value => providerIds[value]).Where(id => id is not null)
            .GroupBy(id => id!, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        foreach (var value in current.OrderBy(ObjectDepth))
        {
            var parentTrack = currentWorldToTrack.GetValueOrDefault(value.ParentWorldObjectId);
            var providerId = providerIds[value];
            var duplicateProviderIdentity = providerId is not null
                && (currentProviderIds[providerId] > 1 || previousProviderIds.GetValueOrDefault(providerId) > 1);
            var candidates = previousObjects
                .Where(x => !assignedPrevious.Contains(x.WorldObjectId))
                .Where(x => CompatibleScope(value, x))
                // Positive UIA identities distinguish overlapping Ribbon panes.
                // Never alias two different provider IDs in one process/window.
                // A current positive identity must not inherit an uncertain
                // history from a prior capture that lacked provider identity.
                // Start a new track instead; duplicate positive IDs still fail.
                .Where(x => providerId is null || providerIds[x] == providerId && CompatibleProviderTraits(value, x))
                .Select(x => (Object: x, Result: policy.Score(value, NormalizePreviousParent(x, previousByWorldId), parentTrack)))
                .Where(x => x.Result.Score > int.MinValue)
                .OrderByDescending(x => x.Result.Score)
                .ToList();

            if (providerId is not null && !duplicateProviderIdentity)
            {
                var exact = candidates.Where(c => providerIds[c.Object] == providerId).ToArray();
                if (exact.Length == 1)
                    candidates = [(exact[0].Object, (100, (IReadOnlyList<string>)["same_scoped_uia_runtime_identity"]))];
            }

            Track track;
            if (!duplicateProviderIdentity && candidates.Count > 0 && policy.IsConfident(candidates[0].Result.Score, candidates.Count > 1 ? candidates[1].Result.Score : null))
            {
                var matched = candidates[0].Object;
                var trackId = string.IsNullOrWhiteSpace(matched.TrackId) ? Guid.NewGuid().ToString("N") : matched.TrackId;
                value.TrackId = trackId;
                assignedPrevious.Add(matched.WorldObjectId);
                track = CreateTrack(value, trackId, matched.WorldObjectId, AssociationState.Matched, candidates[0].Result.Evidence, candidates[0].Result.Score / 100d);
            }
            else if (duplicateProviderIdentity || candidates.Count > 1 && candidates[0].Result.Score >= 30 && candidates[0].Result.Score - candidates[1].Result.Score < 15)
            {
                value.TrackId = Guid.NewGuid().ToString("N");
                value.Health.State = HealthState.Partial;
                value.Health.Issues.Add(new HealthIssue { State = HealthState.IdentityAmbiguous, Code = "PERCEPTION_IDENTITY_AMBIGUOUS", SafeMessage = "Multiple current or prior objects were plausible association candidates.", Source = "track_associator" });
                track = CreateTrack(value, value.TrackId, string.Empty, AssociationState.Ambiguous, ["multiple_close_candidates"], 0);
            }
            else
            {
                value.TrackId = Guid.NewGuid().ToString("N");
                track = CreateTrack(value, value.TrackId, string.Empty, AssociationState.New, ["no_confident_prior_match"], 0);
            }
            currentWorldToTrack[value.WorldObjectId] = value.TrackId;
            tracks.Add(track);
        }
        return tracks;
    }

    private static string? ProviderIdentity(WorldObject value, IReadOnlyDictionary<string, WorldObject> frame)
    {
        if (value.ObjectKind != WorldObjectKind.AccessibilityElement || value.ProcessInstanceEvidence.Length == 0 ||
            value.WindowScopeRef.Length == 0) return null;
        var runtime = Property(value, "runtimeIdentityEvidence");
        var provider = Property(value, "providerId");
        if (provider != "uia" || runtime.Length == 0) return null;

        // A native owner traversal can also report an owned dialog's complete subtree.
        // Both sightings are presented in the dialog, but belong to different recorded queries.
        var reportedScope = Property(value, "windowScopeRef");
        if (reportedScope.Length > 0 && Property(value, "sourceAccessibilityEvidenceId").Length > 0 &&
            Property(value, "reportedWindowEvidenceId").Length > 0 && runtime == Property(value, "runtimeId") &&
            runtime.Split(',') is { Length: >= 2 } parts && parts.All(part => int.TryParse(part,
                System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out _)) &&
            frame.TryGetValue(Property(value, "sceneReportedSurfaceRef"), out var reported) &&
            frame.TryGetValue(Property(value, "sceneOwnerSurfaceRef"), out var presented) &&
            IsNativeSurface(reported, value.ProcessInstanceEvidence, reportedScope) &&
            IsNativeSurface(presented, value.ProcessInstanceEvidence, value.WindowScopeRef) &&
            Property(reported, "rootOwnerWindowHandleEvidence") == Property(presented, "rootOwnerWindowHandleEvidence"))
        {
            // Keep duplicate IDs ambiguous even if their names, roles, or geometry differ.
            return System.Text.Json.JsonSerializer.Serialize(new[] { "uia-recorded-query", value.ProcessInstanceEvidence,
                value.WindowScopeRef, reportedScope, runtime });
        }

        var nativeClass = Property(value, "className");
        if (nativeClass.Length == 0) return null;
        return System.Text.Json.JsonSerializer.Serialize(new[] { value.ProcessInstanceEvidence, value.WindowScopeRef, provider,
            runtime, nativeClass, value.Role });
    }

    private static bool IsNativeSurface(WorldObject surface, string process, string scope) =>
        surface.ObjectKind == WorldObjectKind.WindowObject && surface.ProcessInstanceEvidence == process &&
        surface.WindowScopeRef == scope && long.TryParse(Property(surface, "windowHandleEvidence"), out var handle) &&
        handle > 0 && long.TryParse(Property(surface, "rootOwnerWindowHandleEvidence"), out var root) && root > 0;

    private static bool CompatibleProviderTraits(WorldObject current, WorldObject previous)
    {
        static bool Compatible(string a, string b) => a.Length == 0 || b.Length == 0 || a == b;
        return Compatible(Property(current, "className"), Property(previous, "className")) &&
            Compatible(Property(current, "controlType"), Property(previous, "controlType"));
    }

    private static string Property(WorldObject value, string key) => SurfaceSceneReconstructor.Property(value, key);

    private static bool CompatibleScope(WorldObject current, WorldObject previous)
    {
        var sceneKey = current.ObjectKind == WorldObjectKind.WindowObject ? "sceneSurfaceKey" : "sceneOwnerSurfaceKey";
        var currentScene = SurfaceSceneReconstructor.Property(current, sceneKey);
        var previousScene = SurfaceSceneReconstructor.Property(previous, sceneKey);
        if (currentScene.Length > 0 && previousScene.Length > 0 && currentScene != previousScene) return false;
        if (!string.IsNullOrWhiteSpace(current.DisplayId) && !string.IsNullOrWhiteSpace(previous.DisplayId) && current.DisplayId != previous.DisplayId) return false;
        if (!string.IsNullOrWhiteSpace(current.ProcessInstanceEvidence) && !string.IsNullOrWhiteSpace(previous.ProcessInstanceEvidence) && current.ProcessInstanceEvidence != previous.ProcessInstanceEvidence) return false;
        if (!string.IsNullOrWhiteSpace(current.WindowScopeRef) && !string.IsNullOrWhiteSpace(previous.WindowScopeRef) && current.WindowScopeRef != previous.WindowScopeRef) return false;
        return current.ObjectKind == previous.ObjectKind;
    }

    private static WorldObject NormalizePreviousParent(WorldObject value, IReadOnlyDictionary<string, WorldObject> previous)
    {
        var clone = value.Clone();
        if (previous.TryGetValue(value.ParentWorldObjectId, out var parent)) clone.ParentWorldObjectId = parent.TrackId;
        return clone;
    }

    private static int ObjectDepth(WorldObject value) => value.ObjectKind switch
    {
        WorldObjectKind.Display => 0,
        WorldObjectKind.VisualSurface => 1,
        WorldObjectKind.WindowObject => 1,
        _ => 2,
    };

    private static Track CreateTrack(WorldObject value, string trackId, string previousId, AssociationState state, IEnumerable<string> evidence, double confidence)
    {
        var track = new Track
        {
            TrackId = trackId,
            CurrentWorldObjectId = value.WorldObjectId,
            PreviousWorldObjectId = previousId,
            AssociationState = state,
            Confidence = state == AssociationState.Matched
                ? new Confidence { State = ConfidenceState.Computed, Value = Math.Clamp(confidence, 0, 1), Rationale = "AssociationPolicyV1 evidence score" }
                : new Confidence { State = ConfidenceState.NotComputed, Rationale = "No exact association claimed" },
            Health = value.Health.Clone(),
        };
        track.AssociationEvidence.AddRange(evidence);
        return track;
    }
}
