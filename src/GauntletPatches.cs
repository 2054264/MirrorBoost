using HarmonyLib;
using MainUI;

namespace MirrorBoost;

/// <summary>大厅就绪 → 允许从配置台直发连战</summary>
[HarmonyPatch(typeof(LobbyUIPresenter), "Initialize")]
internal static class Patch_Gauntlet_LobbyInit
{
    [HarmonyPostfix]
    private static void Postfix()
    {
        Probe.Mark("patch lobbyInit");
        GauntletRunner.InLobby = true;
        GauntletRunner.Busy = false;
        GauntletRunner.SetStatus("大厅就绪，可开战");
    }
}

/// <summary>大厅每次打开都刷新一次状态（回大厅后可再次开战）</summary>
[HarmonyPatch(typeof(LobbyUIPresenter), "AnimatedOpen")]
internal static class Patch_Gauntlet_LobbyOpen
{
    [HarmonyPostfix]
    private static void Postfix()
    {
        Probe.Mark("patch lobbyOpen");
        GauntletRunner.InLobby = true;
        GauntletRunner.Busy = false;
    }
}

/// <summary>进战即离开大厅，避免重复直发</summary>
[HarmonyPatch(typeof(GlobalGameManager), "EnterStageWithoutPartData")]
internal static class Patch_Gauntlet_EnterStage
{
    [HarmonyPrefix]
    private static void Prefix(StageStaticData __2)
    {
        Probe.Mark("enterStage prefix stage=" + ((object)__2 == null ? "null" : "ok"));
    }

    [HarmonyPostfix]
    private static void Postfix(StageStaticData __2)
    {
        Probe.Mark("enterStage postfix begin");
        GauntletRunner.InLobby = false;
        int waveCount = 0;
        Probe.Mark("enterStage calling GetMaxWaveCount");
        try { waveCount = __2 != null ? __2.GetMaxWaveCount() : 0; } catch { }
        Probe.Mark("enterStage GetMaxWaveCount=" + waveCount);
        Plugin.Logger?.LogInfo($"[MirrorBoost][gauntlet] 已进战，波数 {waveCount}");
    }
}

/// <summary>一场结束 → 释放占用</summary>
[HarmonyPatch(typeof(StageController), "EndStage")]
internal static class Patch_Gauntlet_StageEnd
{
    [HarmonyPostfix]
    private static void Postfix(StageController __instance)
    {
        Probe.Mark("patch stageEnd");
        bool win = false;
        try { win = __instance != null && __instance.IsWin; } catch { }
        GauntletRunner.OnStageEnd(win);
    }
}
