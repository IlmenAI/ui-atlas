using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using UIMaps.Protocol.V1;
using UIMaps.Protocol.V3;

namespace UIMaps.Protocol;

/// <summary>Experimental definition identity. Original nodes remain immutable evidence.</summary>
public static partial class LogicalControlIdentity
{
    public const string Policy = "logical-control-identity/1";
    public const string StaticFieldLabelEvidence = "The field's accessible name agrees with the separate static label in its complete two-child row.";
    public sealed record Part(WorldObject Original, string Role, string Type, string Class, string Name, string Locator, string Variable);
    public sealed record Description(Part[] Parts, string Signature, string SurfaceSignature)
    {
        public string DefinitionRef => Id(Signature);
        public string SurfaceRef => Id(SurfaceSignature);
        // A reader of an immutable map may still need the exact pre-normalization hash.
        public Description? RetainedProviderPath { get; init; }
    }
    public static string Property(WorldObject node, string key) => node.Properties.FirstOrDefault(p => p.Key == key)?.Value ?? "";
    public static string Normalize(string value) => string.Join(" ", value.Trim().ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    public static string Id(string signature) => "uimaps:logical:sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(signature))).ToLowerInvariant();
    public static string Parent(WorldObject node) => Property(node, "sceneOwnerReason") == "nearest-direct-native-surface"
        ? node.ParentWorldObjectId : node.ObjectKind != WorldObjectKind.WindowObject && Property(node, "sceneReconstruction").Length > 0
        ? Property(node, "sceneReportedParentRef") : node.ParentWorldObjectId;
    public static WorldObject[] Path(WorldObject node, IReadOnlyDictionary<string, WorldObject> objects)
    {
        var path = new List<WorldObject>(); var seen = new HashSet<string>();
        while (seen.Add(node.WorldObjectId) && path.Count < 128)
        {
            path.Add(node);
            if (node.ObjectKind == WorldObjectKind.WindowObject) { path.Reverse(); return path.ToArray(); }
            if (!objects.TryGetValue(Parent(node), out node!)) break;
        }
        return [];
    }
    public static Description Describe(string executable, IReadOnlyList<WorldObject> original, IEnumerable<ControlIdentityKnowledge>? knowledge = null,
        bool variableWindowTitle = true, bool distinguishMsaaWindows = false)
    {
        if (original.Count == 0) return new([], "", "");
        // UIA can expose an owned dialog below its main window even when native
        // topology begins at that dialog. The closest window owns the field.
        var start = 0;
        for (var i = 0; i < original.Count; i++)
            if (original[i].ObjectKind == WorldObjectKind.WindowObject || Normalize(Property(original[i], "controlType")) == "window"
                && !(distinguishMsaaWindows && IsMsaa(original[i]))) start = i;
        var parts = original.Skip(start).Select((node, i) =>
        {
            var role = Normalize(node.Role); var type = Normalize(Property(node, "controlType"));
            if (type.Length == 0) type = role;
            // MSAA ROLE_SYSTEM_WINDOW wrappers are not proof of an owning native
            // surface. Preserve their names and ancestors, with a distinct signature.
            if (distinguishMsaaWindows && i > 0 && type == "window" && IsMsaa(node)) type = "msaa-window";
            var cls = Normalize(Property(node, "className")); var id = Normalize(Property(node, "automationId"));
            if (id.StartsWith("native:", StringComparison.Ordinal)) id = "";
            var name = Normalize(node.Name); var variable = "";
            // Window titles are observed content too (dates, document names, etc.).
            // Keep the original title in evidence, not in surface/control identity.
            if (i == 0)
            {
                role = type = "window"; id = "";
                if (variableWindowTitle) { name = "{content}"; variable = "content"; }
            }
            // A field's contents may also be exposed as Name. A real locator is
            // required before removing that name; flags alone are insufficient.
            else if (id.Length > 0 && (type is "edit" or "textbox" or "combobox"
                || type == "document" && Property(node, "supportedPatterns").Contains("TextPattern", StringComparison.Ordinal)))
            { name = "{value}"; variable = "field-value"; }
            else if (id.Length > 0 && type is "text" or "static" && Property(node, "isContentElement").Equals("true", StringComparison.OrdinalIgnoreCase))
            { name = "{content}"; variable = "content"; }
            return new Part(node, role, type, cls, name, id, variable);
        }).ToArray();
        var anchors = parts.Select((p, i) => new IdentityAnchor(p.Original.Name, Property(p.Original, "className"),
            i == 0 ? "" : Property(p.Original, "automationId"), i == 0 ? "window" : p.Type)).ToArray();
        var changes = (knowledge ?? []).SelectMany(r => r.ChangesFor(executable, anchors)).GroupBy(c => c.Index);
        foreach (var group in changes)
        {
            var values = group.Select(c => c.Canonical).Distinct(StringComparer.Ordinal).ToArray();
            if (values.Length != 1) throw new InvalidDataException("Conflicting reviewed identity rules. Disable the obsolete correction before rebuilding.");
            var change = group.First(); var part = parts[group.Key];
            parts[group.Key] = part with { Name = Normalize(change.Canonical), Variable = change.Variable ? "reviewed-content" : "reviewed-stable" };
        }
        var description = new Description(parts, Signature(executable, parts), Signature(executable, parts.Take(1)));
        if (!variableWindowTitle) return description;
        var projected = DocumentFramePath(executable, original, start, parts);
        return ReferenceEquals(projected, parts) ? description
            : new Description(projected, Signature(executable, projected), description.SurfaceSignature) { RetainedProviderPath = description };
    }

    internal static string Signature(string executable, IEnumerable<Part> nodes) => JsonSerializer.Serialize(new { policy = Policy,
        application = Normalize(WindowsExecutableIdentity.ProcessName(executable)),
        path = nodes.Select(n => new[] { n.Role, n.Type, n.Class, n.Name, n.Locator, n.Variable }) });

    public static LogicalControlGroup[] Build(string executable, IEnumerable<MapEntity> entities,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorldObject>> sources, IEnumerable<ControlIdentityKnowledge>? knowledge = null)
    {
        var byRef = entities.ToDictionary(e => e.MapEntityRef, StringComparer.Ordinal);
        var scopes = new Dictionary<string, (string Surface, string Provider)>(StringComparer.Ordinal);
        var collisions = new HashSet<string>(StringComparer.Ordinal);
        var commandRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var forms = new HashSet<string>(StringComparer.Ordinal);
        var labelledFields = new HashSet<string>(StringComparer.Ordinal);
        var compoundFields = new HashSet<string>(StringComparer.Ordinal);
        var tabs = new HashSet<string>(StringComparer.Ordinal);
        var observations = new List<(MapEntity Entity, string Source, WorldObject Node, Description Identity)>();
        foreach (var entity in byRef.Values.Where(e => e.Applicable && e.EntityKind is MapEntityKind.MapControl or MapEntityKind.MapSurface))
            foreach (var link in entity.EvidenceLinks)
            {
                if (!sources.TryGetValue(link.SourceObservationSetRef, out var objects) || !objects.TryGetValue(link.SourceObjectRef, out var node)) continue;
                var path = Path(node, objects); if (path.Length == 0) continue;
                var identity = Describe(executable, path, knowledge, distinguishMsaaWindows: true);
                var form = DescribeOwnedDialog(executable, identity, path, objects, out var witnesses);
                if (form is not null || identity.Parts.Any(Unidentified))
                {
                    if (OwningMapSurface(entity, byRef, requireReviewed: form is not null) is not { } surface) continue;
                    if (form is not null)
                    {
                        if (!IsDirectDialogReport(path) || !byRef[surface].EvidenceLinks.Any(e =>
                            e.SourceObservationSetRef == link.SourceObservationSetRef && e.SourceObjectRef == path[0].WorldObjectId)) continue;
                        identity = form;
                        forms.Add(identity.Signature);
                        if (identity.Parts[^1].Type == "edit" && identity.Parts[^2].Type == "combobox")
                            compoundFields.Add(identity.Signature);
                        else if (identity.Parts[^1].Type is "edit" or "textbox" && witnesses.Length == 1)
                            labelledFields.Add(identity.Signature);
                    }
                    else if (ScopedTabMember(identity, path)) tabs.Add(identity.Signature);
                    else if (!ScopedCommand(identity, path)) continue;
                    var scope = (surface, Property(node, "providerId"));
                    if (scopes.TryGetValue(identity.Signature, out var prior) && prior != scope) collisions.Add(identity.Signature);
                    scopes[identity.Signature] = scope;
                    commandRoles.Add(node.Role);
                }
                observations.Add((entity, link.SourceObservationSetRef, node, identity));
            }
        if (scopes.Count > 0)
            RejectRawCommandCollisions(executable, sources, knowledge, scopes.Keys.ToHashSet(StringComparer.Ordinal), commandRoles, forms, collisions);
        // One source containing distinct matching objects is positive evidence of
        // multiplicity. Never manufacture uniqueness by choosing a representative.
        var ambiguous = observations.GroupBy(o => (o.Source, o.Identity.Signature))
            .Where(g => g.Select(o => Instance(o.Node)).Distinct().Count() > 1).Select(g => g.Key.Signature).ToHashSet();
        ambiguous.UnionWith(collisions);
        var inconsistent = observations.GroupBy(o => o.Entity.MapEntityRef)
            .Where(g => g.Select(o => o.Identity.Signature).Distinct().Count() > 1).Select(g => g.Key).ToHashSet();
        var layoutConflicts = observations.GroupBy(o => o.Identity.Signature).Where(g =>
        {
            var layouts = g.Select(o => RelativeNativeLayout(o.Identity)).Where(v => v is not null).Distinct().ToArray();
            return layouts.SelectMany((a, i) => layouts.Skip(i + 1).Select(b => (a, b)))
                .Any(pair => NativeControlLayout.Conflicts(pair.a!.Value.Box, pair.a.Value.Owner, pair.b!.Value.Box, pair.b.Value.Owner));
        }).Select(g => g.Key).ToHashSet();
        var groups = observations.Where(o => !ambiguous.Contains(o.Identity.Signature) && !layoutConflicts.Contains(o.Identity.Signature) && !inconsistent.Contains(o.Entity.MapEntityRef))
            .GroupBy(o => o.Identity.Signature)
            .Where(g => !compoundFields.Contains(g.Key) ||
                g.Select(o => o.Source).Distinct(StringComparer.Ordinal).Skip(1).Any())
            .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g =>
            {
                var first = g.OrderBy(o => o.Entity.MapEntityRef, StringComparer.Ordinal).First();
                var group = new LogicalControlGroup { DefinitionRef = first.Identity.DefinitionRef, StructuralSignature = g.Key,
                    SurfaceDefinitionRef = first.Identity.SurfaceRef, DisplayName = first.Entity.DisplayName, Role = first.Entity.Role,
                    RequiresUniqueCommandInstance = scopes.ContainsKey(g.Key), RequiresDirectDialogInstance = forms.Contains(g.Key),
                    RequiresScopedTabMember = tabs.Contains(g.Key) };
                group.SupportingEntityRefs.AddRange(g.Select(o => o.Entity.MapEntityRef).Distinct().Order(StringComparer.Ordinal));
                group.ClassificationReasons.Add("Same canonical application, owning surface and control path; content and state retained in source observations.");
                if (labelledFields.Contains(g.Key) || compoundFields.Contains(g.Key))
                {
                    group.DisplayName = first.Node.Name;
                    group.ClassificationReasons.Add(compoundFields.Contains(g.Key) ? CompoundFieldLabelEvidence : StaticFieldLabelEvidence);
                }
                group.VariablePropertyKeys.AddRange(first.Identity.Parts.Select((p, i) => (p, i)).Where(x => x.p.Variable.Length > 0).Select(x => $"path[{x.i}].Name:{x.p.Variable}"));
                return group;
            }).ToArray();
        LogicalCommandLookup.Attach(executable, groups.Where(g => g.RequiresUniqueCommandInstance && !g.RequiresDirectDialogInstance && !g.RequiresScopedTabMember).ToArray(),
            observations.Where(o => scopes.ContainsKey(o.Identity.Signature) && !inconsistent.Contains(o.Entity.MapEntityRef))
                .Select(o => (o.Source, o.Identity, o.Node)), sources);
        return groups;
    }

    private static bool IsMsaa(WorldObject node) => Property(node, "providerId").Equals("msaa", StringComparison.OrdinalIgnoreCase)
        || node.Role.StartsWith("MSAA.", StringComparison.OrdinalIgnoreCase);

    private static string Instance(WorldObject node)
    {
        var handle = Property(node, node.ObjectKind == WorldObjectKind.WindowObject ? "windowHandleEvidence" : "nativeWindowHandleEvidence");
        var runtime = Property(node, "runtimeId");
        if (node.ProcessInstanceEvidence.Length == 0) return node.WorldObjectId;
        if (long.TryParse(handle, out var native) && native > 0)
            return node.ProcessInstanceEvidence + "/hwnd:" + handle
                + (node.ObjectKind == WorldObjectKind.WindowObject || Normalize(Property(node, "controlType")) == "window" ? "" : "/runtime:" + runtime);
        return runtime.Length > 0 ? node.ProcessInstanceEvidence + "/runtime:" + runtime : node.WorldObjectId;
    }

    private static (RectPx Box, RectPx Owner)? RelativeNativeLayout(Description identity)
    {
        if (identity.Parts.Length < 2) return null;
        var leaf = identity.Parts[^1]; var box = leaf.Original.BoundsPx;
        var owner = identity.Parts[0].Original.BoundsPx;
        // Numeric Win32 IDs may be reused for a different field. Geometry is a
        // contradiction check within the form, never a sufficient identity anchor.
        if (leaf.Locator.Length == 0 || !leaf.Locator.All(char.IsAsciiDigit)
            || !Property(leaf.Original, "providerId").Equals("uia", StringComparison.OrdinalIgnoreCase)
            || box is not { Width: > 0, Height: > 0 } || owner is not { Width: > 0, Height: > 0 }) return null;
        return (box, owner);
    }
}
