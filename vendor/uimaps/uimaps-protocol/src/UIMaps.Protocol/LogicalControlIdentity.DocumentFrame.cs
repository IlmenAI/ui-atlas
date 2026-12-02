using UIMaps.Protocol.V1;

namespace UIMaps.Protocol;

public static partial class LogicalControlIdentity
{
    // A LibreOffice document frame can expose its client twice. Only project the
    // prefix directly below the accessibility window for the very same HWND.
    private static Part[] DocumentFramePath(string executable, IReadOnlyList<WorldObject> original, int start, Part[] parts)
    {
        if (original.Count < 3 || start > 1) return parts;
        var owner = original[0];
        var window = original[1];
        if (!IsOfficeDocumentFrame(executable, owner, window)) return parts;
        var provider = Property(window, "providerId");
        var uia = provider == "uia";
        var child = original[2];
        var windowIndex = 1 - start;
        var childIndex = 2 - start;
        if (!Attached(child, window) || Property(child, "providerId") != provider
            || Reviewed(parts[0]) || Reviewed(parts[windowIndex])) return parts;

        // A real toolbar, document, tab, dialog or named command remains a path
        // component even when its label happens to be the filename.
        var result = parts;
        if (!uia && start == 0)
        {
            result = (Part[])parts.Clone();
            result[windowIndex] = TitleContent(parts[windowIndex]);
        }
        if (original.Count == 3 || Reviewed(parts[childIndex]) || child.Name != owner.Name || HasOwnHandle(child)) return result;
        var inner = original[3];
        if (!Attached(inner, child) || Property(inner, "providerId") != provider) return result;
        if (uia)
        {
            if (child.Role == "title bar" && Property(child, "controlType") == "TitleBar" && Property(child, "automationId") == "TitleBar"
                && Property(child, "className").Length == 0)
            {
                // The provider also reports an empty Name for this built-in
                // title bar. Its role and stable TitleBar locator identify it.
                result = (Part[])parts.Clone();
                result[childIndex] = parts[childIndex] with { Name = "" };
                return result;
            }
            if (child.Role.Length == 0 && Property(child, "controlType").Length == 0 && Transparent(child))
                return Without(parts, childIndex);
            return result;
        }

        if (!ClientPane(child)) return result;
        if (ReferenceEquals(result, parts)) result = (Part[])parts.Clone();
        result[childIndex] = TitleContent(parts[childIndex]);
        // Keep one client pane. The optional outer copy occupies the provider
        // window's own rectangle; an independently positioned pane is distinct.
        if (original.Count > 4 && window.BoundsPx is { Width: > 0, Height: > 0 } && window.BoundsPx.Equals(child.BoundsPx)
            && inner.Name == owner.Name && ClientPane(inner) && !Reviewed(parts[childIndex + 1]))
        {
            result[childIndex + 1] = TitleContent(parts[childIndex + 1]);
            return Without(result, childIndex);
        }
        return result;
    }

    internal static string DocumentModule(string executable, WorldObject owner, Description identity)
    {
        var parts = identity.Parts;
        if (parts.Length < 3) return "";
        var window = parts[0].Original.ObjectKind == WorldObjectKind.WindowObject ? parts[1].Original : parts[0].Original;
        if (!IsOfficeDocumentFrame(executable, owner, window) || Reviewed(parts[0])) return "";
        // The application appends its module to the document title. Require the
        // same module in both frames; Calc and Writer share an executable/class.
        const string separator = " — LibreOffice ";
        var offset = owner.Name.LastIndexOf(separator, StringComparison.Ordinal);
        return offset > 0 ? Normalize(owner.Name[(offset + separator.Length)..]) : "";
    }

    private static bool IsOfficeDocumentFrame(string executable, WorldObject owner, WorldObject window)
    {
        if (!IsOffice(executable) || owner.ObjectKind != WorldObjectKind.WindowObject || Property(owner, "className") != "SALFRAME"
            || !IsOffice(Property(owner, "processName")) || string.IsNullOrWhiteSpace(owner.Name)
            || owner.ProcessInstanceEvidence.Length == 0 || !Attached(window, owner)
            || window.Name != owner.Name || Property(window, "controlType") != "Window") return false;
        var handle = Property(owner, "windowHandleEvidence");
        var rootOwner = Property(owner, "rootOwnerWindowHandleEvidence");
        if (!long.TryParse(handle, out var hwnd) || hwnd <= 0 || Property(window, "nativeWindowHandleEvidence") != handle
            || Property(owner, "isOwnedWindow").Equals("true", StringComparison.OrdinalIgnoreCase)
            || rootOwner.Length > 0 && rootOwner != handle) return false;
        return Property(window, "providerId") switch
        {
            "uia" => window.Role == "window" && Property(window, "className") == "SALFRAME",
            "msaa" => window.Role == "MSAA.Role9",
            _ => false
        };
    }

    private static bool IsOffice(string executable) => WindowsExecutableIdentity.ProcessName(executable)
        .Equals("soffice.bin", StringComparison.OrdinalIgnoreCase);
    private static bool Attached(WorldObject child, WorldObject parent) => child.ObjectKind == WorldObjectKind.AccessibilityElement
        && child.ProcessInstanceEvidence == parent.ProcessInstanceEvidence && Parent(child) == parent.WorldObjectId;
    private static bool Reviewed(Part part) => part.Variable.StartsWith("reviewed-", StringComparison.Ordinal);
    private static bool HasOwnHandle(WorldObject node) => Property(node, "nativeWindowHandleEvidence") is not ("" or "0");
    private static bool Transparent(WorldObject node) => Property(node, "className").Length == 0 && Property(node, "automationId").Length == 0
        && !HasOwnHandle(node) && Property(node, "supportedPatterns") is "" or "LegacyIAccessiblePatternIdentifiers.Pattern"
        && !Property(node, "isKeyboardFocusable").Equals("true", StringComparison.OrdinalIgnoreCase)
        && Property(node, "defaultAction").Length == 0;
    private static bool ClientPane(WorldObject node) => node.Role == "MSAA.Role10" && Property(node, "controlType") == "Pane"
        && Property(node, "providerId") == "msaa" && Transparent(node);
    private static Part TitleContent(Part part) => part with { Name = "{content}", Variable = "content" };
    private static Part[] Without(Part[] parts, int index) => [.. parts.AsSpan(0, index), .. parts.AsSpan(index + 1)];
}
