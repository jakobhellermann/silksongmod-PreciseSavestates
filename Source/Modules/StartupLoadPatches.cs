using HarmonyLib;

namespace PreciseSavestates.Modules;

[HarmonyPatch]
internal static class StartupLoadPatches {
    [HarmonyPrefix]
    [HarmonyPatch(typeof(UIManager), nameof(UIManager.UIGoToMainMenu))]
    // the main menu intro would fade in over the loaded game
    private static bool UIGoToMainMenu() => SavestateModule.StartupSavestate == null && !SavestateModule.IsLoadingSavestate;
}
