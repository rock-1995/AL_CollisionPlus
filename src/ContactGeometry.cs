using System.Numerics;

namespace ALCollisionPlus;

internal static class ContactGeometry
{
    internal readonly record struct Bounds(Vector3 Low, Vector3 High)
    {
        internal Bounds Include(in Bounds other) => new(Vector3.Min(Low, other.Low), Vector3.Max(High, other.High));

        internal bool Overlaps(in Bounds other, Vector3 shift) =>
            Low.X + shift.X <= other.High.X && High.X + shift.X >= other.Low.X &&
            Low.Y + shift.Y <= other.High.Y && High.Y + shift.Y >= other.Low.Y &&
            Low.Z + shift.Z <= other.High.Z && High.Z + shift.Z >= other.Low.Z;
    }

    internal readonly record struct Shape(Vector3 A, Vector3 B, float RadiusA, float RadiusB)
    {
        internal Bounds Envelope => new(Vector3.Min(A - new Vector3(RadiusA), B - new Vector3(RadiusB)),
            Vector3.Max(A + new Vector3(RadiusA), B + new Vector3(RadiusB)));
        internal Shape Translate(Vector3 offset) => new(A + offset, B + offset, RadiusA, RadiusB);

        internal float PlaneGap(Vector3 point, Vector3 normal, Vector3 offset) =>
            MathF.Min(Vector3.Dot(A - point, normal) - RadiusA, Vector3.Dot(B - point, normal) - RadiusB)
            + Vector3.Dot(offset, normal);
    }

    internal readonly record struct Pair(Vector3 Delta, float Reach)
    {
        internal float Gap => Delta.Length() - Reach;
        internal bool Overlaps => Reach > 0 && Delta.LengthSquared() < Reach * Reach;
    }

    internal static Pair Closest(in Shape receiver, in Shape obstacle)
    {
        if (obstacle.RadiusA == obstacle.RadiusB || obstacle.A == obstacle.B)
            return new(BreastSurfaceFit.ClosestSegments(receiver.A, receiver.B, obstacle.A, obstacle.B, out _),
                receiver.RadiusA + MathF.Max(obstacle.RadiusA, obstacle.RadiusB));

        // A tapered source can touch with its wider end even when that end
        // is farther from the receiver axis. Minimize distance minus radius
        // over each interval where the receiver's closest point is affine.
        var u = receiver.B - receiver.A;
        var v = obstacle.B - obstacle.A;
        var w = receiver.A - obstacle.A;
        float u2 = u.LengthSquared();
        float atStart = u2 > 0 ? -Vector3.Dot(u, w) / u2 : 0;
        float rate = u2 > 0 ? Vector3.Dot(u, v) / u2 : 0;
        float first = 0, second = 0;
        if (rate != 0)
        {
            float t0 = -atStart / rate;
            float t1 = (1 - atStart) / rate;
            first = Math.Clamp(MathF.Min(t0, t1), 0, 1);
            second = Math.Clamp(MathF.Max(t0, t1), 0, 1);
        }
        float taper = obstacle.RadiusB - obstacle.RadiusA;
        float reach = receiver.RadiusA + obstacle.RadiusA;
        float bestGap = float.PositiveInfinity;
        Pair best = default;
        void Check(float low, float high)
        {
            if (low >= high) return;
            float projection = atStart + rate * ((low + high) * .5f);
            var origin = w;
            var direction = -v;
            if (projection >= 1) origin += u;
            else if (projection > 0)
            {
                origin += u * atStart;
                direction += u * rate;
            }
            float t = TaperMinimum(origin, direction, taper, low, high);
            var candidate = new Pair(origin + direction * t, reach + taper * t);
            float gap = candidate.Gap;
            if (gap < bestGap) { bestGap = gap; best = candidate; }
        }
        Check(0, first);
        Check(first, second);
        Check(second, 1);
        return best;
    }

    private static float TaperMinimum(Vector3 origin, Vector3 direction, float taper, float low, float high)
    {
        float speed = direction.Length();
        if (taper >= speed) return high;
        if (taper <= -speed) return low;
        float closest = -Vector3.Dot(origin, direction) / (speed * speed);
        float height = (origin + direction * closest).Length();
        return Math.Clamp(closest + height * taper / (speed * MathF.Sqrt((speed - taper) * (speed + taper))), low, high);
    }

    internal static Vector3 Separation(in Shape receiver, in Shape obstacle, in Pair pair, Vector3 entry)
    {
        float distance = pair.Delta.Length();
        if (entry.LengthSquared() > 0)
        {
            float signed = Vector3.Dot(pair.Delta, entry);
            if (signed <= 0)
            {
                var tangent = pair.Delta - entry * signed;
                float depth = MathF.Sqrt(MathF.Max(0, pair.Reach * pair.Reach - tangent.LengthSquared())) - signed;
                return entry * depth;
            }
        }
        var normal = distance > 1e-6f ? pair.Delta / distance : CrossingNormal(receiver, obstacle);
        return normal * (pair.Reach - distance);
    }

    private static Vector3 CrossingNormal(in Shape receiver, in Shape obstacle)
    {
        var u = receiver.B - receiver.A;
        var v = obstacle.B - obstacle.A;
        var normal = Vector3.Cross(u, v);
        if (normal.LengthSquared() <= 1e-12f)
        {
            var axis = u.LengthSquared() > v.LengthSquared() ? u : v;
            if (axis.LengthSquared() == 0) return Vector3.UnitY;
            axis = Vector3.Normalize(axis);
            normal = Vector3.Cross(axis, MathF.Abs(axis.X) < .75f ? Vector3.UnitX : Vector3.UnitY);
        }
        var centers = (receiver.A + receiver.B) - (obstacle.A + obstacle.B);
        return Vector3.Normalize(Vector3.Dot(normal, centers) < 0 ? -normal : normal);
    }
}
