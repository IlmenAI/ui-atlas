using System.Text.Json;
using UIMaps.Protocol.V1;
using static UIMaps.Protocol.LogicalControlIdentity;

namespace UIMaps.Protocol;

/// <summary>Identifies the authoritative direct UIA view of an independently
/// enumerated owned window. Applies only within one source capture.</summary>
public static class DialogTraversalEvidence
{
    private sealed record Report(WorldObject[] Path, string Query)
    {
        internal WorldObject Leaf => Path[^1];
        internal bool Direct => Query == Path[0].WorldObjectId;
    }

    public sealed class Index
    {
        private readonly Dictionary<string, string> primary = new(StringComparer.Ordinal);

        public Index(IReadOnlyDictionary<string, WorldObject> objects)
        {
            var reports = new List<Report>();
            var nativeWindows = objects.Values.Where(n => n.ObjectKind == WorldObjectKind.WindowObject).ToArray();
            var owned = nativeWindows.Where(n => Property(n, "isOwnedWindow").Equals("true", StringComparison.OrdinalIgnoreCase))
                .Select(n => n.WorldObjectId).ToHashSet(StringComparer.Ordinal);
            if (owned.Count == 0) return;
            var uniqueNativeWindows = nativeWindows.GroupBy(n => (n.ProcessInstanceEvidence, Property(n, "windowHandleEvidence")))
                .Where(g => g.Count() == 1).Select(g => g.First().WorldObjectId).ToHashSet(StringComparer.Ordinal);
            foreach (var node in objects.Values)
            {
                if (node.ObjectKind != WorldObjectKind.AccessibilityElement || Property(node, "providerId") != "uia"
                    || !owned.Contains(Property(node, "sceneOwnerSurfaceRef"))) continue;
                var path = Path(node, objects);
                if (path.Length < 3) continue;
                var owner = path[0];
                var boundary = path[1];
                var handle = Property(owner, "windowHandleEvidence");
                var query = Property(node, "sceneReportedSurfaceRef");
                if (!uniqueNativeWindows.Contains(owner.WorldObjectId) || !uniqueNativeWindows.Contains(query)
                    || !long.TryParse(handle, out var hwnd) || hwnd <= 0 || owner.ProcessInstanceEvidence.Length == 0
                    || Property(boundary, "nativeWindowHandleEvidence") != handle || Property(boundary, "controlType") != "Window"
                    || boundary.Name != owner.Name || !objects.TryGetValue(query, out var root)
                    || root.ObjectKind != WorldObjectKind.WindowObject || root.ProcessInstanceEvidence != owner.ProcessInstanceEvidence
                    || path.Skip(1).Any(n => n.ProcessInstanceEvidence != owner.ProcessInstanceEvidence || Property(n, "providerId") != "uia"
                        || Property(n, "sceneOwnerSurfaceRef") != owner.WorldObjectId || Property(n, "sceneReportedSurfaceRef") != query
                        || Property(n, "sceneOwnerReason") != "nearest-direct-native-surface")) continue;
                var rootHandle = Property(root, "windowHandleEvidence");
                if (query != owner.WorldObjectId && (rootHandle.Length == 0 || rootHandle == handle
                    || rootHandle != Property(owner, "ownerWindowHandleEvidence") && rootHandle != Property(owner, "rootOwnerWindowHandleEvidence"))) continue;
                reports.Add(new(path, query));
            }
            if (!reports.Any(r => !r.Direct)) return;
            var children = objects.Values.Where(n => n.ObjectKind == WorldObjectKind.AccessibilityElement)
                .ToLookup(n => (Parent(n), Property(n, "sceneReportedSurfaceRef")));
            foreach (var ownerReports in reports.GroupBy(r => r.Path[0].WorldObjectId))
            {
                if (!ownerReports.Any(r => r.Direct) || !ownerReports.Any(r => !r.Direct)) continue;
                foreach (var group in ownerReports.GroupBy(r => Key(r)))
                {
                    var direct = group.Where(r => r.Direct).Take(2).ToArray();
                    if (direct.Length != 1) continue;
                    var first = direct[0];
                    foreach (var projection in group.Where(r => !r.Direct).GroupBy(r => r.Query))
                    {
                        var candidates = projection.Take(2).ToArray();
                        if (candidates.Length != 1) continue;
                        var other = candidates[0];
                        if (!SameAcquisition(first.Leaf, other.Leaf) || !Compatible(first.Leaf, other.Leaf)) continue;
                        var byId = Property(first.Leaf, "runtimeId").Length > 0;
                        if (byId)
                        {
                            if (!HealthyPath(first) || !HealthyPath(other)) continue;
                        }
                        else if (!CompleteBranch(first, other, children)) continue;
                        primary.Add(other.Leaf.WorldObjectId, first.Leaf.WorldObjectId);
                    }
                }
            }
        }

        public string? PrimaryRef(WorldObject leaf) => primary.GetValueOrDefault(leaf.WorldObjectId);
        public bool IsSecondary(WorldObject leaf) => primary.ContainsKey(leaf.WorldObjectId);
    }

    private static string Key(Report report)
    {
        var id = Property(report.Leaf, "runtimeId");
        if (id.Length != 0) return "uia:" + id;
        return JsonSerializer.Serialize(report.Path.Skip(1).Select(PartKey));
    }

    private static string[] PartKey(WorldObject n) => [n.Role, Property(n, "controlType"), n.Name,
        Property(n, "className"), Property(n, "automationId"), Property(n, "nativeWindowHandleEvidence")];

    private static bool SameAcquisition(WorldObject a, WorldObject b)
    {
        var x = a.Freshness?.SourceInterval;
        var y = b.Freshness?.SourceInterval;
        return a.Lineage is not null && b.Lineage is not null && a.Lineage.SourcePacketIds.Any(b.Lineage.SourcePacketIds.Contains)
            && x is not null && y is not null && x.StartedAtMonotonicTicks > 0 && y.StartedAtMonotonicTicks > 0
            && x.EndedAtMonotonicTicks >= x.StartedAtMonotonicTicks && y.EndedAtMonotonicTicks >= y.StartedAtMonotonicTicks
            && x.StartedAtMonotonicTicks <= y.EndedAtMonotonicTicks && y.StartedAtMonotonicTicks <= x.EndedAtMonotonicTicks;
    }

    private static bool Compatible(WorldObject a, WorldObject b) =>
        PartKey(a).SequenceEqual(PartKey(b)) && a.BoundsPx is { Width: > 0, Height: > 0 } && a.BoundsPx.Equals(b.BoundsPx)
        && new[] { "isEnabled", "isOffscreen", "isPassword", "hasKeyboardFocus", "valueEvidence", "toggleState", "selectionItemIsSelected" }
            .All(key => Property(a, key) == Property(b, key));

    private static bool HealthyPath(Report report) => report.Path.Skip(1).All(n => Healthy(n, report.Path[1]));

    private static bool Healthy(WorldObject n, WorldObject boundary) => n.Health?.State is HealthState.Complete or HealthState.Partial
        && n.Health.Issues.All(i => i.Code != "PERCEPTION_PARENT_UNRESOLVED" && (i.State is HealthState.Complete or HealthState.Partial
            || ReferenceEquals(n, boundary) && i.State == HealthState.IdentityAmbiguous
            && i.Code == "PERCEPTION_IDENTITY_AMBIGUOUS" && i.Source == "track_associator"));

    // Older surveys lack UIA runtime IDs. In that case choose a traversal, not
    // an inferred physical alias. Each step of the branch must have a complete
    // directly observed sibling inventory that agrees in both views.
    private static bool CompleteBranch(Report a, Report b, ILookup<(string, string), WorldObject> children)
    {
        if (a.Path.Length != b.Path.Length) return false;
        for (int i = 1; i < a.Path.Length; i++)
        {
            var x = a.Path[i];
            var y = b.Path[i];
            var xs = children[(x.WorldObjectId, a.Query)].ToArray();
            var ys = children[(y.WorldObjectId, b.Query)].ToArray();
            if (!FullyCounted(x, a.Path[1], xs.Length) || !FullyCounted(y, b.Path[1], ys.Length) || xs.Length != ys.Length) return false;
            var first = xs.Select(n => JsonSerializer.Serialize(PartKey(n))).Order(StringComparer.Ordinal);
            var second = ys.Select(n => JsonSerializer.Serialize(PartKey(n))).Order(StringComparer.Ordinal);
            if (!first.SequenceEqual(second)) return false;
        }
        return true;
    }

    private static bool FullyCounted(WorldObject n, WorldObject boundary, int actual) => Healthy(n, boundary)
        && int.TryParse(Property(n, "childCountObserved"), out var observed) && observed == actual
        && int.TryParse(Property(n, "childCountIncluded"), out var included) && included == actual;
}
