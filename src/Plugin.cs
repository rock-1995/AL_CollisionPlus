using BepInEx;
using BepInEx.Configuration;
using BepInEx.Unity.IL2CPP;
using Character;
using CharacterCreation.UI.View.Body.Breast;
using CharacterCreation.UI.View.Body.Breast.Nip;
using HarmonyLib;
using MagicaCloth2;
using UnityEngine;

namespace ALCollisionPlus;

[BepInPlugin(Id, "AL Collision Plus", Version)]
[BepInDependency("local.al.pregnancy.preview", BepInDependency.DependencyFlags.SoftDependency)]
[BepInProcess("AmanatsuLocation.exe")]
public sealed class Plugin : BasePlugin
{
    public const string Id = "local.al.collisionplus", Version = "0.3.10";
    internal static Plugin Instance;
    private Harmony harmony;
    private CollisionDriver driver;
    internal NativeCollisionRuntime Runtime;
    internal ConfigEntry<bool> Enabled, BreastAbdomen, BreastBody, BreastGround, BreastHair, EnableLogging, Diagnostics, ShowStatusOverlay;
    internal ConfigEntry<int> MaxCharacters, GroundMask;
    internal ConfigEntry<float> RootRadiusScale, MiddleRadiusScale, TipRadiusScale, LimitRatio, GroundNormal;
    internal BreastGeometry.Radii BreastScales => new(Positive(RootRadiusScale.Value), Positive(MiddleRadiusScale.Value), Positive(TipRadiusScale.Value));
    internal bool DiagnosticsEnabled => EnableLogging.Value && Diagnostics.Value;

    private static float Positive(float value) => float.IsFinite(value) && value > 0 ? value : 0;

    public override void Load()
    {
        CollisionConfigMigration.Migrate(Config);
        Instance = this;
        const string switches = CollisionConfigMigration.Switches;
        Enabled = Config.Bind(switches, "Enabled", true, "Enable native collision. Turning this off removes the colliders added by the plugin and restores the original breast physics settings.");
        BreastAbdomen = Config.Bind(switches, "BreastAbdomen", true, "Enable breast-to-abdomen collision. The game's breast spring solver uses a sphere fitted to the pregnant belly.");
        BreastBody = Config.Bind(switches, "BreastBody", true, "Enable breast collision with arms, palms, legs, and other characters' breasts. Contacts use native spheres and capsules with an approach direction. Each palm uses two short capsules sized to the hand.");
        BreastGround = Config.Bind(switches, "BreastGround", true, "Enable breast-to-ground collision. A native plane collider handles contact with nearby support surfaces.");
        BreastHair = Config.Bind(switches, "BreastHair", true, "Enable one-way contact from breasts to hair on the same character and on other characters.");
        const string physics = CollisionConfigMigration.Physics;
        const string scaleUsage = " 1.0 uses the measured body radius. A value below 1.0 leaves clearance. Zero or a negative value disables this collider.";
        RootRadiusScale = Config.Bind(physics, "BreastRootCapsuleRadiusScale", 1f,
            NumericSetting.Description("Radius scale for the first capsule. The outer end of its rear cap aligns with bust01." + scaleUsage, 0, 2));
        MiddleRadiusScale = Config.Bind(physics, "BreastMidCapsuleRadiusScale", 1f,
            NumericSetting.Description("Radius scale for the second capsule, which runs from bust02 to bust03." + scaleUsage, 0, 2));
        TipRadiusScale = Config.Bind(physics, "BreastTipSphereRadiusScale", 1f,
            NumericSetting.Description("Radius scale for the tip sphere, centered between bust03 and the accessory attachment point." + scaleUsage, 0, 2));
        LimitRatio = Config.Bind(physics, "CollisionLimitHeightRatio", .06f,
            NumericSetting.Description("Maximum correction from combined sphere, capsule, and ground contacts, measured as a fraction of character height. Zero or a negative value disables the cap.", .001f, .15f));
        MaxCharacters = Config.Bind(CollisionConfigMigration.Performance, "MaxCharacters", 4,
            NumericSetting.Description("Maximum number of loaded high-detail characters that receive added collision. Zero or a negative value disables the plugin's added collision.", 1, 12));
        GroundMask = Config.Bind(CollisionConfigMigration.Advanced, "GroundLayerMask", -5, "Unity layer mask for ground queries. Characters and triggers are excluded.");
        GroundNormal = Config.Bind(CollisionConfigMigration.Ground, "BreastGroundMinNormalY", .35f,
            NumericSetting.Description("Minimum upward component of a support surface normal. Uses the existing setting.", .05f, 1));
        EnableLogging = Config.Bind(CollisionConfigMigration.Advanced, "EnableLogging", false, "Enable native spring, collision contact, and runtime error logging. The default records basic startup messages. Enable Diagnostics for detailed traces. Changes take effect immediately.");
        Diagnostics = Config.Bind(CollisionConfigMigration.Advanced, "Diagnostics", false, "Enable detailed traces with EnableLogging also turned on. Every 5 seconds, BepInEx/LogOutput.log records character binding, breast collider geometry, arm filtering, contacts, solver inputs, and actual displacement.");
        ShowStatusOverlay = Config.Bind(CollisionConfigMigration.Advanced, "ShowStatusOverlay", false, "Show the native collision status overlay.");
        try
        {
        Runtime = new NativeCollisionRuntime(this);
        harmony = new Harmony(Id);
        NativeSpringBinding.Install(harmony, message => { if (EnableLogging.Value) Log.LogInfo("[Native spring] " + message); });
        NativeBodyContacts.Install(harmony);
        harmony.Patch(AccessTools.Method(typeof(HumanBody), nameof(HumanBody.UpdateShapeBody), Type.EmptyTypes),
            postfix: new HarmonyMethod(typeof(Plugin), nameof(BodyShapeChanged)));
        harmony.Patch(AccessTools.Method(typeof(HumanBody), nameof(HumanBody.LateUpdate), Type.EmptyTypes),
            prefix: new HarmonyMethod(typeof(Plugin), nameof(BeforeBodyLateUpdate)),
            postfix: new HarmonyMethod(typeof(Plugin), nameof(AfterBodyLateUpdate)));
        // The maker's slider callbacks also write shape values directly.
        harmony.Patch(AccessTools.Method(typeof(BreastEdit), "_CreateCategory_b__8_7", new[] { typeof(int), typeof(float) }),
            postfix: new HarmonyMethod(typeof(Plugin), nameof(AfterMakerBreast)));
        harmony.Patch(AccessTools.Method(typeof(NipEdit), "_CreateCategory_b__8_4", new[] { typeof(int), typeof(float) }),
            postfix: new HarmonyMethod(typeof(Plugin), nameof(AfterMakerNip)));
        // Sample after MMD has written this frame's pose, but before Magica
        // captures transforms. The previous solve has completed its native jobs.
        harmony.Patch(AccessTools.Method(typeof(ClothManager), nameof(ClothManager.ClothUpdate)),
            prefix: new HarmonyMethod(typeof(Plugin), nameof(BeforeNativeSolve)) { priority = Priority.Last, after = new[] { "local.al.mmd" } },
            postfix: new HarmonyMethod(typeof(Plugin), nameof(AfterNativeSolve)));
        driver = AddComponent<CollisionDriver>();
        Log.LogInfo($"AL Collision Plus {Version}: native BoneSpring with two breast capsules and a tip sphere per side.");
        }
        catch
        {
            Unload();
            throw;
        }
    }

    private static void BeforeNativeSolve() => Instance?.Runtime?.Step();
    private static void AfterNativeSolve() => Instance?.Runtime?.CaptureBreastContacts();

    private static void BodyShapeChanged(HumanBody __instance) => Instance?.Runtime?.BodyShapeChanged(__instance);

    private static void BeforeBodyLateUpdate(HumanBody __instance, out bool __state)
        => __state = __instance._isUpdateShapeBody || __instance._isUpdateBustSize;

    private static void AfterBodyLateUpdate(HumanBody __instance, bool __state)
    {
        if (__state) BodyShapeChanged(__instance);
    }

    private static void AfterMakerBreast(BreastEdit __instance) => BodyShapeChanged(__instance?._humanBody);
    private static void AfterMakerNip(NipEdit __instance) => BodyShapeChanged(__instance?._humanBody);
    public override bool Unload()
    {
        Runtime?.Dispose();
        harmony?.UnpatchSelf();
        if (driver != null) UnityEngine.Object.Destroy(driver);
        NativeSpringBinding.ClearState();
        Instance = null;
        return true;
    }
}

public sealed class CollisionDriver : MonoBehaviour
{
    public CollisionDriver(IntPtr pointer) : base(pointer) { }
    public void Update() => Plugin.Instance?.Runtime?.PollDisabled();
    public void OnGUI()
    {
        var plugin = Plugin.Instance;
        if (plugin == null || !plugin.ShowStatusOverlay.Value || plugin.Runtime == null) return;
        GUI.Box(new Rect(12, 12, 740, 54), plugin.Runtime.Status);
    }
}

