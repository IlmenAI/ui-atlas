using System.Text.Json;
using UIMaps.Protocol.V1;

namespace UIMaps.Protocol;

public static partial class LogicalControlIdentity
{
    // Two commands and independent, visible message text distinguish a native
    // decision dialog even when the application's top-level caption is empty.
    private static Description? DescribeUntitledDialog(string executable, Description ordinary,
        IReadOnlyList<WorldObject> path, IReadOnlyDictionary<string, WorldObject> objects, out WorldObject[] witnesses)
    {
        witnesses = [];
        if (ordinary.Parts.Length < 2 || !HasOwnedDialogBoundary(path, allowUntitled: true)) return null;
        var owner = path[0];
        var leaf = ordinary.Parts[^1];
        if (owner.Name.Length != 0 || leaf.Type != "button" || leaf.Name.Length == 0 ||
            leaf.Variable is not ("" or "reviewed-stable") || leaf.Locator.Length != 0 ||
            Property(leaf.Original, "providerId") != "uia" || !IsDirectDialogReport(path))
            return null;
        var processes = owner.Properties.Concat(owner.ProcessEvidence).Where(p => p.Key == "processName" && p.Value.Length > 0)
            .Select(p => WindowsExecutableIdentity.ProcessName(p.Value)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (processes.Length != 1 || !processes[0].Equals(WindowsExecutableIdentity.ProcessName(executable),
            StringComparison.OrdinalIgnoreCase)) return null;
        var container = Parent(leaf.Original);
        if (container.Length == 0 || !objects.TryGetValue(container, out var parent) ||
            Normalize(Property(parent, "controlType")) is not ("" or "group" or "pane" or "custom" or "panel") ||
            !int.TryParse(Property(parent, "childCountObserved"), out var observed) || observed < 2 ||
            !int.TryParse(Property(parent, "childCountIncluded"), out var included) || included != observed)
            return null;

        var nodes = objects.Values.Where(n => n.ObjectKind == WorldObjectKind.AccessibilityElement &&
            n.ProcessInstanceEvidence == owner.ProcessInstanceEvidence && Property(n, "providerId") == "uia" &&
            Property(n, "sceneReportedSurfaceRef") == owner.WorldObjectId &&
            Property(n, "sceneOwnerSurfaceRef") == owner.WorldObjectId &&
            Property(n, "sceneOwnerReason") == "nearest-direct-native-surface" &&
            n.BoundsPx is { Width: > 0, Height: > 0 } && !string.IsNullOrWhiteSpace(n.Name) &&
            Property(n, "isOffscreen").Equals("false", StringComparison.OrdinalIgnoreCase) &&
            Property(n, "isPassword").Equals("false", StringComparison.OrdinalIgnoreCase)).ToArray();
        var buttons = nodes.Where(n => Parent(n) == container && Normalize(Property(n, "controlType")) == "button" &&
            Property(n, "supportedPatterns").Split('|').Contains("InvokePatternIdentifiers.Pattern")).ToArray();
        if (buttons.Length < 2 || !buttons.Contains(leaf.Original) ||
            buttons.Select(n => Normalize(n.Name)).Distinct(StringComparer.Ordinal).Count() != buttons.Length)
            return null;
        var labels = nodes.Where(n => Normalize(Property(n, "controlType")) == "text" &&
            Normalize(n.Role) == "text" && string.IsNullOrEmpty(Property(n, "valueEvidence")) &&
            Property(n, "supportedPatterns").Split('|', StringSplitOptions.RemoveEmptyEntries).All(p => p is
                "TextPatternIdentifiers.Pattern" or "TextPattern2Identifiers.Pattern" or "LegacyIAccessiblePatternIdentifiers.Pattern")).ToArray();
        if (labels.Length == 0) return null;

        var pathNodes = path.Select(n => n.WorldObjectId).ToHashSet(StringComparer.Ordinal);
        var evidence = new Dictionary<string, WorldObject>(StringComparer.Ordinal);
        foreach (var witness in buttons.Concat(labels))
        {
            var ancestry = Path(witness, objects);
            if (ancestry.Length < 3 || ancestry[0].WorldObjectId != owner.WorldObjectId ||
                !IsDirectDialogReport(ancestry)) return null;
            foreach (var node in ancestry.Where(n => !pathNodes.Contains(n.WorldObjectId)))
                evidence.TryAdd(node.WorldObjectId, node);
        }
        witnesses = evidence.Values.ToArray();
        var context = JsonSerializer.Serialize(new {
            text = labels.Select(n => Normalize(n.Name)).Order(StringComparer.Ordinal).ToArray(),
            buttons = buttons.Select(n => Normalize(n.Name)).Order(StringComparer.Ordinal).ToArray()
        });
        var parts = (Part[])ordinary.Parts.Clone();
        parts[0] = parts[0] with { Type = "owned-dialog", Class = Normalize(Property(owner, "className")),
            Name = Id(context), Variable = "" };
        return new(parts, Signature(executable, parts), ordinary.SurfaceSignature);
    }
}
