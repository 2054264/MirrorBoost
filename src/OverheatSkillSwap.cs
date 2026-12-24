using System;
using HarmonyLib;

namespace MirrorBoost;

/// <summary>
/// 预知眼「过热」后（FutureEyeOnRodion 归零、转化为 FutureEyeOffRodion），
/// 罗佳机制本应把仪表盘最左侧行动槽的技能换成「强化 3 技能」或「3 技能」。
///
/// 2026-12-24 01:56 实测：unit10115 已进入过热态（off=20 / on=0），回合 7 已开始，
/// 但 [overheat] 一条日志都没有 —— 说明挂在 OnRoundStart_Model_After 的钩子在
/// IL2CPP 下 patch ok 却运行时不回调。改为双钩：
///   overheat.before → BattleObjectManager.OnRoundStart_Model_Before（与 round.roundStart 同源，已验证每回合必跑）
///   overheat.after  → BattleObjectManager.OnRoundStart_Model_After（留作第二道，若将来版本恢复回调也能生效）
/// 两边都打 check 行（含 on/off/slot0/技能池大小），一次就能看清哪条路真的在跑。
/// </summary>
internal static class OverheatSkillSwap
{
    private static int _swapCount;
    private static int _beforeHits;
    private static int _afterHits;

    /// <summary>回合生命周期扫描：过热态且最左槽还不是 3 技能时替换</summary>
    internal static void Apply(BattleObjectManager manager, string from)
    {
        int hit = from == "after" ? ++_afterHits : ++_beforeHits;

        if (manager == null)
        {
            Diag.Log("overheat", $"[{from}] #{hit} manager=NULL");
            return;
        }

        Il2CppSystem.Collections.Generic.List<BattleUnitModel> list = null;
        try { list = manager.GetAliveList(false, (UNIT_FACTION)0); }
        catch (Exception ex)
        {
            LogWarn($"[{from}] GetAliveList 失败 -> {ex.Message}");
            return;
        }
        if (list == null)
        {
            Diag.Log("overheat", $"[{from}] #{hit} GetAliveList 返回 NULL");
            return;
        }

        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < list.Count; i++)
        {
            BattleUnitModel unit;
            try { unit = list[i]; } catch { continue; }
            if (unit == null) continue;

            int on0, off0;
            ReadStacks(unit, out on0, out off0);
            int pool = SkillPoolCount(unit);
            int s0 = Slot0SkillId(unit);

            if (sb.Length > 0) sb.Append(" | ");
            sb.Append(SpecialSkillSwap.SafeName(unit))
              .Append(" on=").Append(on0)
              .Append(" off=").Append(off0)
              .Append(" slot0=").Append(s0)
              .Append(" pool=").Append(pool);

            if (SpecialSkillSwap.IsRodionBody(unit)) continue; // 罗佳本体不动

            try { TrySwap(unit, from, on0, off0, s0, pool); }
            catch (Exception ex) { LogWarn($"[{from}] 过热替换异常 -> {ex.Message}"); }
        }

        Diag.Log("overheat", $"[{from}] #{hit} 我方 {list.Count} 个单位: {sb}");
    }

    private static void TrySwap(BattleUnitModel unit, string from, int on, int off, int curSlot0, int poolCount)
    {
        if (off <= 0 || on > 0) return; // 未过热，静默

        string un = SpecialSkillSwap.SafeName(unit);

        Il2CppSystem.Collections.Generic.List<SkillModel> skills = SpecialSkillSwap.SafeSkillList(unit);
        if (skills == null || skills.Count == 0)
        {
            Diag.Log("overheat", $"[{from}] {un} 过热但技能池为空（slot0={curSlot0}）");
            return;
        }

        SkillModel pick = SpecialSkillSwap.PickByTier(unit, skills, 3);
        if (pick == null)
        {
            Diag.Log("overheat", $"[{from}] {un} 过热但技能池里没有 3 层候选（slot0={curSlot0} pool={poolCount}）");
            return;
        }

        int target;
        try { target = pick.GetID(); }
        catch { return; }
        if (target <= 0)
        {
            Diag.Log("overheat", $"[{from}] {un} 择优技能 GetID<=0");
            return;
        }

        if (curSlot0 == target)
        {
            Diag.Log("overheat", $"[{from}] {un} 最左槽已是 {target}，跳过");
            return;
        }

        if (curSlot0 <= 0)
        {
            // 行动槽还没生成：本时机不能替换，但要把状态留痕，便于判断是不是时机问题
            Diag.Log("overheat", $"[{from}] {un} 过热且应换 {target}，但 slot0 读不到（槽未就绪）");
            return;
        }

        try { unit.ReplaceReadySkillAtoB(target, -1, 0); }
        catch (Exception ex)
        {
            LogWarn($"[{from}] {un} ReplaceReadySkillAtoB({target}) 失败 -> {ex.Message}");
            return;
        }

        int after = Slot0SkillId(unit);
        if (after == target)
        {
            _swapCount++;
            LogInfo($"过热[{from}]：{un}（预知眼 Off 层数={off}）最左槽 {curSlot0} -> {target}，第 {_swapCount} 次");
            Diag.Log("overheat", $"[{from}] ok {un} 槽0 {curSlot0} -> {target} off={off}");
        }
        else
        {
            Diag.Log("overheat", $"[{from}] fail {un} 调用后槽0 仍为 {after}（期望 {target}）");
        }
    }

    /// <summary>读预知眼两个 buff 的当前层数</summary>
    private static void ReadStacks(BattleUnitModel unit, out int on, out int off)
    {
        on = 0;
        off = 0;

        Il2CppSystem.Collections.Generic.List<BuffModel> models = null;
        try
        {
            BuffDetail detail = unit._buffDetail;
            if (detail != null) models = detail.GetActivatedBuffModelAll();
        }
        catch { }
        if (models == null) return;

        for (int i = 0; i < models.Count; i++)
        {
            BuffModel m;
            try { m = models[i]; } catch { continue; }
            if (m == null) continue;

            int kw = -1;
            try { kw = (int)m.GetMainKeyword(); } catch { continue; }
            if (kw < 0) continue;

            string name;
            try { name = BoostDot.KeywordName(kw); } catch { continue; }
            if (string.IsNullOrEmpty(name)) continue;

            int stack = 0;
            try { stack = m.GetCurrentStack(); } catch { }

            if (name == "FutureEyeOffRodion") off += stack;
            else if (name == "FutureEyeOnRodion") on += stack;
        }
    }

    private static int SkillPoolCount(BattleUnitModel unit)
    {
        try
        {
            var l = SpecialSkillSwap.SafeSkillList(unit);
            return l == null ? -1 : l.Count;
        }
        catch { return -1; }
    }

    /// <summary>仪表盘最左侧行动槽当前的技能 ID（失败返回 0）</summary>
    private static int Slot0SkillId(BattleUnitModel unit)
    {
        try
        {
            SinActionModel sa = unit.GetSinAction(0);
            if (sa == null) return 0;
            return unit.GetOneSkillID(sa);
        }
        catch { return 0; }
    }

    internal static void LogInfo(string msg)
    {
        try { Plugin.Logger?.LogInfo("[MirrorBoost][overheat] " + msg); } catch { }
    }

    internal static void LogWarn(string msg)
    {
        try { Plugin.Logger?.LogWarning("[MirrorBoost][overheat] " + msg); } catch { }
    }
}

/* ---------- 主钩子：回合开始（Before，已验证每回合必跑） ---------- */

[HarmonyPatch(typeof(BattleObjectManager), "OnRoundStart_Model_Before",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_OverheatSkillSwapBefore
{
    private static void Postfix(BattleObjectManager __instance)
    {
        try { OverheatSkillSwap.Apply(__instance, "before"); }
        catch (Exception ex) { OverheatSkillSwap.LogWarn("[before] 回合开始过热检查异常 -> " + ex.Message); }
    }
}

/* ---------- 副钩子：回合开始（After，留作第二道） ---------- */

[HarmonyPatch(typeof(BattleObjectManager), "OnRoundStart_Model_After",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_OverheatSkillSwapAfter
{
    private static void Postfix(BattleObjectManager __instance)
    {
        try { OverheatSkillSwap.Apply(__instance, "after"); }
        catch (Exception ex) { OverheatSkillSwap.LogWarn("[after] 回合开始过热检查异常 -> " + ex.Message); }
    }
}
