using BepInEx;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Silksong.SeafarerReworked.Patches;

namespace Silksong.SeafarerReworked;

/// <summary>
/// SeafarerReworked: standalone crest-improvement mod (separate from FlintTweaks).
/// Config knobs:
/// - Hook.ReachMultiplier: Seafarer plain-slash reach (how far the first hit connects).
/// - Hook.AttachOnLethal: attach even on lethal hits (default on).
/// - Hook.AttachTimeSeconds: attached duration (0.35 vanilla .. 0.5).
/// See ANALYSIS.md for the vanilla Seafarer analysis behind each hook point.
/// </summary>
[BepInAutoPlugin(id: "silksong.seafarerreworked")]
public partial class SeafarerReworkedPlugin : BaseUnityPlugin
{
    internal static ManualLogSource? Log;

    /// <summary>Seafarer 평타 폴리곤 도달거리 배율; 1.0 = 바닐라 (약 3.9유닛).</summary>
    internal static ConfigEntry<float>? HookReachMultiplier;

    /// <summary>치명타에도 달라붙기; 끄면 바닐라 (죽는 적은 안 붙음).</summary>
    internal static ConfigEntry<bool>? AttachOnLethal;

    /// <summary>붙는 시간(초); 바닐라 0.35보다 짧게는 못 내림, 맥스 0.5.</summary>
    internal static ConfigEntry<float>? AttachTimeSeconds;

    private Harmony? _harmony;

    private void Awake()
    {
        Log = Logger;

        HookReachMultiplier = Config.Bind(
            "Hook",
            "ReachMultiplier",
            1f,
            new ConfigDescription(
                "How far your attack reaches. 1.0 = normal, 2.0 = about twice as far.",
                new AcceptableValueRange<float>(0.5f, 2f)));

        HookReachMultiplier.SettingChanged += (_, _) =>
        {
            HeroController? hero = HeroController.SilentInstance;
            if (hero != null)
            {
                SeafarerSlashReachPatch.Helpers.ApplyIfEquipped(hero, forceCheck: true);
            }
        };

        AttachOnLethal = Config.Bind(
            "Hook",
            "AttachOnLethal",
            true,
            "Stick to enemies even when the hit kills them. Off = normal.");

        AttachOnLethal.SettingChanged += (_, _) =>
        {
            HeroController? hero = HeroController.SilentInstance;
            if (hero != null)
            {
                SeafarerUpDownHookPatch.Helpers.ApplyForwardLethalAttach(hero);
            }
        };

        AttachTimeSeconds = Config.Bind(
            "Hook",
            "AttachTimeSeconds",
            0.35f,
            new ConfigDescription(
                "How long you stay attached (seconds). Normal = 0.35, max = 0.5.",
                new AcceptableValueRange<float>(0.35f, 0.5f)));

        AttachTimeSeconds.SettingChanged += (_, _) =>
        {
            HeroController? hero = HeroController.SilentInstance;
            if (hero != null)
            {
                SeafarerUpDownHookPatch.Helpers.ApplyAttachTime(hero);
            }
        };

        _harmony = Harmony.CreateAndPatchAll(typeof(SeafarerSlashReachPatch).Assembly, Id);
        Logger.LogInfo($"Plugin {Name} ({Id}) has loaded!");
        Logger.LogInfo($"SeafarerReworked config: hookReach=x{HookReachMultiplier.Value}");
    }

    private void OnDestroy()
    {
        _harmony?.UnpatchSelf();
    }
}
