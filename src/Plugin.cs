using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace MirrorBoost;

[BepInPlugin("mirror.boost", "MirrorBoost", "0.7.0")]
public sealed class Plugin : BasePlugin
{
    public const string PluginVersion = "0.7.0";

    internal static ManualLogSource Logger;
    internal static string ModDirectory = "";
    internal static Harmony HarmonyInstance;

    public override void Load()
    {
        Logger = Log;
        ModDirectory = ResolveModDirectory();
        Logger.LogInfo($"[MirrorBoost] mod dir = {ModDirectory}");

        BoostConfig.Load(ModDirectory);
        BuffIconExport.Init(ModDirectory);
        BuffIconExport.RequestAll();
        BossBuffScan.Init(ModDirectory);
        PassiveScan.Init(ModDirectory);
        BuffValueScan.Init(ModDirectory);
        HotkeyModule.Init(this);

        HarmonyInstance = new Harmony("mirror.boost");
        TryPatch("coin.live", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_CoinScaleAdder)).Patch());
        TryPatch("coin.expect", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_ExpectedCoinScaleAdder)).Patch());
        TryPatch("power.live", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_SkillPowerAdder)).Patch());
        TryPatch("power.expect", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_ExpectedSkillPowerAdder)).Patch());
        TryPatch("round.battleStart", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_OnBattleStartRound)).Patch());
        TryPatch("round.battleEnd", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_OnBattleEndRound)).Patch());
        TryPatch("round.roundStart", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_OnRoundStartRound)).Patch());
        TryPatch("round.passive", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_PassiveRound)).Patch());

        TryPatch("dot.maxStack", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BuffMaxStack)).Patch());
        TryPatch("dot.stackLimitTurn", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BuffStackLimitPerTurn)).Patch());
        TryPatch("dot.loseTurn", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BuffLoseTurn)).Patch());
        TryPatch("dot.loseAllTurn", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BuffLoseAllTurn)).Patch());
        TryPatch("dot.useTurn", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BuffUseTurn)).Patch());
        TryPatch("dot.useAllTurn", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BuffUseAllTurn)).Patch());
        TryPatch("dot.detailLoseTurn", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_DetailLoseBuffTurn)).Patch());
        TryPatch("dot.detailLoseAllTurn", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_DetailLoseBuffAllTurn)).Patch());
        TryPatch("dot.detailUseTurn", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_DetailUseBuffTurn)).Patch());
        TryPatch("dot.detailUseTurnOut", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_DetailUseBuffTurnOut)).Patch());
        TryPatch("dot.detailUseAllTurn", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_DetailUseBuffAllTurn)).Patch());

        TryPatch("weaken.take", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_ChangeTakeDamage)).Patch());
        TryPatch("menu.f9", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_CustomChapters_DrawMenuSection)).Patch());

        TryPatch("boss.buffScanRound", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BossBuffScanRound)).Patch());
        TryPatch("boss.buffScanBattle", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BossBuffScanBattle)).Patch());

        TryPatch("buffvalue.scanRound", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BuffValueRound)).Patch());
        TryPatch("buffvalue.scanBattle", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BuffValueBattle)).Patch());
        TryPatch("buffvalue.stackNonGiver", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BuffValueStackNonGiver)).Patch());
        TryPatch("buffvalue.stackGiver", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BuffValueStackGiver)).Patch());

        TryPatch("gauntlet.lobbyInit", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_Gauntlet_LobbyInit)).Patch());
        TryPatch("gauntlet.lobbyOpen", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_Gauntlet_LobbyOpen)).Patch());
        TryPatch("gauntlet.enterStage", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_Gauntlet_EnterStage)).Patch());
        TryPatch("gauntlet.stageEnd", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_Gauntlet_StageEnd)).Patch());

        try
        {
            var pump = AddComponent<GauntletBehaviour>();
            Logger.LogInfo(pump != null
                ? "[MirrorBoost] 连战直发泵就绪（配置台勾选节点后可一键开战）"
                : "[MirrorBoost] 连战直发泵创建失败");
        }
        catch (Exception ex)
        {
            Logger.LogWarning("[MirrorBoost] 连战直发泵挂载失败: " + ex.Message);
        }

        WebServer.Start(ModDirectory);
        Logger.LogInfo($"[MirrorBoost] 浏览器配置台: {WebServer.BaseUrl}");
        Logger.LogInfo("[MirrorBoost] Lobby 界面按 F9 可打开 Lethe 面板，其中含「打开强化配置台」按钮");
    }

    /// <summary>跨程序集按全名找类型（Lethe 与 Merged/Lethe 程序集，不直接引用）</summary>
    internal static Type FindTypeByFullName(string fullName, params string[] assemblyNames)
    {
        foreach (string name in assemblyNames)
        {
            try
            {
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (!string.Equals(asm.GetName().Name, name, StringComparison.OrdinalIgnoreCase)) continue;
                    var t = asm.GetType(fullName, false);
                    if (t != null) return t;
                }
                try
                {
                    var loaded = System.Reflection.Assembly.Load(name);
                    var t2 = loaded?.GetType(fullName, false);
                    if (t2 != null) return t2;
                }
                catch { }
            }
            catch { }
        }
        foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            try
            {
                var t = asm.GetType(fullName, false);
                if (t != null) return t;
            }
            catch { }
        }
        return null;
    }

    private static void TryPatch(string tag, Action action)
    {
        try
        {
            action();
            Logger.LogInfo($"[MirrorBoost] patch ok: {tag}");
        }
        catch (Exception ex)
        {
            Logger.LogWarning($"[MirrorBoost] patch failed: {tag} -> {ex.Message}");
        }
    }

    private static string ResolveModDirectory()
    {
        var candidates = new List<string>();
        try
        {
            string asmDir = Path.GetDirectoryName(typeof(Plugin).Assembly.Location);
            if (!string.IsNullOrEmpty(asmDir)) candidates.Add(asmDir);
        }
        catch { }
        try
        {
            string pluginPath = Paths.PluginPath;
            if (!string.IsNullOrEmpty(pluginPath))
            {
                candidates.Add(Path.Combine(pluginPath, "Lethe", "mods", "MirrorBoost"));
                candidates.Add(Path.Combine(pluginPath, "MirrorBoost"));
            }
        }
        catch { }
        foreach (var dir in candidates)
        {
            try
            {
                if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "web", "index.html")))
                    return Path.GetFullPath(dir);
            }
            catch { }
        }
        return candidates.Count > 0 ? candidates[0] : AppContext.BaseDirectory;
    }
}
