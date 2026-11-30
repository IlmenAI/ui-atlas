using System.Text.Json;
using UIMaps.Protocol.V1;
using UIMaps.Protocol.V3;
using static UIMaps.Protocol.LogicalControlIdentity;

namespace UIMaps.Protocol;

/// <summary>Evidence for a renamed command bar. The owner, ordered path, provider
/// and command stay fixed. Only the immediate bar's label can vary.</summary>
public static class LogicalCommandLookup
{
    private const int MinimumPeers = 2;
    private const int MaximumPeers = 96;

    public sealed class Inventory
    {
        private readonly Dictionary<(string Process, string Command), int> counts = [];
        private readonly HashSet<string> competingCommands = new(StringComparer.Ordinal);
        private readonly Dictionary<string, List<(string Key, WorldObject Node)>> children = new(StringComparer.Ordinal);

        public Inventory(IEnumerable<WorldObject> objects)
        {
            foreach (var node in objects)
            {
                var key = CommandKey(node);
                if (key is null) continue;
                var instance = (node.ProcessInstanceEvidence, key);
                var count = counts.GetValueOrDefault(instance) + 1;
                counts[instance] = count;
                if (count > 1) competingCommands.Add(key);
                // Unhealthy reports still count as possible competitors. They
                // cannot supply positive evidence about a neighboring command.
                if (node.Health?.State is not (HealthState.Complete or HealthState.Partial)
                    || node.Health.Issues.Any(i => i.State is HealthState.Invalid or HealthState.Stale
                        or HealthState.IdentityChanged or HealthState.IdentityAmbiguous)) continue;
                var parent = Parent(node);
                if (!children.TryGetValue(parent, out var items)) children.Add(parent, items = []);
                items.Add((key, node));
            }
        }

        internal bool HasCompetitor(string key) => competingCommands.Contains(key);

        internal bool TryPeers(WorldObject leaf, out Dictionary<string, WorldObject> peers)
        {
            peers = new(StringComparer.Ordinal);
            var key = CommandKey(leaf);
            if (key is null || counts.GetValueOrDefault((leaf.ProcessInstanceEvidence, key)) != 1
                || !children.TryGetValue(Parent(leaf), out var items) || items.Count > MaximumPeers + 1) return false;
            var provider = Property(leaf, "providerId");
            foreach (var (peerKey, node) in items)
                if (peerKey != key && node.ProcessInstanceEvidence == leaf.ProcessInstanceEvidence && Property(node, "providerId") == provider)
                    peers.TryAdd(peerKey, node);
            return peers.Count >= MinimumPeers;
        }
    }

    private static string? CommandKey(WorldObject node)
    {
        if (node.ObjectKind != WorldObjectKind.AccessibilityElement || node.ProcessInstanceEvidence.Length == 0) return null;
        var type = Normalize(Property(node, "controlType"));
        if (type is not ("menuitem" or "button" or "splitbutton" or "togglebutton" or "checkbox" or "radiobutton")) return null;
        var provider = Property(node, "providerId");
        var name = Normalize(node.Name);
        var id = Normalize(Property(node, "automationId"));
        if (id.StartsWith("native:", StringComparison.Ordinal)) id = "";
        if (provider.Length == 0 || name.Length == 0 && id.Length == 0) return null;
        return JsonSerializer.Serialize(new[] { provider, Normalize(node.Role), type, name, id });
    }

    public static string? LookupKey(string executable, Description identity, WorldObject owner)
    {
        if (identity.Parts.Length < 3 || owner.ObjectKind != WorldObjectKind.WindowObject || owner.Name.Length == 0
            || Property(owner, "className").Length == 0 || owner.ProcessInstanceEvidence.Length == 0) return null;
        var parent = identity.Parts[^2];
        var leaf = identity.Parts[^1];
        if (parent.Type is not ("toolbar" or "menubar" or "menu") && parent.Role is not ("msaa.role2" or "msaa.role11")
            || parent.Variable.Length > 0 || leaf.Variable.Length > 0 || CommandKey(leaf.Original) is null
            || Parent(leaf.Original) != parent.Original.WorldObjectId || owner.ProcessInstanceEvidence != leaf.Original.ProcessInstanceEvidence)
            return null;
        var path = (Part[])identity.Parts.Clone();
        path[^2] = parent with { Name = "" };
        return Id(JsonSerializer.Serialize(new[] { Signature(executable, path), Property(owner, "className"), Property(leaf.Original, "providerId") }));
    }

    public static void Attach(string executable, LogicalControlGroup[] groups,
        IEnumerable<(string Source, Description Identity, WorldObject Node)> observations,
        IReadOnlyDictionary<string, IReadOnlyDictionary<string, WorldObject>> sources)
    {
        if (groups.Length == 0) return;
        var inventories = sources.ToDictionary(s => s.Key, s => new Inventory(s.Value.Values), StringComparer.Ordinal);
        var bySignature = observations.ToLookup(o => o.Identity.Signature, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var samples = bySignature[group.StructuralSignature].DistinctBy(o => o.Source).ToArray();
            if (samples.Length < 2 || CommandKey(samples[0].Node) is not { } command
                || inventories.Values.Any(i => i.HasCompetitor(command))) continue;
            HashSet<string>? common = null;
            var titles = new SortedSet<string>(StringComparer.Ordinal);
            string? module = null;
            string? lookup = null;
            foreach (var sample in samples)
            {
                var path = Path(sample.Node, sources[sample.Source]);
                var key = path.Length == 0 ? null : LookupKey(executable, sample.Identity, path[0]);
                if (key is null || lookup is not null && key != lookup || !inventories[sample.Source].TryPeers(sample.Node, out var peers))
                { common = null; break; }
                lookup = key;
                titles.Add(Normalize(path[0].Name));
                var sampleModule = DocumentModule(executable, path[0], sample.Identity);
                module = module is null || module == sampleModule ? sampleModule : "";
                if (common is null) common = peers.Keys.ToHashSet(StringComparer.Ordinal);
                else common.IntersectWith(peers.Keys);
                if (common.Count < MinimumPeers) break;
            }
            if (common is not { Count: >= MinimumPeers } || lookup is null) continue;
            var evidence = new LogicalCommandNeighborhood { LookupKey = lookup, ContainerName = samples[0].Identity.Parts[^2].Name,
                DocumentModule = module ?? "" };
            evidence.PeerKeys.AddRange(common.Order(StringComparer.Ordinal));
            evidence.OwnerTitles.AddRange(titles);
            group.CommandNeighborhood = evidence;
        }
    }

    public sealed record Match(Description Identity, WorldObject[] Peers);

    public static Match? Find(string executable, Description observed, WorldObject owner, Inventory inventory,
        IEnumerable<LogicalControlGroup> possible)
    {
        if (!inventory.TryPeers(observed.Parts[^1].Original, out var peers)) return null;
        var parent = observed.Parts[^2];
        Match? match = null;
        foreach (var group in possible)
        {
            var evidence = group.CommandNeighborhood;
            if (evidence is null || evidence.ContainerName == parent.Name) continue;
            if (evidence.DocumentModule.Length > 0
                ? DocumentModule(executable, owner, observed) != evidence.DocumentModule
                : !evidence.OwnerTitles.Contains(Normalize(owner.Name))) continue;
            var intersection = evidence.PeerKeys.Count(peers.ContainsKey);
            var union = evidence.PeerKeys.Count + peers.Count - intersection;
            // The target itself is excluded. At least two other distinct commands
            // and three quarters of the combined peer labels must corroborate it.
            if (intersection < MinimumPeers || 4 * intersection < 3 * union) continue;
            var parts = (Part[])observed.Parts.Clone();
            parts[^2] = parent with { Name = evidence.ContainerName };
            var signature = Signature(executable, parts);
            if (signature != group.StructuralSignature || Id(signature) != group.DefinitionRef) continue;
            if (match is not null) return null;
            match = new(new(parts, signature, observed.SurfaceSignature), peers.Values.ToArray());
        }
        return match;
    }
}
