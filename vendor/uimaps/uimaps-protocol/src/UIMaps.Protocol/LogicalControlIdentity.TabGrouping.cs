using UIMaps.Protocol.V1;

namespace UIMaps.Protocol;

public static partial class LogicalControlIdentity
{
    // A tab's literal name identifies a member of one strip. Selection and tab
    // order are current state; neither identifies that member across captures.
    private static bool ScopedTabMember(Description identity, WorldObject[] original)
    {
        if (!IsScopedTabMember(original)) return false;
        var parts = identity.Parts;
        return parts.Length >= 3 && parts[0].Class.Length > 0 && parts[^1].Name.Length > 0
            && parts[^1].Variable is "" or "reviewed-stable"
            && parts.Skip(1).SkipLast(2).Where(Unidentified).All(p => p.Type is "" or "pane" or "group" or "custom");
    }

    public static bool IsScopedTabMember(IReadOnlyList<WorldObject> path)
    {
        if (path.Count < 3) return false;
        var owner = path[0];
        var strip = path[^2];
        var item = path[^1];
        var provider = Property(item, "providerId");
        var handle = Property(owner, "windowHandleEvidence");
        if (owner.ObjectKind != WorldObjectKind.WindowObject || !long.TryParse(handle, out var hwnd) || hwnd <= 0
            || !string.Equals(Property(owner, "isOwnedWindow"), "False", StringComparison.OrdinalIgnoreCase)
            || Property(owner, "rootOwnerWindowHandleEvidence") is { Length: > 0 } root && root != handle
            || owner.ProcessInstanceEvidence.Length == 0 || Property(owner, "className").Length == 0
            || item.Name.Trim().Length == 0 || Parent(item) != strip.WorldObjectId
            || !string.Equals(Property(item, "controlType"), "TabItem", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Property(strip, "controlType"), "Tab", StringComparison.OrdinalIgnoreCase)) return false;

        bool roles = provider switch
        {
            "uia" => Normalize(item.Role) is "tab item" or "tabitem" && Normalize(strip.Role) == "tab",
            "msaa" => item.Role == "MSAA.Role37" && strip.Role == "MSAA.Role60",
            _ => false
        };
        if (!roles) return false;
        // Stop at a different provider window below the native owner, even if a
        // dialog or a neighboring document uses the same strip and tab labels.
        for (var i = 1; i < path.Count; i++)
        {
            var node = path[i];
            if (node.ObjectKind != WorldObjectKind.AccessibilityElement || node.ProcessInstanceEvidence != owner.ProcessInstanceEvidence
                || Property(node, "providerId") != provider || Parent(node) != path[i - 1].WorldObjectId
                || Property(node, "sceneOwnerSurfaceRef") is { Length: > 0 } surface && surface != owner.WorldObjectId
                || Property(node, "sceneReportedSurfaceRef") is { Length: > 0 } report && report != owner.WorldObjectId) return false;
            if (string.Equals(Property(node, "controlType"), "Window", StringComparison.OrdinalIgnoreCase)
                && (i != 1 || Property(node, "nativeWindowHandleEvidence") != handle)) return false;
        }
        return true;
    }
}
