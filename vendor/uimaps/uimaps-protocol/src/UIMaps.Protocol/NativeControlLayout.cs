using UIMaps.Protocol.V1;

namespace UIMaps.Protocol;

/// <summary>Geometry can contradict an identity, but cannot establish one.</summary>
public static class NativeControlLayout
{
    private const double PixelTolerance = 4;

    private static bool SameAnchor(double offset, double otherOffset, int extent, int otherExtent) =>
        Math.Abs(offset - otherOffset) <= PixelTolerance ||
        Math.Abs(offset / extent - otherOffset / otherExtent) * Math.Max(extent, otherExtent) <= PixelTolerance;

    public static bool Conflicts(RectPx box, RectPx owner, RectPx otherBox, RectPx otherOwner)
    {
        if (owner.Width <= 0 || owner.Height <= 0 || otherOwner.Width <= 0 || otherOwner.Height <= 0) return false;
        double[] Fixed(RectPx b, RectPx o) => [b.X - (double)o.X, b.Y - (double)o.Y, b.Width, b.Height];
        var a = Fixed(box, owner); var b = Fixed(otherBox, otherOwner);
        // Fixed-size controls can keep a pixel offset or track a proportional
        // anchor when their form resizes. Require each offset to agree within
        // the pixel tolerance, evaluated at the larger size for symmetry.
        if (Math.Abs(a[2] - b[2]) <= PixelTolerance && Math.Abs(a[3] - b[3]) <= PixelTolerance &&
            SameAnchor(a[0], b[0], owner.Width, otherOwner.Width) &&
            SameAnchor(a[1], b[1], owner.Height, otherOwner.Height)) return false;
        double[] Relative(double[] value, RectPx o) => [value[0] / o.Width, value[1] / o.Height, value[2] / o.Width, value[3] / o.Height];
        return Relative(a, owner).Zip(Relative(b, otherOwner)).Any(p => Math.Abs(p.First - p.Second) > .035);
    }
}
