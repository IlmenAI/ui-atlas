using UIMaps.Protocol.V1;
using UIMaps.Protocol.V3;

namespace UIMaps.Protocol;

public static partial class LogicalControlIdentity
{
    private static bool Unidentified(Part part) => part.Name.Length == 0 && part.Locator.Length == 0 && part.Class.Length == 0;

    // The complete path remains the exact key. A layout node can contribute
    // its role and position without having a stable name or locator of its own.
    private static bool ScopedCommand(Description identity, WorldObject[] original)
    {
        var parts = identity.Parts;
        if (parts.Length < 3 || parts[0].Class.Length == 0) return false;
        var leaf = parts[^1];
        if (leaf.Type is not ("menuitem" or "button" or "splitbutton" or "togglebutton" or "checkbox" or "radiobutton")
            || leaf.Locator.Length == 0 && (leaf.Name.Length == 0 || leaf.Variable is not ("" or "reviewed-stable"))) return false;

        var provider = Property(leaf.Original, "providerId");
        var process = original[0].ProcessInstanceEvidence;
        if (provider.Length == 0 || process.Length == 0 || original.Any(n => n.ProcessInstanceEvidence != process
            || n.ObjectKind != WorldObjectKind.WindowObject && (n.ObjectKind != WorldObjectKind.AccessibilityElement
                || Property(n, "providerId") != provider))) return false;

        // The immediate command bar scopes the leaf, even for providers that
        // expose a standard system menu bar as a generic accessibility control.
        var parent = parts[^2];
        var menu = IsMenuContainer(parent) || leaf.Type == "menuitem" && HasNamedSubmenuPath(parts);
        var toolbar = parent.Type == "toolbar" && (parent.Locator.Length > 0
            || parent.Name.Length > 0 && parent.Variable is "" or "reviewed-stable");
        if (!menu && !toolbar) return false;
        return parts.Skip(1).SkipLast(1).Where(Unidentified).All(p =>
            p.Type is "" or "pane" or "group" or "custom" or "menubar" or "menu");
    }

    // Some providers expose an open submenu as children of its named menu
    // item. Keep every such caption in the identity, up to a genuine menu bar.
    private static bool HasNamedSubmenuPath(Part[] parts)
    {
        var i = parts.Length - 2;
        if (parts[i].Type != "menuitem") return false;
        while (i > 0 && parts[i].Type == "menuitem")
        {
            if (parts[i].Name.Length == 0 || parts[i].Variable is not ("" or "reviewed-stable")) return false;
            i--;
        }
        return IsMenuContainer(parts[i]);
    }

    private static bool IsMenuContainer(Part part) => part.Type is "menubar" or "menu" || part.Role is "msaa.role2" or "msaa.role11";

    private static string? OwningMapSurface(MapEntity entity, Dictionary<string, MapEntity> byRef, bool requireReviewed)
    {
        for (var depth = 0; depth < 128 && entity.Applicable; depth++)
        {
            if (requireReviewed && entity.ReviewState is not (ReviewState.ReviewAccepted or ReviewState.ReviewCorrected)) return null;
            if (entity.EntityKind == MapEntityKind.MapSurface) return entity.MapEntityRef;
            if (!byRef.TryGetValue(entity.ParentEntityRef, out entity!)) break;
        }
        return null;
    }

    private static void RejectRawCommandCollisions(string executable,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorldObject>> sources, IEnumerable<ControlIdentityKnowledge>? knowledge,
        HashSet<string> signatures, HashSet<string> commandRoles, HashSet<string> forms, HashSet<string> collisions)
    {
        // A second object can be present in Raw World without ever acquiring a
        // map evidence link. It must still prevent publication of a unique key.
        foreach (var objects in sources.Values)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var directForms = new HashSet<string>(StringComparer.Ordinal);
            var extraForms = new HashSet<string>(StringComparer.Ordinal);
            var traversals = forms.Count > 0 ? new DialogTraversalEvidence.Index(objects) : null;
            foreach (var node in objects.Values)
            {
                if (node.ObjectKind != WorldObjectKind.AccessibilityElement || !commandRoles.Contains(node.Role)) continue;
                var path = Path(node, objects);
                if (path.Length == 0) continue;
                var identity = Describe(executable, path, knowledge, distinguishMsaaWindows: true);
                if (signatures.Contains(identity.Signature) && !seen.Add(identity.Signature)) collisions.Add(identity.Signature);
                if (traversals is not null && DescribeOwnedDialog(executable, identity, path, objects, out _) is { } form && forms.Contains(form.Signature))
                {
                    if (IsDirectDialogReport(path))
                    {
                        if (!directForms.Add(form.Signature)) collisions.Add(form.Signature);
                    }
                    else if (!traversals.IsSecondary(node)) extraForms.Add(form.Signature);
                }
            }
            // A parent-window-only survey cannot establish a direct dialog
            // instance. A competing report in a survey with direct evidence can.
            extraForms.IntersectWith(directForms);
            collisions.UnionWith(extraForms);
        }
    }
}
