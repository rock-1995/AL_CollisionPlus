using System.Numerics;

namespace ALCollisionPlus;

internal static class BreastGeometry
{
    internal readonly record struct Radii(float Root, float Middle, float Tip)
    {
        internal Radii Scale(float scale) => new(Root * scale, Middle * scale, Tip * scale);
        internal float Maximum => MathF.Max(Root, MathF.Max(Middle, Tip));
    }

    internal readonly record struct Pose(Vector3 Root, Vector3 Middle, Vector3 Third, Vector3 Anchor)
    {
        internal Vector3 TipCenter => (Third + Anchor) * .5f;

        internal Radii Measure(BreastSurfaceIndex surface) => new(
            surface.Clearance(Root, Middle),
            surface.Clearance(Middle, Third),
            MathF.Max(0, MathF.Min(Vector3.Distance(Third, Anchor) * .5f, surface.Clearance(TipCenter))));

        internal void Place(in Radii radii, Span<ContactGeometry.Shape> shapes)
        {
            var axis = Middle - Root;
            float length = axis.Length();
            // Move the rear hemisphere's center forward just enough to put
            // its outer end at bust01 at every configured radius.
            float rootRadius = MathF.Min(length, radii.Root);
            var first = rootRadius > 0 ? Root + axis * (rootRadius / length) : Root;
            shapes[0] = new(first, Middle, rootRadius, rootRadius);
            shapes[1] = new(Middle, Third, radii.Middle, radii.Middle);
            float tipRadius = Third == Anchor ? 0 : radii.Tip;
            var tip = TipCenter;
            shapes[2] = new(tip, tip, tipRadius, tipRadius);
        }
    }

    internal const int PartCount = 3;
    internal static ReadOnlySpan<string> PartNames => names;
    private static readonly string[] names = { "root", "middle", "tip" };
}
