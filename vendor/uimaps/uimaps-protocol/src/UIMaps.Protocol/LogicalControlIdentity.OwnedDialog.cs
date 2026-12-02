using UIMaps.Protocol.V1;

namespace UIMaps.Protocol;

public static partial class LogicalControlIdentity
{
    // The traversal root belongs to this observation. Cross-opening lookup
    // uses a named, native-owned surface and the complete path under it.
    public static Description? DescribeOwnedDialog(string executable, Description ordinary, IReadOnlyList<WorldObject> path)
        => DescribeOwnedDialog(executable, ordinary, path, null, out _);

    public static Description? DescribeOwnedDialog(string executable, Description ordinary, IReadOnlyList<WorldObject> path,
        IReadOnlyDictionary<string, WorldObject>? objects, out WorldObject[] witnesses)
    {
        witnesses = [];
        if (objects is not null && path.Count > 0 && path[0].Name.Length == 0)
            return DescribeUntitledDialog(executable, ordinary, path, objects, out witnesses);
        if (ordinary.Parts.Length < 2 || !HasOwnedDialogBoundary(path)) return null;
        var owner = path[0];
        var window = path[1];
        var title = Normalize(owner.Name);
        var cls = Property(owner, "className");
        var application = WindowsExecutableIdentity.ProcessName(executable);
        var observedApplications = owner.ProcessEvidence.Concat(owner.Properties)
            .Where(p => p.Key == "processName" && !string.IsNullOrWhiteSpace(p.Value))
            .Select(p => WindowsExecutableIdentity.ProcessName(p.Value))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (application.Length == 0 || observedApplications.Length != 1
            || !application.Equals(observedApplications[0], StringComparison.OrdinalIgnoreCase)) return null;

        var parts = ordinary.Parts;
        if (parts[0].Original != owner && parts[0].Original != window || Reviewed(parts[0])) return null;
        var leaf = parts[^1];
        var hasName = leaf.Name.Length > 0 && leaf.Variable is "" or "reviewed-stable";
        if (!hasName && leaf.Locator.Length == 0) return null;
        var start = parts[0].Original == owner ? 2 : 1;
        var containers = parts.Skip(start).SkipLast(1).ToArray();
        var compound = containers.Length > 0 && containers[^1].Type == "combobox" &&
            leaf.Type == "edit" && hasName && objects is not null &&
            CompoundEditWitnesses(path, objects, out witnesses);
        if ((compound ? containers.SkipLast(1) : containers).Any(p => p.Type is not ("" or "group" or "pane" or "custom" or "tab" or "tabitem" or "list" or "panel")))
            return null;
        var eligible = compound || leaf.Type switch
        {
            "button" or "checkbox" or "radiobutton" or "togglebutton" => true,
            "listitem" => hasName && containers.LastOrDefault()?.Type == "list",
            // An editable control can expose its current value as its Name.
            // A stable locator or a matching named field group supplies a label.
            "combobox" or "edit" or "textbox" => leaf.Locator.Length > 0
                || hasName && containers.LastOrDefault() is { Name.Length: > 0 } group
                && group.Name == leaf.Name && group.Variable is "" or "reviewed-stable",
            _ => false
        };
        // A provider may use a separate static caption for a field in an
        // unnamed row. Require the complete two-child row in this very report.
        if (!eligible && hasName && leaf.Type is "edit" or "textbox" && objects is not null
            && SiblingFieldLabel(path, objects) is { } label)
        {
            eligible = true;
            witnesses = [label];
        }
        if (!eligible) return null;
        var scoped = (Part[])parts.Clone();
        scoped[0] = parts[0] with { Type = "owned-dialog", Class = Normalize(cls), Name = title, Variable = "" };
        return new(scoped, Signature(executable, scoped), ordinary.SurfaceSignature);
    }

    private static WorldObject? SiblingFieldLabel(IReadOnlyList<WorldObject> path, IReadOnlyDictionary<string, WorldObject> objects)
    {
        var field = path[^1];
        var row = path[^2];
        if (Property(field, "providerId") != "uia" || !Property(field, "isPassword").Equals("false", StringComparison.OrdinalIgnoreCase)
            || !Property(field, "supportedPatterns").Split('|').Contains("ValuePatternIdentifiers.Pattern")
            || Property(row, "childCountObserved") != "2" || Property(row, "childCountIncluded") != "2") return null;
        var peers = objects.Values.Where(n => n.WorldObjectId != field.WorldObjectId && Parent(n) == row.WorldObjectId).Take(2).ToArray();
        if (peers is not [var label] || label.ObjectKind != WorldObjectKind.AccessibilityElement
            || label.ProcessInstanceEvidence != field.ProcessInstanceEvidence || Property(label, "providerId") != "uia"
            || Normalize(Property(label, "controlType")) != "text" || Normalize(label.Role) != "text"
            || Normalize(label.Name) != Normalize(field.Name) || Property(label, "valueEvidence").Length > 0
            || !Property(label, "isPassword").Equals("false", StringComparison.OrdinalIgnoreCase)
            || Property(label, "supportedPatterns").Split('|').Any(p => p is "InvokePatternIdentifiers.Pattern" or "ValuePatternIdentifiers.Pattern")
            || Property(label, "sceneOwnerSurfaceRef") != Property(field, "sceneOwnerSurfaceRef")
            || Property(label, "sceneReportedSurfaceRef") != Property(field, "sceneReportedSurfaceRef")
            || label.Health?.State is not (HealthState.Complete or HealthState.Partial)
            || !Property(label, "isOffscreen").Equals("false", StringComparison.OrdinalIgnoreCase)) return null;
        return label;
    }

    public static bool IsDirectDialogReport(IReadOnlyList<WorldObject> path) => HasOwnedDialogBoundary(path, allowUntitled: true)
        && path.Skip(1).All(n => Property(n, "sceneReportedSurfaceRef") == path[0].WorldObjectId
            && Property(n, "sceneOwnerReason") == "nearest-direct-native-surface");

    private static bool HasOwnedDialogBoundary(IReadOnlyList<WorldObject> path, bool allowUntitled = false)
    {
        if (path.Count < 3) return false;
        var owner = path[0];
        var window = path[1];
        var cls = Property(owner, "className");
        var handle = Property(owner, "windowHandleEvidence");
        if (owner.ObjectKind != WorldObjectKind.WindowObject || owner.WorldObjectId.Length == 0
            || !allowUntitled && Normalize(owner.Name).Length == 0 || cls.Length == 0 || owner.ProcessInstanceEvidence.Length == 0
            || !long.TryParse(handle, out var native) || native <= 0
            || !long.TryParse(Property(owner, "ownerWindowHandleEvidence"), out var parent) || parent <= 0 || parent == native
            || !Property(owner, "isOwnedWindow").Equals("true", StringComparison.OrdinalIgnoreCase)
            || window.Name != owner.Name || Property(window, "nativeWindowHandleEvidence") != handle
            || Normalize(Property(window, "controlType")) != "window") return false;
        var provider = Property(window, "providerId");
        if (!(provider == "uia" && Normalize(window.Role) == "window" && Property(window, "className") == cls
            || provider == "msaa" && window.Role == "MSAA.Role9")) return false;
        for (var i = 1; i < path.Count; i++)
        {
            var node = path[i];
            if (node.ObjectKind != WorldObjectKind.AccessibilityElement || node.ProcessInstanceEvidence != owner.ProcessInstanceEvidence
                || Parent(node) != path[i - 1].WorldObjectId || Property(node, "providerId") != provider
                || Property(node, "sceneOwnerSurfaceRef") != owner.WorldObjectId
                || i > 1 && Normalize(Property(node, "controlType")) == "window") return false;
        }
        return true;
    }
}
