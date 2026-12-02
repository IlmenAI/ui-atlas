using UIMaps.Protocol.V1;

namespace UIMaps.Protocol;

public static partial class SourceWindowScope
{
    // Only an individually presented, directly reported owned native surface can
    // supply candidates from a survey. Multi-acquisition surveys remain context.
    public static HashSet<string> Resolve(SurveyScenePublication survey, string windowRef, string executable)
    {
        if (survey.PublicationKind != PublicationKind.Survey || string.IsNullOrEmpty(survey.EpisodeId))
            throw new InvalidDataException("Missing source survey episode.");
        var records = survey.WorldObjects;
        var windows = records.Where(r => r.WorldObject.ObjectKind == WorldObjectKind.WindowObject).ToArray();
        var accessibility = records.Where(r => r.WorldObject.ObjectKind == WorldObjectKind.AccessibilityElement).ToArray();
        var topology = SingleAcquisition(windows);
        var provider = SingleAcquisition(accessibility);
        if (topology.Packet == provider.Packet || topology.Interval.StartedAtMonotonicTicks > provider.Interval.StartedAtMonotonicTicks)
            throw new InvalidDataException("The owned window must be observed in the native topology of the recorded accessibility acquisition.");

        var objects = records.Select(r => r.WorldObject).ToArray();
        var members = Resolve(objects, windowRef, executable);
        var window = windows.Single(r => r.WorldObject.WorldObjectId == windowRef).WorldObject;
        var hwnd = Property(window, "windowHandleEvidence");
        var owner = Property(window, "ownerWindowHandleEvidence");
        if (!long.TryParse(owner, out var ownerHandle) || ownerHandle <= 0 || owner == hwnd ||
            windows.Count(r => Property(r.WorldObject, "windowHandleEvidence") == owner &&
                r.WorldObject.ProcessInstanceEvidence == window.ProcessInstanceEvidence) != 1 ||
            windows.Count(r => Property(r.WorldObject, "windowHandleEvidence") == hwnd) != 1 ||
            Property(window, "isForeground") != "True" || Property(window, "isOwnedWindow") != "True" ||
            Property(window, "sceneVisible") != "True" || Property(window,"sceneObservation") != survey.EpisodeId ||
            Property(window, "sceneAlignment") != "stable")
            throw new InvalidDataException("A scoped survey requires one presented foreground native window and its observed process owner.");

        // Direct UIA report authenticates the provider's own native HWND. Its
        // workbook-reported duplicate may still exist in the complete scene.
        var roots = accessibility.Select(r => r.WorldObject).Where(n => members.Contains(n.WorldObjectId) &&
            n.ParentWorldObjectId == windowRef && Property(n, "providerId") == "uia" &&
            Property(n, "controlType") == "Window" && Property(n, "nativeWindowHandleEvidence") == hwnd &&
            Property(n, "sceneReportedSurfaceRef") == windowRef && Property(n, "sceneOwnerSurfaceRef") == windowRef &&
            Property(n, "sceneOwnerReason") == "nearest-direct-native-surface").ToArray();
        if (roots.Length != 1 || string.IsNullOrEmpty(Property(roots[0], "reportedWindowEvidenceId")) ||
            survey.ObservationIntervals.Count(item => item.SourceRef == Property(roots[0], "reportedWindowEvidenceId") &&
                item.WindowScopeRef == item.SourceRef && Equals(item.Interval, topology.Interval)) != 1)
            throw new InvalidDataException("An independently reported native provider root in the selected survey window is required.");
        return members;
    }

    private static (string Packet, CaptureInterval Interval) SingleAcquisition(SurveyObjectRecord[] records)
    {
        if (records.Length == 0)
            throw new InvalidDataException("The source omits a required native acquisition.");
        string? packet = null;
        CaptureInterval? interval = null;
        foreach (var record in records)
        {
            var lineage = record.WorldObject.Lineage;
            if (lineage is null || lineage.SourcePacketIds.Count != 1 || string.IsNullOrWhiteSpace(lineage.SourcePacketIds[0]) ||
                lineage.ObservationIds.Count != 1 || string.IsNullOrWhiteSpace(lineage.ObservationIds[0]) ||
                record.ObservationIntervals.Count != 1)
                throw new InvalidDataException("An aggregated or untraceable object cannot establish a single presented survey surface.");
            var current = record.ObservationIntervals[0];
            packet ??= lineage.SourcePacketIds[0];
            interval ??= current;
            if (packet != lineage.SourcePacketIds[0] || !interval.Equals(current) || current.StartedAtMonotonicTicks <= 0 ||
                current.EndedAtMonotonicTicks < current.StartedAtMonotonicTicks || string.IsNullOrWhiteSpace(current.EndedAtUtc) ||
                record.FirstObservedAt != current.EndedAtUtc || record.LastObservedAt != current.EndedAtUtc)
                throw new InvalidDataException("A scoped survey cannot combine multiple native topology or provider samples.");
        }
        return (packet!, interval!);
    }
}
