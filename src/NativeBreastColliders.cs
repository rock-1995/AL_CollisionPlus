using MagicaCloth2;
using UnityEngine;
using NVector = System.Numerics.Vector3;

namespace ALCollisionPlus;

// Publish the solved geometry in world space so native hair and other teams
// can use the same dimensions as the managed contact query.
internal sealed class NativeBreastColliders : IDisposable
{
    private readonly GameObject root;
    private readonly ColliderComponent[] colliders = new ColliderComponent[BreastGeometry.PartCount];
    private readonly Transform[] transforms = new Transform[BreastGeometry.PartCount];
    private readonly Vector3[] sizes = new Vector3[BreastGeometry.PartCount];
    private readonly bool[] enabled = new bool[BreastGeometry.PartCount];
    internal readonly List<ColliderComponent> Active = new(BreastGeometry.PartCount);

    internal NativeBreastColliders(string bone)
    {
        root = new GameObject("ALCollisionPlus_Breast_" + bone);
        UnityEngine.Object.DontDestroyOnLoad(root);
        var parent = root.transform;
        try
        {
            for (int i = 0; i < colliders.Length; i++)
            {
                var child = new GameObject(root.name + "_" + BreastGeometry.PartNames[i]);
                transforms[i] = child.transform;
                transforms[i].SetParent(parent, false);
                if (i < 2)
                {
                    var capsule = child.AddComponent<MagicaCapsuleCollider>();
                    capsule.direction = MagicaCapsuleCollider.Direction.Z;
                    capsule.alignedOnCenter = true;
                    colliders[i] = capsule;
                }
                else colliders[i] = child.AddComponent<MagicaSphereCollider>();
                colliders[i].enabled = false;
            }
        }
        catch { Dispose(); throw; }
    }

    private static Vector3 V(NVector v) => new(v.X, v.Y, v.Z);

    internal void Publish(ReadOnlySpan<ContactGeometry.Shape> shapes)
    {
        Active.Clear();
        for (int i = 0; i < colliders.Length; i++)
        {
            ref readonly var shape = ref shapes[i];
            float radius = shape.RadiusA;
            if (radius > 0)
            {
                Vector3 size;
                if (i < 2)
                {
                    var axis = shape.A - shape.B;
                    float length = axis.Length();
                    var rotation = length > 0 ? Quaternion.FromToRotation(Vector3.forward, V(axis / length)) : Quaternion.identity;
                    transforms[i].SetPositionAndRotation(V((shape.A + shape.B) * .5f), rotation);
                    size = new(radius, radius, length + 2 * radius);
                }
                else
                {
                    transforms[i].position = V(shape.A);
                    size = new(radius, radius, radius);
                }
                // Suppress round-off from rigid transforms while retaining
                // real changes in bone length or live radius settings.
                if ((sizes[i] - size).sqrMagnitude > 1e-10f || !enabled[i])
                {
                    colliders[i].SetSize(size);
                    colliders[i].UpdateParameters();
                    sizes[i] = size;
                }
                Active.Add(colliders[i]);
            }
            if (enabled[i] == (radius > 0)) continue;
            enabled[i] = radius > 0;
            colliders[i].enabled = enabled[i];
        }
    }

    internal void Deactivate()
    {
        foreach (var collider in Active) collider.enabled = false;
        Array.Clear(enabled);
        Active.Clear();
    }

    public void Dispose()
    {
        Deactivate();
        if (root != null) UnityEngine.Object.Destroy(root);
    }
}
