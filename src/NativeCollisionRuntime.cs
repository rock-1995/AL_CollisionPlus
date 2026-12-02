extern alias UnityCore;

using System.Diagnostics;
using System.Reflection;
using Character;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using MagicaCloth2;
using UnityEngine;
using ManagedSpanWrapper = UnityCore::UnityEngine.Bindings.ManagedSpanWrapper;
using Shape = ALCollisionPlus.ContactGeometry.Shape;
using NVector = System.Numerics.Vector3;

namespace ALCollisionPlus;

internal sealed partial class NativeCollisionRuntime : IDisposable
{
    private readonly Plugin plugin;
    private readonly Dictionary<IntPtr, Actor> actors = new();
    private readonly List<Transform> characterRoots = new();
    private readonly List<ColliderComponent> hairTargets = new();
    private readonly Il2CppStructArray<RaycastHit> hits = new(64);
    private float nextScan, nextReport;
    private bool disposed;
    private int faultCount, steps;
    private double elapsedMs;
    private float retryAt;
    internal string Status { get; private set; } = "Native collision: waiting for characters";
    internal NativeCollisionRuntime(Plugin plugin)
    {
        this.plugin = plugin;
        lastNativeStep = Time.unscaledTime;
        // Resolve only once. This keeps the collision plugin usable without the
        // pregnancy plugin and avoids per-vertex/per-frame reflection.
        var type = Type.GetType("ALPregnancy.NativeCollisionBridge, AL_Pregnancy", false);
        var refresh = type?.GetMethod("RefreshInput", BindingFlags.Public | BindingFlags.Static);
        if (refresh != null)
            NativeBodyShape.RefreshInput = (Action<SkinnedCollisionHelper>)Delegate.CreateDelegate(typeof(Action<SkinnedCollisionHelper>), refresh);
        else if (BepInEx.Unity.IL2CPP.IL2CPPChainloader.Instance.Plugins.ContainsKey("local.al.pregnancy.preview"))
            throw new InvalidOperationException("Native Collision Plus needs AL_Pregnancy 0.3.4 or later to refresh inactive belly inputs. Install the paired DLLs.");
    }

    internal void PollDisabled()
    {
        if (disposed) return;
        PollDiagnostics();
        if (!IsEnabled(plugin.BreastScales))
        {
            if (actors.Count != 0) Clear();
            Status = "Native collision OFF: added colliders removed; original parameters restored";
        }
    }

    private bool IsEnabled(in BreastGeometry.Radii scales) => plugin.Enabled.Value && scales.Maximum > 0 &&
        plugin.MaxCharacters.Value > 0 && (plugin.BreastAbdomen.Value || plugin.BreastBody.Value || plugin.BreastGround.Value || plugin.BreastHair.Value);

    internal void BodyShapeChanged(HumanBody body)
    {
        var human = body?._human;
        if (human != null && actors.TryGetValue(human.Pointer, out var actor) && actor.BodyPointer == body.Pointer)
            actor.ShapeRevision++;
    }

    internal void Step()
    {
        if (disposed) return;
        PollDisabled();
        var trace = BeginTrace();
        var scales = plugin.BreastScales;
        if (!IsEnabled(scales) || Time.unscaledTime < retryAt)
        {
            trace?.Write("01-Character scan", "runtime", $"SKIP: Collision is disabled, no collider has a positive radius scale, the character limit is zero or lower, all contact options are off, or a retry is pending. retryAt={CollisionTrace.F(retryAt)}");
            trace?.Write("02-Character binding", "runtime", "SKIP: Collision runtime inactive");
            trace?.Write("03-Breast collider fitting", "runtime", "SKIP: Collision runtime inactive");
            TraceSkipped(trace, "runtime", "Collision runtime inactive. Added contacts were skipped");
            return;
        }
        long start = plugin.DiagnosticsEnabled ? Stopwatch.GetTimestamp() : 0;
        try
        {
            bool publish = plugin.BreastBody.Value || plugin.BreastHair.Value;
            if (Time.unscaledTime >= nextScan) { Scan(); nextScan = Time.unscaledTime + 1; }
            if (trace != null) TraceScan(trace);
            if (trace != null && actors.Count == 0)
            {
                trace.Write("02-Character binding", "runtime", "SKIP: No characters are bound. See stage 01");
                trace.Write("03-Breast collider fitting", "runtime", "SKIP: No characters are bound");
                TraceSkipped(trace, "runtime", "No characters are bound");
            }
            // Stop publishing obstacles from disabled/reloading models immediately,
            // before processing any other actor's spring list.
            foreach (var actor in actors.Values)
            {
                actor.Active = IsActive(actor.Human) && actor.Human.Body?.GetObjBone() == actor.BoneObject;
                if (actor.Active)
                {
                    actor.Shape.RefreshHeight();
                    if (plugin.BreastAbdomen.Value) actor.Shape.Update();
                    foreach (var spring in actor.Springs) spring.ReadAuthoredPose();
                    if (trace != null) TraceActor(trace, actor);
                    actor.UpdateBreastRadii(trace);
                }
                actor.HasBreastContacts = false;
                foreach (var spring in actor.Springs)
                {
                    spring.ContactReady = actor.Active && spring.FitRevision == actor.ShapeRevision && spring.PlaceContacts(scales, publish);
                    if (!spring.ContactReady) spring.ResetPose();
                    if (spring.Sources?.Active.Count > 0) actor.HasBreastContacts = true;
                }
            }
            int springs = 0, obstacles = 0, waiting = 0;
            NativeBodyContacts.BeginPass();
            string waitingReason = null;
            foreach (var actor in actors.Values)
            {
                foreach (var spring in actor.Springs)
                {
                    string scope = trace == null ? null : TraceScope(actor, spring);
                    spring.Targets.Clear();
                    spring.BodyTargets.Clear();
                    if (!spring.ContactReady)
                    {
                        spring.BodyContacts.Dispose();
                        spring.Binding.Apply(spring.Targets, 0);
                        if (actor.Active) { waiting++; waitingReason = "Breast body geometry is still loading."; }
                        TraceSkipped(trace, scope, actor.Active ? "ContactReady=false. See stage 03" : "actor inactive");
                        continue;
                    }
                    foreach (var target in actors.Values)
                    {
                        if (!target.Active) continue;
                        if (plugin.BreastAbdomen.Value && target.Shape.Ready)
                        {
                            var belly = target.Shape.BellyColliders;
                            for (int i = 0; i < belly.Count; i++) spring.BodyTargets.Add(belly[i]);
                        }
                        if (plugin.BreastBody.Value && !ReferenceEquals(actor, target))
                            foreach (var otherSpring in target.Springs)
                                if (otherSpring.Sources != null) spring.BodyTargets.AddRange(otherSpring.Sources.Active);
                        var candidates = ReferenceEquals(actor, target) ? spring.SelfColliders : target.NativeColliders;
                        foreach (var candidate in candidates)
                        {
                            var c = candidate.Component;
                            bool abdomen = candidate.Abdomen;
                            // A fitted belly replaces the flat abdomen envelope.
                            if (abdomen && (!plugin.BreastAbdomen.Value || target.Shape.Ready)) continue;
                            if (!abdomen && !plugin.BreastBody.Value) continue;
                            if (candidate.Breast && (ReferenceEquals(actor, target) || target.HasBreastContacts)) continue;
                            // Self descendants were excluded once when this rig was bound.
                            // Shared Source.Update checks native validity once per pass.
                            spring.BodyTargets.Add(c);
                        }
                    }
                    UpdateGround(actor, spring);
                    if (trace != null) TraceCollection(trace, actor, spring);
                    float limit = actor.Shape.Height * plugin.LimitRatio.Value;
                    float nativeRadius = spring.Binding.RootRadius * spring.TeamScale;
                    spring.BodyContacts.Replace(spring.BodyTargets, spring.Previous, spring.Current, spring.HasCompletedPose,
                        spring.GroundContacts, ToUnity(spring.AuthoredPose.Root), nativeRadius, spring.Frame, limit, trace, scope);
                    spring.Targets.AddRange(spring.BodyTargets);
                    bool applied = spring.Binding.Apply(spring.Targets, limit);
                    if (trace != null)
                    {
                        TraceSubmission(trace, actor, spring, applied, nativeRadius);
                        TraceBeforeSolve(trace, actor, spring);
                    }
                    if (applied)
                    {
                        springs++; obstacles += spring.Targets.Count;
                        if (plugin.EnableLogging.Value && !spring.Reported)
                        {
                            spring.Reported = true;
                            plugin.Log.LogInfo($"[Native breast contact] root={spring.Root.name}, rootRadius={spring.Current[0].RadiusA:F4}, middleRadius={spring.Current[1].RadiusA:F4}, tipRadius={spring.Current[2].RadiusA:F4}, targets={spring.Targets.Count}, bodyActors={actors.Count}.");
                        }
                    }
                    else { waiting++; waitingReason = spring.Binding.FailureReason; }
                }
            }
            hairTargets.Clear();
            if (plugin.BreastHair.Value)
                foreach (var source in actors.Values)
                    if (source.Active) foreach (var spring in source.Springs)
                        if (spring.Sources != null) hairTargets.AddRange(spring.Sources.Active);
            foreach (var actor in actors.Values)
            {
                if (actor.Active) actor.Hair.Update(hairTargets);
                else actor.Hair.Dispose();
            }
            faultCount = 0;
            if (plugin.ShowStatusOverlay.Value)
                Status = $"Collision Plus {Plugin.Version}: native BoneSpring | actors={actors.Count}, active springs={springs}, waiting={waiting}, colliders={obstacles}\n" +
                    (waiting > 0 ? waitingReason : "Two capsules and a tip sphere per breast");
            if (plugin.DiagnosticsEnabled)
            {
                elapsedMs += (Stopwatch.GetTimestamp() - start) * 1000d / Stopwatch.Frequency;
                steps++;
                if (Time.unscaledTime >= nextReport)
                {
                    nextReport = Time.unscaledTime + 15;
                    plugin.Log.LogInfo($"[Native collision] actors={actors.Count}, springs={springs}, waiting={waiting}, colliderReferences={obstacles}, preparation={elapsedMs / Math.Max(1, steps):F3}ms/pass. Native solver cost is not included. {waitingReason}");
                    elapsedMs = 0; steps = 0;
                }
            }
        }
        catch (Exception error)
        {
            Clear();
            traceReceivers.Clear();
            retryAt = Time.unscaledTime + Math.Min(30, ++faultCount * 3);
            Status = "Native collision unavailable: original physics restored; see LogOutput.log";
            if (plugin.EnableLogging.Value) plugin.Log.LogError("[Native collision] Removed added colliders after failure: " + error);
            trace?.Write("ERROR", "runtime", error.ToString());
        }
    }

    // Cross-character and hair obstacles follow the completed native pose.
    internal void CaptureBreastContacts()
    {
        if (disposed) return;
        bool publish = plugin.BreastBody.Value || plugin.BreastHair.Value;
        try
        {
            foreach (var actor in actors.Values)
                if (actor.Active)
                    foreach (var spring in actor.Springs)
                        if (spring.ContactReady) spring.CapturePose(publish);
        }
        catch (Exception error)
        {
            Clear();
            retryAt = Time.unscaledTime + Math.Min(30, ++faultCount * 3);
            if (plugin.EnableLogging.Value) plugin.Log.LogError("[Native collision] Failed to publish the solved breast pose: " + error);
            pendingTrace?.Write("ERROR", "runtime", error.ToString());
            traceReceivers.Clear();
        }
        CompleteTrace();
    }

    private static bool IsActive(Human human) => human != null && !human.Disposed && !human.IsReloading &&
        human.IsActiveAndEnabled && human.HiPoly && human.Transform != null;

    private void Scan()
    {
        var keep = new HashSet<IntPtr>(); characterRoots.Clear();
        var humans = Human._list;
        if (humans != null)
            for (int i = 0; i < humans.Count; i++)
            {
                var human = humans[i];
                if (human == null || human.Disposed || human.Transform == null) continue;
                characterRoots.Add(human.Transform);
                if (!IsActive(human) || keep.Count >= plugin.MaxCharacters.Value) continue;
                var body = human.Body;
                var root = body?.GetObjBone();
                if (root == null) continue;
                keep.Add(human.Pointer);
                var setting = body.magicaSpringSetting;
                long signature = ((long)root.GetInstanceID() << 32) ^ (body.objHitBody?.GetInstanceID() ?? 0) ^ (setting?.Pointer.ToInt64() ?? 0);
                var entries = setting?.Get((HumanMagicaSpringSetting.Type)0, HumanMagicaSpringSetting.Side.All);
                if (entries != null) foreach (var entry in entries)
                    if (entry?.Spring != null)
                        signature = unchecked(signature * 31 + entry.Spring.GetInstanceID() + (entry.Spring.Process?.TeamId ?? 0));
                if (actors.TryGetValue(human.Pointer, out var existing))
                {
                    if (existing.Signature == signature) continue;
                    existing.Dispose(); actors.Remove(human.Pointer);
                }
                var actor = new Actor(human, signature, root);
                actors.Add(human.Pointer, actor);
                if (plugin.DiagnosticsEnabled) plugin.Log.LogInfo($"[Native bind] actor={human.GameObject.GetInstanceID()}, breastTeams={actor.Springs.Count}, bellyReady={actor.Shape.Ready}, height={actor.Shape.Height:F3}");
            }
        foreach (var key in actors.Keys.Where(key => !keep.Contains(key)).ToArray())
        { actors[key].Dispose(); actors.Remove(key); }
    }

    private static Vector3 ToUnity(NVector v) => new(v.X, v.Y, v.Z);
    private static NVector ToNumerics(Vector3 v) => new(v.x, v.y, v.z);

    private void UpdateGround(Actor actor, Spring spring)
    {
        spring.GroundContacts.Clear();
        if (!plugin.BreastGround.Value) return;
        var scene = Physics.defaultPhysicsScene;
        int mask = plugin.GroundMask.Value;
        float search = actor.Shape.Height * .12f;
        var rise = Vector3.up * search;
        for (int part = 0; part < spring.Current.Length; part++)
        {
            var receiver = spring.Current[part];
            float radius = receiver.RadiusA;
            if (radius <= 0) continue;
            var a = ToUnity(receiver.A) + rise;
            var b = ToUnity(receiver.B) + rise;
            float distance = search + radius * 2;
            int count = receiver.A == receiver.B
                ? Physics.SphereCastNonAlloc(a, radius, Vector3.down, hits, distance, mask, QueryTriggerInteraction.Ignore)
                : CastGroundCapsule(scene, a, b, radius, hits, distance, mask);
            float nearest = float.PositiveInfinity;
            NativeBodyContacts.GroundContact best = default;
            for (int i = 0; i < count; i++)
            {
                var hit = hits[i];
                if (hit.distance <= 0 || hit.normal.y < plugin.GroundNormal.Value) continue;
                var collider = hit.collider;
                if (collider == null || collider.isTrigger) continue;
                var transform = collider.transform;
                bool character = false;
                foreach (var root in characterRoots)
                    if (root != null && transform.IsChildOf(root)) { character = true; break; }
                if (character) continue;
                var point = ToNumerics(hit.point);
                var normal = ToNumerics(hit.normal);
                float heightA = NVector.Dot(receiver.A - point, normal);
                float heightB = NVector.Dot(receiver.B - point, normal);
                float signed = MathF.Min(heightA, heightB);
                // Skip an overhead platform when the whole shape is underneath.
                if (MathF.Max(heightA, heightB) < -radius || signed > radius * 2 || MathF.Abs(signed) >= nearest) continue;
                best = new(part, receiver, point, normal);
                nearest = MathF.Abs(signed);
            }
            if (float.IsFinite(nearest)) spring.GroundContacts.Add(best);
        }
    }

    private static unsafe int CastGroundCapsule(PhysicsScene scene, Vector3 a, Vector3 b, float radius,
        Il2CppStructArray<RaycastHit> results, float distance, int mask)
    {
        // AL strips the array overload's native body. Its regenerated wrapper
        // calls the IL2CPP Span constructor on a stack slot and crashes.
        // Pass the existing array storage to Unity's synchronous native query.
        var direction = Vector3.down;
        var span = results.AsSpan();
        fixed (RaycastHit* data = span)
        {
            var buffer = new ManagedSpanWrapper(data, span.Length);
            int count = PhysicsScene.Internal_CapsuleCastNonAlloc_Injected(ref scene, ref a, ref b, radius, ref direction,
                ref buffer, distance, mask, QueryTriggerInteraction.Ignore);
            GC.KeepAlive(results);
            return count;
        }
    }

    private void Clear()
    {
        // Detach all teams before destroying obstacles shared with other actors.
        foreach (var actor in actors.Values) actor.Detach();
        foreach (var actor in actors.Values) actor.Dispose();
        actors.Clear(); characterRoots.Clear(); nextScan = 0;
    }
    public void Dispose() { if (disposed) return; Clear(); disposed = true; NativeBodyShape.RefreshInput = null; }

    private readonly record struct BodyCollider(ColliderComponent Component, bool Abdomen, bool Breast);
    private sealed class Actor : IDisposable
    {
        internal readonly Human Human;
        internal readonly IntPtr BodyPointer;
        internal readonly long Signature;
        internal readonly GameObject BoneObject;
        internal readonly NativeBodyShape Shape;
        internal readonly NativeHairContacts Hair;
        internal readonly NativePalmColliders Palms;
        internal readonly List<Spring> Springs = new();
        internal readonly List<BodyCollider> NativeColliders = new();
        internal bool Active, HasBreastContacts;
        internal int ShapeRevision;
        private NativeBreastSurface radiusSurface;
        internal Actor(Human human, long signature, GameObject boneObject)
        {
            Human = human; Signature = signature; BoneObject = boneObject;
            BodyPointer = human.Body.Pointer;
            Shape = new NativeBodyShape(human);
            Hair = new NativeHairContacts(human);
            try
            {
                var entries = human.Body.magicaSpringSetting?.Get((HumanMagicaSpringSetting.Type)0, HumanMagicaSpringSetting.Side.All);
                var seen = new HashSet<int>();
                if (entries != null) foreach (var entry in entries)
                    if (entry?.Spring != null && seen.Add(entry.Spring.GetInstanceID())) Springs.Add(new Spring(entry.Spring, boneObject));
                var colliders = human.Body.MagicaClothColliders;
                if (colliders != null) foreach (var collider in colliders)
                {
                    if (collider == null) continue;
                    string name = collider.name.ToLowerInvariant();
                    if (name.StartsWith("alcollisionplus_", StringComparison.Ordinal)) continue;
                    NativeColliders.Add(new(collider, name.Contains("waist") || name.Contains("spine01"), name.Contains("bust") || name.Contains("mune")));
                }
                Palms = new NativePalmColliders(boneObject);
                foreach (var palm in Palms.Colliders) NativeColliders.Add(new(palm, false, false));
                foreach (var spring in Springs)
                    foreach (var candidate in NativeColliders)
                        if (spring.Root == null || !candidate.Component.transform.IsChildOf(spring.Root))
                            spring.SelfColliders.Add(candidate);
            }
            catch { Dispose(); throw; }
        }
        internal void Detach() { Hair.Dispose(); foreach (var spring in Springs) spring.Binding.Dispose(); }
        internal void UpdateBreastRadii(CollisionTrace trace = null)
        {
            var surface = Shape.GetBreastSurface();
            if (!ReferenceEquals(surface, radiusSurface))
            {
                radiusSurface = surface;
                ShapeRevision++;
            }
            bool prepared = false;
            foreach (var spring in Springs)
            {
                string scope = trace == null ? null : TraceScope(this,spring);
                if (spring.FitReady && spring.FitRevision == ShapeRevision)
                {
                    trace?.Write("03-Breast collider fitting", scope, $"READY cached: {FormatRadii(spring.BaseRadii)}, revision={spring.FitRevision}");
                    continue;
                }
                spring.FitReady = false;
                if (surface == null)
                {
                    trace?.Write("03-Breast collider fitting", scope, "WAIT: The breast mesh is still loading");
                    continue;
                }
                if (!spring.PoseReady || !spring.Binding.IsReady || !spring.ReadTeamScale())
                {
                    trace?.Write("03-Breast collider fitting", scope, $"WAIT: pose={spring.PoseReady}, native={spring.Binding.FailureReason}, teamScale={CollisionTrace.F(spring.TeamScale)}");
                    continue;
                }
                if (!prepared && !surface.Prepare(trace, scope)) return;
                prepared = true;
                var measured = surface.Measure(spring.AuthoredPose);
                spring.BaseRadii = measured.Scale(1 / spring.TeamScale);
                spring.FitRevision = ShapeRevision;
                spring.FitReady = true;
                spring.HasCompletedPose = false;
                trace?.Write("03-Breast collider fitting", scope, $"READY measured: {FormatRadii(measured)}, teamScale={CollisionTrace.F(spring.TeamScale)}, revision={spring.FitRevision}, mount={CollisionTrace.Name(spring.Mount)}");
            }
        }
        public void Dispose()
        {
            Detach();
            foreach (var spring in Springs) spring.Dispose();
            Palms?.Dispose();
            Shape.Dispose();
        }
    }

    private sealed class Spring : IDisposable
    {
        internal readonly NativeSpringBinding Binding;
        internal readonly List<ColliderComponent> Targets = new(), BodyTargets = new();
        internal readonly List<BodyCollider> SelfColliders = new();
        internal readonly NativeBodyContacts BodyContacts = new();
        internal readonly List<NativeBodyContacts.GroundContact> GroundContacts = new(BreastGeometry.PartCount);
        internal readonly Shape[] Current = new Shape[BreastGeometry.PartCount], Previous = new Shape[BreastGeometry.PartCount];
        internal readonly Transform Root, Frame, Middle, Third, Mount;
        internal bool PoseReady, FitReady, ContactReady, HasCompletedPose;
        internal int FitRevision;
        internal float TeamScale;
        internal BreastGeometry.Pose AuthoredPose, CompletedPose;
        internal BreastGeometry.Radii BaseRadii;
        private BreastGeometry.Radii radii;
        internal bool Reported;
        internal NativeBreastColliders Sources;

        internal Spring(MagicaCloth cloth, GameObject skeleton)
        {
            Binding = new NativeSpringBinding(cloth);
            var roots = cloth.SerializeData.rootBones;
            Root = roots != null && roots.Count > 0 ? roots[0] : null;
            if (Root == null) return;
            Frame = Root.parent;
            string name = Root.name;
            string side = name.EndsWith("_L", StringComparison.OrdinalIgnoreCase) ? "L" : "R";
            if (!name.Equals("cf_j_bust01_" + side, StringComparison.OrdinalIgnoreCase)) return;
            string middle = "cf_j_bust02_" + side, third = "cf_j_bust03_" + side, mount = "a_n_nip_" + side;
            foreach (var bone in Root.GetComponentsInChildren<Transform>(true))
            {
                string boneName = bone.name;
                if (boneName.Equals(middle, StringComparison.OrdinalIgnoreCase)) Middle = bone;
                if (boneName.Equals(third, StringComparison.OrdinalIgnoreCase)) Third = bone;
                if (boneName.Equals(mount, StringComparison.OrdinalIgnoreCase)) Mount = bone;
            }
            if (Mount == null)
                foreach (var bone in skeleton.GetComponentsInChildren<Transform>(true))
                    if (bone.name.Equals(mount, StringComparison.OrdinalIgnoreCase)) { Mount = bone; break; }
        }

        private bool TryReadPose(out BreastGeometry.Pose pose)
        {
            pose = default;
            if (Root == null || Middle == null || Third == null) return false;
            var third = ToNumerics(Third.position);
            pose = new(ToNumerics(Root.position), ToNumerics(Middle.position), third, Mount != null ? ToNumerics(Mount.position) : third);
            return true;
        }

        internal void ReadAuthoredPose() => PoseReady = TryReadPose(out AuthoredPose);

        internal bool ReadTeamScale()
        {
            TeamScale = Binding.TeamScale;
            return TeamScale > 0 && float.IsFinite(TeamScale);
        }

        internal bool PlaceContacts(in BreastGeometry.Radii scales, bool publish)
        {
            if (!PoseReady || !FitReady || !Binding.IsReady || !ReadTeamScale()) return false;
            var next = new BreastGeometry.Radii(BaseRadii.Root * scales.Root, BaseRadii.Middle * scales.Middle,
                BaseRadii.Tip * scales.Tip).Scale(TeamScale);
            AuthoredPose.Place(next, Current);
            if (Current[0].RadiusA <= 0 && Current[1].RadiusA <= 0 && Current[2].RadiusA <= 0) return false;
            bool changed = next != radii;
            radii = next;
            if (HasCompletedPose && changed) CompletedPose.Place(radii, Previous);
            if (publish)
            {
                if (Sources == null || Sources.Active.Count == 0 || !HasCompletedPose || changed)
                    Publish(HasCompletedPose ? Previous : Current);
            }
            else Sources?.Deactivate();
            return true;
        }

        internal void CapturePose(bool publish)
        {
            HasCompletedPose = TryReadPose(out CompletedPose);
            if (!HasCompletedPose) { ResetPose(); return; }
            CompletedPose.Place(radii, Previous);
            if (publish) Publish(Previous);
        }

        private void Publish(Shape[] shapes)
        {
            Sources ??= new NativeBreastColliders(Root.name);
            Sources.Publish(shapes);
        }

        internal void ResetPose() { HasCompletedPose = false; Sources?.Deactivate(); }

        public void Dispose()
        {
            Binding.Dispose();
            BodyContacts.Dispose();
            Sources?.Dispose();
        }
    }
}
