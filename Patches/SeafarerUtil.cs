using GlobalSettings;

namespace Silksong.SeafarerReworked.Patches;

/// <summary>Shared Seafarer-crest checks. V1 and V2 are separate ToolCrest assets
/// (V2.previousVersion = V1) that share one HeroControllerConfig asset.</summary>
internal static class SeafarerUtil
{
    public static bool IsSeafarerV1Equipped => Gameplay.SeafarerV1Crest != null && Gameplay.SeafarerV1Crest.IsEquipped;

    public static bool IsSeafarerV2Equipped => Gameplay.SeafarerV2Crest != null && Gameplay.SeafarerV2Crest.IsEquipped;

    public static bool IsAnySeafarerEquipped => IsSeafarerV1Equipped || IsSeafarerV2Equipped;
}
