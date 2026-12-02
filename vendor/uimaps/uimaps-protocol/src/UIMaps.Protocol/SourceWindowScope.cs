using UIMaps.Protocol.V1;

namespace UIMaps.Protocol;

/// <summary>Candidate membership for a selected historical window. Provider ancestry can cross this boundary.</summary>
public static partial class SourceWindowScope
{
    public static HashSet<string> Resolve(WorldStateSnapshot snapshot, string windowRef, string executable)
    {
        return Resolve(snapshot.WorldObjects, windowRef, executable);
    }

    private static HashSet<string> Resolve(IEnumerable<WorldObject> values, string windowRef, string executable)
    {
        var objects = values.ToDictionary(n => n.WorldObjectId, StringComparer.Ordinal);
        if (!objects.TryGetValue(windowRef, out var window) || window.ObjectKind != WorldObjectKind.WindowObject ||
            window.WindowScopeRef.Length == 0 || window.ProcessInstanceEvidence.Length == 0 ||
            !long.TryParse(Property(window, "windowHandleEvidence"), out var handle) || handle <= 0 ||
            !int.TryParse(Property(window, "processId"), out var pid) || pid <= 0 ||
            string.IsNullOrWhiteSpace(executable) || !string.Equals(WindowsExecutableIdentity.ProcessName(Property(window, "processName")),
                WindowsExecutableIdentity.ProcessName(executable), StringComparison.OrdinalIgnoreCase) ||
            objects.Values.Count(n => n.ObjectKind == WorldObjectKind.WindowObject && n.WindowScopeRef == window.WindowScopeRef) != 1)
            throw new InvalidDataException("The selected source scope must identify one native window of the captured application.");

        var members = new HashSet<string>(StringComparer.Ordinal) { windowRef };
        foreach (var node in objects.Values.Where(n => n.ObjectKind == WorldObjectKind.AccessibilityElement && n.WindowScopeRef == window.WindowScopeRef))
        {
            if (node.ProcessInstanceEvidence != window.ProcessInstanceEvidence)
                throw new InvalidDataException("An accessibility object has conflicting ownership in the selected source window.");
            // Perception's presented-window ancestry identifies the actual surface. The
            // provider's separate parent chain remains intact for structural matching.
            var current = node;
            var visited = new HashSet<string>(StringComparer.Ordinal);
            while (current.ObjectKind != WorldObjectKind.WindowObject)
            {
                if (!visited.Add(current.WorldObjectId) || !objects.TryGetValue(current.ParentWorldObjectId, out var parent))
                    throw new InvalidDataException("The presented-window ancestry of a scoped source object is incomplete.");
                current = parent;
            }
            if (current.WorldObjectId != windowRef)
                throw new InvalidDataException("The presented window disagrees with the recorded scope.");
            members.Add(node.WorldObjectId);
        }
        return members;
    }

    private static string? Property(WorldObject node, string key)
    {
        var evidence = node.Properties.Concat(node.ProcessEvidence).Where(p => p.Key == key)
            .Select(p => p.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        return evidence.Length == 1 ? evidence[0] : null;
    }
}
