using UIMaps.Protocol;
using UIMaps.Protocol.V1;

namespace UiAtlas.Core.Windows.Tests;

public sealed class NativeControlLayoutTests
{
    [Theory]
    [InlineData(150, 78, 202, false)] // Same fixed-size edit, placed proportionally in the wider dialog.
    [InlineData(162, 78, 202, true)]  // A nearby edit does not track the recorded anchor.
    [InlineData(150, 112, 202, true)] // The same numeric ID on a different row still conflicts.
    [InlineData(150, 78, 186, true)]  // Fixed-size evidence cannot excuse a changed field width.
    public void FixedSizeNativeEditInResizedDialog(int x, int y, int width, bool conflict)
    {
        var recordedDialog = new RectPx { X = 3005, Y = 326, Width = 672, Height = 468 };
        var recordedField = new RectPx { X = 3134, Y = 404, Width = 202, Height = 26 };
        var liveDialog = new RectPx { X = 436, Y = 458, Width = 784, Height = 468 };
        var liveField = new RectPx { X = liveDialog.X + x, Y = liveDialog.Y + y, Width = width, Height = 26 };

        Assert.Equal(conflict, NativeControlLayout.Conflicts(liveField, liveDialog, recordedField, recordedDialog));
        Assert.Equal(conflict, NativeControlLayout.Conflicts(recordedField, recordedDialog, liveField, liveDialog));
    }
}
