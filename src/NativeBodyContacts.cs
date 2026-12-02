using HarmonyLib;
using MagicaCloth2;
using UnityEngine;
using NQuaternion = System.Numerics.Quaternion;
using NVector = System.Numerics.Vector3;
using Shape = ALCollisionPlus.ContactGeometry.Shape;
using ShapeBounds = ALCollisionPlus.ContactGeometry.Bounds;

namespace ALCollisionPlus;

// Each breast keeps its own approach history. Native source reads are shared.
internal sealed class NativeBodyContacts : IDisposable
{
    internal readonly record struct GroundContact(int Part, Shape Receiver, NVector Point, NVector Normal);

    private static int pass;
    private static readonly Dictionary<IntPtr, Source> sources = new();
    internal static void BeginPass() => pass++;

    internal static void Install(Harmony harmony)
    {
        var callback = new HarmonyMethod(typeof(NativeBodyContacts), nameof(ParametersChanged));
        harmony.Patch(AccessTools.Method(typeof(ColliderComponent), nameof(ColliderComponent.UpdateParameters)), postfix: callback);
        foreach (var type in new[] { typeof(ColliderComponent), typeof(MagicaSphereCollider), typeof(MagicaCapsuleCollider) })
            foreach (var method in AccessTools.GetDeclaredMethods(type))
                if (method.Name.StartsWith("SetSize", StringComparison.Ordinal)) harmony.Patch(method, postfix: callback);
    }

    private static void ParametersChanged(ColliderComponent __instance)
    {
        if (sources.Count > 0 && __instance is not null && sources.TryGetValue(__instance.Pointer, out var source))
            source.Dirty = true;
    }

    private static NVector V(Vector3 v) => new(v.x, v.y, v.z);
    private static Vector3 V(NVector v) => new(v.X, v.Y, v.Z);

    private sealed class Source
    {
        internal readonly ColliderComponent Collider;
        internal readonly Transform Transform;
        internal readonly MagicaCapsuleCollider Capsule;
        internal readonly bool IsPlane;
        internal NVector PlaneNormal;
        internal int References;
        internal bool Active, Dirty = true;
        internal Shape Previous, Current;
        internal ShapeBounds Bounds;
        internal NQuaternion RotationDelta = NQuaternion.Identity;
        private NQuaternion rotation = NQuaternion.Identity;
        private Vector3 size, localCenter;
        private int axis, updated = -1;
        private bool reverse, aligned;

        internal Source(ColliderComponent collider)
        {
            Collider = collider;
            Transform = collider.transform;
            Capsule = collider.TryCast<MagicaCapsuleCollider>();
            IsPlane = collider.TryCast<MagicaPlaneCollider>() is not null;
        }

        internal void Update()
        {
            if (updated == pass) return;
            bool continuous = updated == pass - 1 && Active;
            updated = pass;
            // Some game colliders live on inactive GameObjects but still
            // publish usable geometry. Honor the component's enabled flag.
            Active = Collider != null && Collider.enabled;
            if (!Active) return;
            Previous = Current;
            if (Dirty)
            {
                size = Collider.GetSize();
                localCenter = Collider.center;
                if (Capsule is not null)
                {
                    axis = (int)Capsule.direction;
                    reverse = Capsule.reverseDirection;
                    aligned = Capsule.alignedOnCenter;
                }
                Dirty = false;
            }
            Transform.GetPositionAndRotation(out var position, out var q);
            var scale = Transform.lossyScale;
            var nextRotation = new NQuaternion(q.x, q.y, q.z, q.w);
            RotationDelta = continuous ? nextRotation * NQuaternion.Conjugate(rotation) : NQuaternion.Identity;
            rotation = nextRotation;
            // Match Magica's mirrored center and component-wise world scale.
            var sign = new NVector(MathF.Sign(scale.x), MathF.Sign(scale.y), MathF.Sign(scale.z));
            var center = V(position) + NVector.Transform(V(localCenter) * sign, nextRotation) * NVector.Abs(V(scale));
            if (IsPlane)
            {
                Current = new(center, center, 0, 0);
                PlaneNormal = NVector.Transform(NVector.UnitY, nextRotation);
            }
            else if (Capsule is null)
            {
                float radius = size.x * MathF.Abs(scale.x);
                Current = new(center, center, radius, radius);
            }
            else
            {
                float axisScale = axis == 0 ? scale.x : axis == 1 ? scale.y : scale.z;
                float absolute = MathF.Abs(axisScale);
                float a = size.x * absolute, b = size.y * absolute, length = size.z * absolute;
                var local = axis == 0 ? NVector.UnitX : axis == 1 ? NVector.UnitY : NVector.UnitZ;
                var direction = NVector.Transform(local, nextRotation) * (axisScale < 0 ? -1 : 1) * (reverse ? -1 : 1);
                float first = aligned ? MathF.Max(0, length * .5f - a) : 0;
                float second = aligned ? MathF.Max(0, length * .5f - b) : MathF.Max(0, length - a - b);
                Current = new(center + direction * first, center - direction * second, a, b);
            }
            Bounds = Current.Envelope;
            if (!continuous) Previous = Current;
        }
    }

    private sealed class Contact : IDisposable
    {
        internal readonly Source Source;
        private readonly NVector[] entryNormals = new NVector[BreastGeometry.PartCount];
        private int touching;
        internal bool Touching(int part) => (touching & (1 << part)) != 0;
        internal NVector EntryNormal(int part) => Touching(part) ? entryNormals[part] : default;

        internal Contact(ColliderComponent collider)
        {
            if (!sources.TryGetValue(collider.Pointer, out Source))
                sources.Add(collider.Pointer, Source = new Source(collider));
            Source.References++;
        }

        internal void Prepare(Shape[] previous, Shape[] current, ReadOnlySpan<ShapeBounds> bounds,
            in ShapeBounds envelope, bool hasPrevious)
        {
            Source.Update();
            int previousTouching = touching;
            touching = 0;
            if (!Source.Active || Source.IsPlane || !envelope.Overlaps(Source.Bounds, default)) return;
            for (int i = 0; i < current.Length; i++)
            {
                if (current[i].RadiusA <= 0 || !bounds[i].Overlaps(Source.Bounds, default)) continue;
                var pair = ContactGeometry.Closest(current[i], Source.Current);
                // Only an actual overlap can create or retain a contact.
                // The completed pose supplies direction for deep crossings.
                if (!pair.Overlaps) continue;
                var direction = pair.Delta;
                int flag = 1 << i;
                if (hasPrevious && (previousTouching & flag) != 0 && entryNormals[i].LengthSquared() > 0)
                    direction = NVector.Transform(entryNormals[i], Source.RotationDelta);
                else if (hasPrevious && previous[i].RadiusA > 0)
                {
                    var before = ContactGeometry.Closest(previous[i], Source.Previous).Delta;
                    if (before.LengthSquared() > 1e-12f) direction = before;
                }
                touching |= flag;
                entryNormals[i] = direction.LengthSquared() > 1e-12f ? NVector.Normalize(direction) : default;
            }
        }

        internal void Project(Shape[] receivers, ReadOnlySpan<ShapeBounds> bounds, in ShapeBounds envelope, ref NVector correction)
        {
            if (!Source.Active) return;
            if (Source.IsPlane)
            {
                float gap = 0;
                foreach (var receiver in receivers)
                    if (receiver.RadiusA > 0)
                        gap = MathF.Min(gap, receiver.PlaneGap(Source.Current.A, Source.PlaneNormal, correction));
                correction -= Source.PlaneNormal * gap;
                return;
            }
            if (!envelope.Overlaps(Source.Bounds, correction)) return;
            for (int i = 0; i < receivers.Length; i++)
            {
                if (receivers[i].RadiusA <= 0 || !bounds[i].Overlaps(Source.Bounds, correction)) continue;
                var receiver = receivers[i].Translate(correction);
                var pair = ContactGeometry.Closest(receiver, Source.Current);
                if (pair.Overlaps) correction += ContactGeometry.Separation(receiver, Source.Current, pair, EntryNormal(i));
            }
        }

        public void Dispose()
        {
            if (--Source.References == 0) sources.Remove(Source.Collider.Pointer);
        }
    }

    private readonly Dictionary<IntPtr, Contact> contacts = new();
    private readonly List<Contact> ordered = new();
    private readonly HashSet<IntPtr> used = new();
    private readonly List<IntPtr> stale = new();
    private MagicaPlaneCollider support;
    private Transform supportTransform;
    private NVector filteredOffset;
    private Quaternion previousRotation = Quaternion.identity;
    private bool hasSupport;

    internal void Replace(List<ColliderComponent> targets, Shape[] previous, Shape[] current, bool hasPrevious,
        List<GroundContact> ground, Vector3 root, float nativeRadius, Transform frame, float limit,
        CollisionTrace trace, string traceScope)
    {
        MatchTargets(targets);
        targets.Clear();
        Span<ShapeBounds> bounds = stackalloc ShapeBounds[BreastGeometry.PartCount];
        var envelope = new ShapeBounds(new NVector(float.PositiveInfinity), new NVector(float.NegativeInfinity));
        float maxRadius = 0;
        for (int i = 0; i < current.Length; i++)
        {
            if (current[i].RadiusA <= 0) continue;
            bounds[i] = current[i].Envelope;
            envelope = envelope.Include(bounds[i]);
            maxRadius = MathF.Max(maxRadius, current[i].RadiusA);
        }
        foreach (var contact in ordered) contact.Prepare(previous, current, bounds, envelope, hasPrevious);
        if (trace != null) TraceContacts(trace, traceScope, current, ground);

        // All constraints project the same translation. The second shape can
        // use the first shape's correction even when one hand overlaps both.
        NVector wanted = default;
        float tolerance = maxRadius * 1e-4f;
        for (int iteration = 0; iteration < 6; iteration++)
        {
            var before = wanted;
            foreach (var contact in ordered) contact.Project(current, bounds, envelope, ref wanted);
            foreach (var plane in ground)
            {
                float gap = plane.Receiver.PlaneGap(plane.Point, plane.Normal, wanted);
                if (gap < 0) wanted -= plane.Normal * gap;
            }
            if (NVector.DistanceSquared(before, wanted) <= tolerance * tolerance) break;
        }
        float wantedLength = wanted.Length();
        trace?.Write("06-Combined correction", traceScope, $"root={CollisionTrace.V(root)}, rawCorrection={CollisionTrace.V(wanted)}, rawLength={CollisionTrace.F(wantedLength)}, limit={CollisionTrace.F(limit)}, clamped={limit>0 && wantedLength>limit}");
        if (limit > 0 && wantedLength > limit) wanted *= limit / wantedLength;
        var rotation = frame != null ? frame.rotation : Quaternion.identity;
        float alpha = 1 - MathF.Exp(-18 * Time.deltaTime);
        if (hasSupport)
        {
            // Smooth only the correction while carrying it with the animated
            // torso. Turning or translating the actor adds no apparent lag.
            var transported = V((rotation * Quaternion.Inverse(previousRotation)) * V(filteredOffset));
            filteredOffset = NVector.Lerp(transported, wanted, alpha);
        }
        else filteredOffset = wanted * alpha;
        previousRotation = rotation;
        float length = filteredOffset.Length();
        if (limit > 0 && length > limit)
        {
            filteredOffset *= limit / length;
            length = limit;
        }
        if (length <= tolerance)
        {
            trace?.Write("06-Support plane", traceScope, $"released: filteredCorrection={CollisionTrace.V(filteredOffset)}, filteredLength={CollisionTrace.F(length)}, releaseThreshold={CollisionTrace.F(tolerance)}");
            if (hasSupport && support != null) support.enabled = false;
            hasSupport = false;
            filteredOffset = default;
            return;
        }
        var normal = filteredOffset / length;
        if (support == null)
        {
            var go = new GameObject("ALCollisionPlus_CombinedContact");
            UnityEngine.Object.DontDestroyOnLoad(go);
            supportTransform = go.transform;
            support = go.AddComponent<MagicaPlaneCollider>();
        }
        // A plane with its boundary one native particle radius behind the
        // desired root submits the displacement through BoneSpring.
        supportTransform.SetPositionAndRotation(root + V(filteredOffset - normal * nativeRadius),
            Quaternion.FromToRotation(Vector3.up, V(normal)));
        if (!hasSupport) support.enabled = true;
        hasSupport = true;
        targets.Add(support);
        trace?.Write("06-Support plane", traceScope, $"published={CollisionTrace.Name(support)}, filteredCorrection={CollisionTrace.V(filteredOffset)}, alpha={CollisionTrace.F(alpha)}, planePosition={CollisionTrace.V(supportTransform.position)}, planeNormal={CollisionTrace.V(supportTransform.up)}");
    }

    private void MatchTargets(List<ColliderComponent> targets)
    {
        bool same = targets.Count == ordered.Count;
        if (same)
            for (int i = 0; i < targets.Count; i++)
                if (targets[i].Pointer != ordered[i].Source.Collider.Pointer) { same = false; break; }
        if (same) return;
        used.Clear();
        ordered.Clear();
        foreach (var source in targets)
        {
            used.Add(source.Pointer);
            if (!contacts.TryGetValue(source.Pointer, out var contact))
                contacts.Add(source.Pointer, contact = new Contact(source));
            ordered.Add(contact);
        }
        stale.Clear();
        foreach (var item in contacts) if (!used.Contains(item.Key)) stale.Add(item.Key);
        foreach (var key in stale) { contacts[key].Dispose(); contacts.Remove(key); }
    }

    private void TraceContacts(CollisionTrace trace, string scope, Shape[] receivers, List<GroundContact> ground)
    {
        trace.Read("05-Contact geometry", scope, () =>
        {
            int active = 0, touching = 0;
            var rows = new List<string>();
            foreach (var contact in ordered)
            {
                var source = contact.Source;
                var collider = source.Collider;
                if (collider == null) continue;
                bool arm = CollisionTrace.IsArm(collider.name);
                if (!source.Active)
                {
                    if (arm) rows.Add($"{CollisionTrace.Name(collider)}: enabled={collider.enabled}");
                    continue;
                }
                active++;
                for (int i = 0; i < receivers.Length; i++)
                {
                    var receiver = receivers[i];
                    if (receiver.RadiusA <= 0) continue;
                    float gap = source.IsPlane ? receiver.PlaneGap(source.Current.A, source.PlaneNormal, default)
                        : ContactGeometry.Closest(receiver, source.Current).Gap;
                    if (gap < 0) touching++;
                    if (arm || gap < 0)
                        rows.Add($"{CollisionTrace.Name(collider)}/{BreastGeometry.PartNames[i]}: gap={CollisionTrace.F(gap)}, entryNormal={CollisionTrace.V(contact.EntryNormal(i))}");
                }
            }
            foreach (var plane in ground)
                rows.Add($"ground/{BreastGeometry.PartNames[plane.Part]}: gap={CollisionTrace.F(plane.Receiver.PlaneGap(plane.Point, plane.Normal, default))}, point={CollisionTrace.V(plane.Point)}, normal={CollisionTrace.V(plane.Normal)}");
            return $"sources={ordered.Count}, valid={active}, overlappingPairs={touching}, groundPlanes={ground.Count}; " + string.Join("; ", rows);
        });
    }

    public void Dispose()
    {
        foreach (var contact in contacts.Values) contact.Dispose();
        contacts.Clear();
        ordered.Clear();
        if (support != null)
        {
            support.enabled = false;
            UnityEngine.Object.Destroy(support.gameObject);
            support = null;
        }
        hasSupport = false;
        filteredOffset = default;
    }
}
