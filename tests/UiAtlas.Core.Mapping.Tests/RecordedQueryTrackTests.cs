using UIMaps.Perception.Core;
using UIMaps.Protocol.V1;
using Xunit;

namespace UiAtlas.Core.Mapping.Tests;

public sealed class RecordedQueryTrackTests
{
    [Theory]
    [InlineData("Edit")]
    [InlineData("")]
    public void ScopedTraversalRetainsItsOwnTrackAcrossCaptureBreadth(string type)
    {
        var previous = Previous(Node("owner-copy", query: "owner", type: type), Node("dialog-copy", type: type));
        var result = Current(previous, Node("selected", type: type));
        Assert.Equal(AssociationState.Matched, result.AssociationState);
        Assert.Equal("dialog-copy", result.PreviousWorldObjectId);
    }

    [Theory]
    [InlineData("runtime")]
    [InlineData("query")]
    [InlineData("class")]
    [InlineData("type")]
    public void ConflictingNativeEvidenceCannotInheritThePriorTrack(string changed)
    {
        var previous = Previous(Node("prior", nativeClass: "A", type: "Edit"));
        var selected = Node("selected", query: changed == "query" ? "owner" : "dialog",
            runtime: changed == "runtime" ? "42,301,9" : "42,301,8",
            nativeClass: changed == "class" ? "B" : "A", type: changed == "type" ? "Custom" : "Edit");
        Assert.Equal(AssociationState.New, Current(previous, selected).AssociationState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RepeatedIdentityInsideOneQueryIsAmbiguousEvenWithDifferentTraits(bool priorDuplicate)
    {
        var changed = Node("duplicate", nativeClass: "Other", type: "Other");
        changed.Name = "Other";
        var prior = Node("prior");
        var selected = Node("selected");
        var previous = priorDuplicate ? Previous(prior, changed) : Previous(prior);
        var result = priorDuplicate ? Current(previous, selected) : Current(previous, selected, changed);
        Assert.Equal(AssociationState.Ambiguous, result.AssociationState);
    }

    private static WorldStateSnapshot Previous(params WorldObject[] nodes)
    {
        var previous = new WorldStateSnapshot();
        previous.WorldObjects.AddRange(Frame(nodes));
        return previous;
    }

    private static Track Current(WorldStateSnapshot previous, params WorldObject[] nodes) =>
        new TrackAssociator(new()).Associate(Frame(nodes), previous).Single(t => t.CurrentWorldObjectId == "selected");

    private static WorldObject[] Frame(WorldObject[] nodes) =>
        [Surface("owner", "300"), Surface("dialog", "301"), .. nodes];

    private static WorldObject Surface(string id, string handle) => new()
    {
        ObjectKind = WorldObjectKind.WindowObject, WorldObjectId = id, WindowScopeRef = id, ProcessInstanceEvidence = "process",
        BoundsPx = new() { Width = 100, Height = 100 }, Health = new() { State = HealthState.Complete },
        Properties = { P("windowHandleEvidence", handle), P("rootOwnerWindowHandleEvidence", "300") }
    };

    private static WorldObject Node(string id, string query = "dialog", string runtime = "42,301,8",
        string nativeClass = "", string type = "Edit") => new()
    {
        WorldObjectId = id, TrackId = id + "-track", ObjectKind = WorldObjectKind.AccessibilityElement, ParentWorldObjectId = "dialog",
        Name = "target", Role = type.Length == 0 ? "" : "field", WindowScopeRef = "dialog", ProcessInstanceEvidence = "process",
        BoundsPx = new() { Width = 25, Height = 10 }, Health = new() { State = HealthState.Complete },
        Properties = { P("providerId", "uia"), P("runtimeId", runtime), P("runtimeIdentityEvidence", runtime),
            P("windowScopeRef", query), P("sourceAccessibilityEvidenceId", id), P("reportedWindowEvidenceId", query + "-evidence"),
            P("sceneReportedSurfaceRef", query), P("sceneOwnerSurfaceRef", "dialog"), P("className", nativeClass), P("controlType", type) }
    };

    private static StringProperty P(string key, string value) => new() { Key = key, Value = value };
}
