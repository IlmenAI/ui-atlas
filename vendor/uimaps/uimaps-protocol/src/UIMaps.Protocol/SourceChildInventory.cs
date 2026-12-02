using System.Text.Json;
using UIMaps.Protocol.V1;

namespace UIMaps.Protocol;

// Non-spatial evidence about one complete native provider report. These IDs do
// not define an action, geometry or a target. They account only for explicitly
// offscreen, non-interactive leaves omitted from the spatial World.
public sealed record SourceChildInventory(string Window, string Parent, string[] All, string[] Inactive)
{
    public const string Key="nonSpatialChildInventory";
    public static Dictionary<string,string> Index(IReadOnlyCollection<AccessibilityNodeRecord> input)
    {
        if (!input.Any(n => n.ProviderId == "uia" && n.BoundsPx == null && n.IsOffscreen && n.ControlType.Length == 0))
            return new(StringComparer.Ordinal);
        var nodes=input.Where(n=>n.ProviderId=="uia").ToArray();
        var byId=nodes.ToLookup(n=>n.AccessibilityEvidenceId,StringComparer.Ordinal);
        var children=nodes.ToLookup(n=>n.ParentEvidenceId,StringComparer.Ordinal);
        var result=new Dictionary<string,string>(StringComparer.Ordinal);
        foreach(var set in children)
        {
            if(set.Key.Length==0 || byId[set.Key].ToArray() is not [var parent] ||
                parent.WindowEvidenceId.Length==0 || parent.ChildCountObserved!=parent.ChildCountIncluded ||
                parent.ChildCountIncluded!=set.Count() || set.Count()>64 ||
                set.Any(n=>n.WindowEvidenceId!=parent.WindowEvidenceId || n.AccessibilityEvidenceId.Length==0 ||
                    byId[n.AccessibilityEvidenceId].Count()!=1)) continue;
            var inactive=set.Where(n=>n.BoundsPx==null && n.IsOffscreen && string.IsNullOrEmpty(n.ControlType) &&
                string.IsNullOrEmpty(n.LocalizedControlType) && string.IsNullOrEmpty(n.Name) &&
                string.IsNullOrEmpty(n.AutomationId) && string.IsNullOrEmpty(n.NativeWindowHandleEvidence) && n.NativeControlIdEvidence.Length==0 &&
                n.HasIsPassword && !n.IsPassword && !n.HasValueEvidence && n.HasHasKeyboardFocus && !n.HasKeyboardFocus &&
                n.ChildCountIncluded==0 && n.ChildCountObserved==0 && !children[n.AccessibilityEvidenceId].Any() &&
                n.SupportedPatterns.Count==1 && n.SupportedPatterns[0]=="LegacyIAccessiblePatternIdentifiers.Pattern" &&
                n.Health?.State==HealthState.Partial && n.Health.Issues.Any(i=>i.Code=="RECORDER_UIA_GEOMETRY_UNAVAILABLE" &&
                    i.State==HealthState.Partial && i.Source=="accessibility")).Select(n=>n.AccessibilityEvidenceId).ToArray();
            if(inactive.Length>0)
                result.Add(set.Key,JsonSerializer.Serialize(new SourceChildInventory(parent.WindowEvidenceId,set.Key,
                    set.Select(n=>n.AccessibilityEvidenceId).Order(StringComparer.Ordinal).ToArray(),
                    inactive.Order(StringComparer.Ordinal).ToArray())));
        }
        return result;
    }
    public static bool Covers(WorldObject parent,IEnumerable<WorldObject> spatial,int expected)
    {
        var observations=spatial.ToArray();
        var text=LogicalControlIdentity.Property(parent,Key);
        if(text.Length is 0 or >32768) return false;
        try
        {
            var census=JsonSerializer.Deserialize<SourceChildInventory>(text);
            var parentId=LogicalControlIdentity.Property(parent,"sourceAccessibilityEvidenceId");
            if(census is null || parentId.Length==0 || census.Parent!=parentId || string.IsNullOrWhiteSpace(census.Window) ||
                census.Window!=LogicalControlIdentity.Property(parent,"reportedWindowEvidenceId") ||
                census.All is not {Length:>0 and <=64} || census.All.Length!=expected ||
                census.Inactive is not {Length:>0} || census.Inactive.Length>census.All.Length ||
                census.All.Any(string.IsNullOrWhiteSpace) || census.Inactive.Any(string.IsNullOrWhiteSpace)) return false;
            var wanted=census.All.ToHashSet(StringComparer.Ordinal);var hidden=census.Inactive.ToHashSet(StringComparer.Ordinal);
            var actual=observations.Select(x=>LogicalControlIdentity.Property(x,"sourceAccessibilityEvidenceId")).ToHashSet(StringComparer.Ordinal);
            return !wanted.Contains("") && wanted.Count==expected && hidden.Count==census.Inactive.Length &&
                hidden.IsSubsetOf(wanted) && actual.Count==observations.Length && !actual.Overlaps(hidden) &&
                wanted.SetEquals(actual.Concat(hidden)) && observations.All(n=>
                    LogicalControlIdentity.Property(n,"reportedParentEvidenceId")==parentId &&
                    LogicalControlIdentity.Property(n,"reportedWindowEvidenceId")==census.Window);
        }
        catch(JsonException){return false;}
    }
}
