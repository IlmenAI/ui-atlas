using UIMaps.Protocol.V1;

namespace UIMaps.Protocol;

public static partial class LogicalControlIdentity
{
    public const string CompoundFieldLabelEvidence =
        "The separate static caption, named combo and sole edit agree inside the complete named dialog section.";

    private static bool CompoundEditWitnesses(IReadOnlyList<WorldObject> path,
        IReadOnlyDictionary<string, WorldObject> objects, out WorldObject[] witnesses)
    {
        witnesses = [];
        if (path.Count < 7 || !IsDirectDialogReport(path)) return false;
        var surface = path[0];
        var field = path[^1];
        var combo = path[^2];
        var caption = Normalize(field.Name);
        static string Type(WorldObject n) => Normalize(Property(n, "controlType"));
        static bool Flag(WorldObject n, string key, bool expected) =>
            bool.TryParse(Property(n, key), out var value) && value == expected;
        static bool Layout(WorldObject n) => Type(n) is "" or "group" or "pane" or "custom" or "panel";
        static bool Named(WorldObject n) => !string.IsNullOrWhiteSpace(n.Name);
        static bool ValuePattern(WorldObject n) => Property(n, "supportedPatterns").Split('|').Contains("ValuePatternIdentifiers.Pattern");
        static bool Visible(WorldObject n) => Flag(n, "isOffscreen", false) && n.BoundsPx is { Width: > 0, Height: > 0 };
        if (caption.Length == 0 || Normalize(combo.Name) != caption ||
            !ValuePattern(field) || !Flag(field, "isPassword", false) || !Flag(field, "isEnabled", true) ||
            !Visible(field) || !Visible(combo) || !Flag(combo, "isEnabled", true)) return false;

        // A provider can put the combo straight in the caption row or wrap it in
        // transparent single-child layouts. The named section must be its parent.
        var rowIndex = path.Count - 3;
        while (rowIndex > 2 && Layout(path[rowIndex]) && !Named(path[rowIndex]) &&
               Property(path[rowIndex], "childCountObserved") == "1") rowIndex--;
        var row = path[rowIndex];
        var section = path[rowIndex - 1];
        if (!Layout(row) || Named(row) || !Layout(section) || !Named(section) ||
            Normalize(section.Name) == caption || rowIndex <= 2) return false;
        var children = objects.Values.Where(n => n.ObjectKind == WorldObjectKind.AccessibilityElement &&
                Property(n, "providerId") == "uia").ToLookup(Parent);
        var pending = new Stack<WorldObject>();
        var members = new Dictionary<string, WorldObject>(StringComparer.Ordinal);
        pending.Push(section);
        while (pending.TryPop(out var n))
        {
            // Bound retained witness size. A partial row cannot establish the absence
            // of another editor. Count only this provider's real observations.
            if (members.Count >= 64 || !members.TryAdd(n.WorldObjectId, n) ||
                n.ProcessInstanceEvidence != surface.ProcessInstanceEvidence ||
                Property(n, "sceneOwnerSurfaceRef") != surface.WorldObjectId ||
                Property(n, "sceneReportedSurfaceRef") != surface.WorldObjectId ||
                Property(n, "sceneOwnerReason") != "nearest-direct-native-surface" ||
                n.Health?.State is not (HealthState.Complete or HealthState.Partial) ||
                !int.TryParse(Property(n, "childCountObserved"), out var observed) ||
                !int.TryParse(Property(n, "childCountIncluded"), out var included) ||
                observed != included || observed != children[n.WorldObjectId].Count() &&
                !SourceChildInventory.Covers(n, children[n.WorldObjectId], observed)) return false;
            foreach (var child in children[n.WorldObjectId]) pending.Push(child);
        }
        if (members.Values.Count(n => Type(n) == "edit") != 1 || !members.ContainsKey(field.WorldObjectId) ||
            children[combo.WorldObjectId].ToArray() is not [var childEdit] || childEdit != field) return false;
        var labels = children[row.WorldObjectId].Where(n => Type(n) == "text" && Normalize(n.Role) == "text" &&
            Normalize(n.Name) == caption).Take(2).ToArray();
        if (labels is not [var label] || !Visible(label) || !Flag(label, "isPassword", false) ||
            Property(label, "valueEvidence").Length != 0 || Property(label, "supportedPatterns").Split('|')
                .Any(p => p is "ValuePatternIdentifiers.Pattern" or "InvokePatternIdentifiers.Pattern")) return false;
        var inPath = path.Select(n => n.WorldObjectId).ToHashSet(StringComparer.Ordinal);
        witnesses = members.Values.Where(n => !inPath.Contains(n.WorldObjectId)).ToArray();
        return true;
    }
}
