using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;

namespace MirrorBoost;

[BepInPlugin("mirror.boost", "MirrorBoost", "0.85")]
public sealed class Plugin : BasePlugin
{
    public const string PluginVersion = "0.85";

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
        PersonaIconExport.Init(ModDirectory);
        GiftIconExport.Init(ModDirectory);
        GiftIconExport.RequestAll();
        BossBuffScan.Init(ModDirectory);
        PassiveScan.Init(ModDirectory);
        BuffValueScan.Init(ModDirectory);
        GiftInventory.Init();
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
        TryPatch("dot.doubleGiver", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_DotGiveDoubleGiver)).Patch());
        TryPatch("dot.doubleNonGiver", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_DotGiveDoubleNonGiver)).Patch());

        TryPatch("gift.injectStage", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftInjectOnStageStart)).Patch());
        /* 自建原生 EgoGiftManager 的相位派发（连战没有游戏自带 manager，得自己驱动生命周期） */
        TryPatch("gift.nativeStageStart", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftNativeStageStart)).Patch());
        TryPatch("gift.nativeWaveStart", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftNativeWaveStart)).Patch());
        TryPatch("gift.nativeRoundStart", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftNativeRoundStartAfterEvent)).Patch());
        TryPatch("gift.nativeRoundEnd", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftNativeRoundEnd)).Patch());
        TryPatch("gift.nativeBattleEnd", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftNativeBattleEnd)).Patch());
        TryPatch("gift.nativeStageEnd", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftNativeStageEnd)).Patch());
        TryPatch("gift.nativeAddUnit", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftNativeAddUnit)).Patch());
        /* 相位补齐（第二批）：原生还有 20 个相位，这里挂上之前完全没派发的那 7 段 */
        TryPatch("gift.nativeRoundEndAfter", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftNativeRoundEndAfter)).Patch());
        TryPatch("gift.nativeCompleteCommand", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftNativeCompleteCommand)).Patch());
        TryPatch("gift.nativeDieUnit", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftNativeDieUnit)).Patch());
        TryPatch("gift.nativeBreak", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftNativeBreak)).Patch());
        TryPatch("gift.nativeRetreat", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftNativeRetreat)).Patch());
        TryPatch("gift.nativeReleaseStandBy", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftNativeReleaseStandBy)).Patch());
        TryPatch("gift.nativeReturnToField", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftNativeReturnToField)).Patch());
        TryPatch("gift.waveStart", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftOnWaveStart)).Patch());
        TryPatch("gift.stageStart", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftOnStageStart)).Patch());
        TryPatch("gift.battleStart", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftOnBattleStart)).Patch());
        TryPatch("gift.roundStart", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftOnRoundStart)).Patch());
        TryPatch("gifticon.capture", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftIconCapture)).Patch());
        TryPatch("giftinv.uiInit", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftInvUiInit)).Patch());
        TryPatch("giftinv.uiUpdate", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_GiftInvUiUpdate)).Patch());
        TryPatch("gift.levelcap", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_PersonalityMaxLevelCap)).Patch());
        /* 枷锁兜底：连战/普通战斗没有楼层，把「阶层×N%」补成满值 */
        TryPatch("gift.floor9754", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_Floor_9754)).Patch());
        TryPatch("gift.floor19754", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_Floor_19754)).Patch());
        TryPatch("gift.floor29754", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_Floor_29754)).Patch());

        TryPatch("pursuit.window", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_PursuitWindow)).Patch());
        TryRewritePatch("pursuit.action", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_PursuitActionHook)).Patch());
        TryRewritePatch("skillswap.poolAdd", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_SkillSwapPoolAdd)).Patch());
        TryRewritePatch("skillswap.replaceAtoB", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_SkillSwapReplaceAtoB)).Patch());
        TryRewritePatch("skillswap.replaceReady", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_SkillSwapReplaceReady)).Patch());
        TryRewritePatch("skillswap.addDefense", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_SkillSwapAddDefense)).Patch());
        TryRewritePatch("skillswap.addDefault", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_SkillSwapAddDefault)).Patch());
        // 2026-12-24 按用户要求下线「过热转化」：不再对预知眼/赫尔墨斯的技能做任何改写，
        // 只保留「其他人（非预知眼）持有时触发追击」的行为（见 pursuit.* 钩子）。
        // 以下四个钩子全部注销，源码保留备查。
        // TryRewritePatch("skillswap.overheat", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_OverheatSkillSwapBefore)).Patch());
        // TryRewritePatch("skillswap.overheatAfter", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_OverheatSkillSwapAfter)).Patch());
        // TryRewritePatch("skillswap.overheatPick", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_OverheatSkillSwapPickSkill)).Patch());
        // TryRewritePatch("skillswap.overheatOne", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_OverheatOneSkillId)).Patch());
        // skillswap.overheatOverwrite 暂不注册：OverwriteSkillID 在 v2 曾被判定为 coreclr 崩溃源
        // （见 PursuitSkillPatch 的 #if false 段）。GetOneSkillID 已经能覆盖 DequeueSin 的技能来源，
        // 该钩子仅保留代码作为兜底，确认前不挂载。
        TryRewritePatch("pursuit.enforce", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_ActionSkillIdEnforce)).Patch());
        TryRewritePatch("cutin.skillId", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_CutInSkillId)).Patch());
        TryPatch("cutin.tier", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_CutInTier)).Patch());
        // 2026-12-24 移除 evade.fail：patch OnFailedEvade 会因 Harmony il2cpp bridge
        // 无条件转换 null 参数而触发 AccessViolation（coreclr 0xc0000005），不可修复，只能不挂。
        // TryPatch("evade.fail", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_EvadeFailedHook)).Patch());
        TryPatch("ability.round", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_AbilityThisRound)).Patch());

        TryPatch("weaken.take", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_ChangeTakeDamage)).Patch());

        /* 镜牢苦难：敌方攻击/防御等级、拼点威力、最终威力四项静态加成（仅镜像战斗内叠加） */
        TryPatch("suffer.atkLevel", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_SufferAttackLevel)).Patch());
        TryPatch("suffer.defLevel", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_SufferDefenseLevel)).Patch());
        TryPatch("suffer.clashPower", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_SufferClashPower)).Patch());
        TryPatch("suffer.finalPower", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_SufferFinalPower)).Patch());
        TryPatch("suffer.scalingActive", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_SufferScalingActive)).Patch());
        TryPatch("menu.f9", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_CustomChapters_DrawMenuSection)).Patch());

        TryPatch("boss.buffScanRound", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BossBuffScanRound)).Patch());
        TryPatch("boss.buffScanBattle", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BossBuffScanBattle)).Patch());

        TryPatch("buffvalue.scanRound", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BuffValueRound)).Patch());
        TryPatch("buffvalue.scanBattle", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BuffValueBattle)).Patch());
        TryPatch("buffvalue.stackNonGiver", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BuffValueStackNonGiver)).Patch());
        TryPatch("buffvalue.stackGiver", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_BuffValueStackGiver)).Patch());

        TryPatch("live.scanRound", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_LiveRound)).Patch());
        TryPatch("live.scanBattle", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_LiveBattleStart)).Patch());

        TryPatch("gauntlet.lobbyInit", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_Gauntlet_LobbyInit)).Patch());
        TryPatch("gauntlet.lobbyOpen", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_Gauntlet_LobbyOpen)).Patch());
        TryPatch("gauntlet.enterStage", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_Gauntlet_EnterStage)).Patch());
        TryPatch("gauntlet.stageEnd", () => HarmonyInstance.CreateClassProcessor(typeof(Patch_Gauntlet_StageEnd)).Patch());

        // 自制饰品栏已全部移除：IMGUI HUD（GiftHudBehaviour）与自建槽位面板（GiftPanelOverlay）均已摘除，
        // 饰品清单改走原生 MainUI.EgoGiftListPopup 弹窗通道（GiftNativePopup），
        // 现在是「常驻」形态：不按热键，Tick 每帧保活并维护缩放/位置/穿透，由 HotkeyBehaviour.Update 驱动。
        Logger.LogInfo("[MirrorBoost] 自制饰品栏已移除，走原版 EgoGiftListPopup 常驻通道（无需热键）");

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
        Probe.Mark("plugin load done, version=" + PluginVersion);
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

    /// <summary>改写型补丁：默认不注册（rewrite.on=0），避免在 IL2CPP native 方法上打 detour 导致访问违例。</summary>
    private static void TryRewritePatch(string tag, Action action)
    {
        if (!BoostConfig.RewriteEnabled)
        {
            Logger.LogInfo($"[MirrorBoost] patch skip: {tag}（rewrite.on=0 稳定性模式，需改写技能时在 boost_settings.txt 加 rewrite.on=1）");
            return;
        }
        TryPatch(tag, action);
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

