using System.Text.Json;
using UIMaps.Protocol;
using UIMaps.Protocol.V1;

namespace UIMaps.Perception.Core;

// Corroborate one zero-area layout in a complete labelled compound row. The
// omitted source node stays in the sensor packet and never becomes a target.
internal static class CrossProviderChildInventory
{
    internal const string ProvenanceKey = "zeroAreaLayoutPeerEvidence";
    internal sealed record Proof(string Census, string Provenance);

    internal static Dictionary<string, Proof> Index(SensorEpisodeBundle episode, AccessibilityPacket packet)
    {
        var output = new Dictionary<string, Proof>(StringComparer.Ordinal);
        if (!packet.Nodes.Any(Unavailable)) return output;
        var windows = episode.SensorPackets.Where(p => p.WindowTopology != null).SelectMany(p => p.WindowTopology.Windows).ToArray();
        var handles = windows.ToLookup(w=>w.WindowHandleEvidence);
        var owned = windows.Where(w => w.IsVisible && !w.IsMinimized && !w.IsCloakedOrUnavailable && w.ProcessId > 0 &&
                w.ProcessInstanceEvidence.Length > 0 && w.OwnerChainEvidence.Count > 0 &&
                w.OwnerChainEvidence[0] == w.RootOwnerHandleEvidence && w.RootOwnerHandleEvidence != w.WindowHandleEvidence &&
                long.TryParse(w.RootOwnerHandleEvidence, out var owner) && owner > 0 && handles[w.WindowHandleEvidence].Count()==1 &&
                handles[w.RootOwnerHandleEvidence].ToArray() is [var root] && root.ProcessId==w.ProcessId && root.ProcessInstanceEvidence==w.ProcessInstanceEvidence)
            .GroupBy(w => w.WindowEvidenceId).Where(g => g.Count() == 1).ToDictionary(g => g.Key,g => g.Single());
        if (owned.Count == 0 || !packet.Nodes.Any(n => owned.ContainsKey(n.WindowEvidenceId) && Unavailable(n))) return output;
        var ui = Tree.Create(packet.Nodes.Where(n => n.ProviderId == "uia" && owned.ContainsKey(n.WindowEvidenceId)));
        var ms = Tree.Create(packet.RawProviderResponses.SelectMany(r => r.Packet.Nodes)
            .Where(n => n.ProviderId == "msaa" && owned.ContainsKey(n.WindowEvidenceId)));
        if (ui == null || ms == null || ms.Nodes.Count == 0) return output;

        foreach (var gap in ui.Nodes.Values.Where(Unavailable))
        {
            var row = ui.Parent(gap);
            var section = row == null ? null : ui.Parent(row);
            if (row == null || section == null || !Layout(row) || row.Name.Length != 0 || !Layout(section) || section.Name.Length == 0 ||
                !Positive(row) || !Positive(section) || !owned.TryGetValue(row.WindowEvidenceId, out var window) ||
                !ui.Direct(section, window) || !ui.Complete(section) || !ui.Complete(row)) continue;
            var members = ui.Children(row);
            if (members.Length is < 3 or > 32 || members.Count(n => !Positive(n)) != 1 || !ui.Complete(gap) || ui.Children(gap).Length != 0) continue;

            var peerSections = ms.Nodes.Values.Where(n => n.WindowEvidenceId == section.WindowEvidenceId && n.Name == section.Name &&
                n.LocalizedControlType == "MSAA.Role10" && Positive(n) && n.BoundsPx.Equals(section.BoundsPx) && ms.Direct(n, window)).Take(2).ToArray();
            if (peerSections is not [var peerSection] || !ms.Complete(peerSection)) continue;
            var peerRows = ms.Children(peerSection).Where(n => n.Name.Length == 0 && n.LocalizedControlType == "MSAA.Role10" &&
                n.BoundsPx != null && n.BoundsPx.Equals(row.BoundsPx)).Take(2).ToArray();
            if (peerRows is not [var peerRow] || !ms.Complete(peerRow)) continue;
            var peers = ms.Children(peerRow);
            if (members.Length != peers.Length || peers.Count(ZeroAreaPane) != 1) continue;
            var layout = peers.Single(ZeroAreaPane);
            if (!ms.Complete(layout) || ms.Children(layout).Length != 0 || !Inside(row.BoundsPx,layout.BoundsPx)) continue;
            var paired = new Dictionary<string,string>(StringComparer.Ordinal);
            foreach (var node in members.Where(Positive))
            {
                var matches = peers.Where(n => Positive(n) && n.Name == node.Name && n.BoundsPx.Equals(node.BoundsPx) &&
                    KindsAgree(node,n) && ms.Complete(n) && ui.Complete(node) && ms.Children(n).Length == ui.Children(node).Length).Take(2).ToArray();
                if (matches is not [var peer] || paired.ContainsValue(peer.AccessibilityEvidenceId)) break;
                paired.Add(node.AccessibilityEvidenceId,peer.AccessibilityEvidenceId);
            }
            if (paired.Count != members.Length - 1 || !CompoundEditor(ui,row,ms,peerRow,out var control,out var peerControl,out var caption)) continue;

            var evidence = JsonSerializer.Serialize(new { episode.EpisodeId, window.WindowEvidenceId, window.WindowHandleEvidence, window.RootOwnerHandleEvidence,
                row = row.AccessibilityEvidenceId, peerRow = peerRow.AccessibilityEvidenceId, missing = gap.AccessibilityEvidenceId,
                zeroAreaPeer = layout.AccessibilityEvidenceId, width = layout.BoundsPx.Width, height = layout.BoundsPx.Height,
                section = section.AccessibilityEvidenceId, peerSection = peerSection.AccessibilityEvidenceId, paired,
                field = control.AccessibilityEvidenceId, physicalPeer = peerControl.AccessibilityEvidenceId, caption = caption.AccessibilityEvidenceId });
            var census = new SourceChildInventory(row.WindowEvidenceId,row.AccessibilityEvidenceId,
                members.Select(n => n.AccessibilityEvidenceId).Order(StringComparer.Ordinal).ToArray(),[gap.AccessibilityEvidenceId]);
            output.TryAdd(row.AccessibilityEvidenceId,new(JsonSerializer.Serialize(census),evidence));
        }
        return output;
    }

    private static bool CompoundEditor(Tree ui,AccessibilityNodeRecord row,Tree ms,AccessibilityNodeRecord peerRow,
        out AccessibilityNodeRecord field,out AccessibilityNodeRecord peer,out AccessibilityNodeRecord caption)
    {
        field = peer = caption = null!;
        var u = ui.Subtree(row); var m = ms.Subtree(peerRow);
        if (u == null || m == null || u.Where(n => n.ControlType == "Edit").ToArray() is not [var edit] ||
            m.Where(n => n.LocalizedControlType == "MSAA.Role42").ToArray() is not [var counterpart] || !Positive(edit) || !Positive(counterpart) ||
            edit.Name.Length == 0 || edit.Name != counterpart.Name || !edit.BoundsPx.Equals(counterpart.BoundsPx) ||
            !edit.IsEnabled || !counterpart.IsEnabled || !edit.HasIsPassword || edit.IsPassword ||
            !edit.SupportedPatterns.Contains("ValuePatternIdentifiers.Pattern")) return false;
        var a = ui.Parent(edit); var b = ms.Parent(counterpart);
        if (a == null || b == null || a.ControlType != "ComboBox" || b.LocalizedControlType != "MSAA.Role46" ||
            a.Name != edit.Name || b.Name != edit.Name || !Positive(a) || !Positive(b) || !a.BoundsPx.Equals(b.BoundsPx)) return false;
        var labels = ui.Children(row).Where(n => n.ControlType == "Text" && n.Name == edit.Name && Positive(n)).ToArray();
        var nativeLabels = ms.Children(peerRow).Where(n => n.LocalizedControlType == "MSAA.Role41" && n.Name == edit.Name && Positive(n)).ToArray();
        if (labels is not [var label] || nativeLabels is not [var other] || !label.BoundsPx.Equals(other.BoundsPx)) return false;
        field=edit; peer=counterpart; caption=label; return true;
    }

    private static bool Positive(AccessibilityNodeRecord n) => n.BoundsPx is { Width: >0, Height: >0 } && !n.IsOffscreen;
    private static bool Layout(AccessibilityNodeRecord n) => n.ControlType is "" or "Pane" or "Group" or "Custom";
    private static bool KindsAgree(AccessibilityNodeRecord u,AccessibilityNodeRecord m) =>
        Layout(u) ? m.ControlType=="Pane" && m.LocalizedControlType=="MSAA.Role10" :
        u.ControlType.Length > 0 && u.ControlType == m.ControlType;
    private static bool Unavailable(AccessibilityNodeRecord n) => n.ProviderId=="uia" && n.BoundsPx==null && n.Name.Length==0 &&
        n.ControlType.Length==0 && n.LocalizedControlType.Length==0 && n.AutomationId.Length==0 && n.NativeWindowHandleEvidence.Length==0 &&
        n.NativeControlIdEvidence.Length==0 && n.HasIsPassword && !n.IsPassword && n.HasHasKeyboardFocus && !n.HasKeyboardFocus &&
        !n.HasValueEvidence && n.SupportedPatterns.Count==0 && n.ChildCountIncluded==0 && n.ChildCountObserved==0 &&
        n.Health?.State==HealthState.Partial && n.Health.Issues.Any(i=>i.Code=="RECORDER_UIA_GEOMETRY_UNAVAILABLE" && i.Source=="accessibility");
    private static bool ZeroAreaPane(AccessibilityNodeRecord n) => n.ControlType=="Pane" && n.LocalizedControlType=="MSAA.Role10" &&
        n.Name.Length==0 && n.AutomationId.Length==0 && n.NativeWindowHandleEvidence.Length==0 && n.NativeControlIdEvidence=="0" && // MSAA CHILDID_SELF
        !n.HasValueEvidence && n.HasHasKeyboardFocus && !n.HasKeyboardFocus && n.HasIsPassword && !n.IsPassword &&
        !n.IsSelected && !n.NativeCaretOwnerConfirmed && !n.HasSelectionEvidence && n.SupportedPatterns.Count==0 && n.ChildCountObserved==0 &&
        n.ChildCountIncluded==0 && n.Health?.State == HealthState.Complete && n.BoundsPx is {} r &&
        (r.Width==0 && r.Height>0 || r.Height==0 && r.Width>0);
    private static bool Inside(RectPx parent,RectPx child) => child.X>=parent.X && child.Y>=parent.Y &&
        (long)child.X+child.Width <= (long)parent.X+parent.Width && (long)child.Y+child.Height <= (long)parent.Y+parent.Height;

    private sealed class Tree(Dictionary<string,AccessibilityNodeRecord> nodes)
    {
        internal Dictionary<string,AccessibilityNodeRecord> Nodes => nodes;
        private readonly ILookup<string,AccessibilityNodeRecord> children = nodes.Values.ToLookup(n=>n.ParentEvidenceId);
        internal AccessibilityNodeRecord? Parent(AccessibilityNodeRecord n) => nodes.GetValueOrDefault(n.ParentEvidenceId);
        internal AccessibilityNodeRecord[] Children(AccessibilityNodeRecord n) => children[n.AccessibilityEvidenceId].ToArray();
        internal bool Complete(AccessibilityNodeRecord n) => n.ChildCountObserved==n.ChildCountIncluded &&
            n.ChildCountObserved==children[n.AccessibilityEvidenceId].Count() && children[n.AccessibilityEvidenceId].All(c=>c.WindowEvidenceId==n.WindowEvidenceId);
        internal static Tree? Create(IEnumerable<AccessibilityNodeRecord> values)
        {
            var nodes=new Dictionary<string,AccessibilityNodeRecord>(StringComparer.Ordinal);
            foreach(var n in values)
            {
                if(n.AccessibilityEvidenceId.Length==0)return null;
                if(!nodes.TryAdd(n.AccessibilityEvidenceId,n)&&!nodes[n.AccessibilityEvidenceId].Equals(n))return null;
            }
            return new(nodes);
        }
        internal bool Direct(AccessibilityNodeRecord n,WindowObservationRecord w)
        {
            for(int i=0;i<32;i++)
            {
                if(n.WindowEvidenceId!=w.WindowEvidenceId || n.NativeWindowHandleEvidence.Length>0 && n.NativeWindowHandleEvidence!=w.WindowHandleEvidence)return false;
                if(n.ParentEvidenceId.Length==0)return n.ControlType=="Window" && n.NativeWindowHandleEvidence==w.WindowHandleEvidence && n.Name==w.Title;
                if(!nodes.TryGetValue(n.ParentEvidenceId,out n!))return false;
            }
            return false;
        }
        internal List<AccessibilityNodeRecord>? Subtree(AccessibilityNodeRecord root)
        {
            var found=new List<AccessibilityNodeRecord>();var pending=new Stack<AccessibilityNodeRecord>();pending.Push(root);
            var seen=new HashSet<string>(StringComparer.Ordinal);
            while(pending.TryPop(out var n))
            {
                if(found.Count>=64 || !seen.Add(n.AccessibilityEvidenceId) || !Complete(n))return null;
                found.Add(n);foreach(var child in children[n.AccessibilityEvidenceId])pending.Push(child);
            }
            return found;
        }
    }
}
