using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace MirrorBoost;

/* ---------- 预知闪避追击：把「解兔」换成该单位自己的一技能 ---------- */

/// <summary>
/// 技能 1091608「预知」（拇指 父辈 罗佳 的闪避防御技）在成功闪避后，
/// 原版由 <c>SkillAbility_AttackAfterEvade1091608</c> 硬编码用 1091605「解兔」发动单方面追击。
/// 本补丁在追击动作生成瞬间把技能换成「发动追击的这个单位」自己的 1 技能，
/// 因此把该被动挂到任意单位身上时，追击都会用那个单位自己的 1 技能。
/// </summary>
internal static class PursuitSwap
{
    internal const int RabbitSkillId = 1091605;  // 解兔（原追击技能）
    internal const int PredictSkillId = 1091608; // 预知（闪避防御技）

    [ThreadStatic] private static bool _inPursuit;
    [ThreadStatic] private static bool _busy;

    private static int _swapCount;
    private static int _listDump;

    /// <summary>诊断：把 GetSkillList() 的实况打出来（限次，避免刷屏）</summary>
    internal static void DumpSkillList(BattleUnitModel unit, Il2CppSystem.Collections.Generic.List<SkillModel> list)
    {
        if (_listDump >= 12) return;
        _listDump++;
        try
        {
            var sb = new System.Text.StringBuilder();
            if (list == null) sb.Append("list=null");
            else
            {
                sb.Append("list=").Append(list.Count);
                int n = list.Count > 14 ? 14 : list.Count;
                for (int i = 0; i < n; i++)
                {
                    try
                    {
                        SkillModel s0 = list[i];
                        if (s0 == null) { sb.Append(" [null]"); continue; }
                        int id0 = 0, t0 = -9, dt0 = -9;
                        bool df0 = false;
                        try { id0 = s0.GetID(); } catch { }
                        try { t0 = s0.GetSkillTier(); } catch { }
                        try { dt0 = (int)s0.GetDefenseType(); } catch { }
                        try { df0 = s0.IsDefense(); } catch { }
                        sb.Append(' ').Append(id0).Append("/t").Append(t0).Append("/dt").Append(dt0).Append("/def").Append(df0 ? 1 : 0);
                    }
                    catch { sb.Append(" [err]"); }
                }
            }
            LogInfo("一技能列表：unit=" + SafeName(unit) + " NONE枚举=" + (int)DEFENSE_TYPE.NONE + " " + sb.ToString());
        }
        catch { }
    }

    internal static bool InPursuit
    {
        get => _inPursuit;
        set => _inPursuit = value;
    }

    internal static bool Busy => _busy;

    /// <summary>把动作上的技能强制换成目标技能，成功返回 true</summary>
    internal static bool TryForceChange(BattleActionModel action, BattleUnitModel unit, int targetId)
    {
        if (action == null || unit == null || targetId <= 0) return false;
        if (_busy) return false;

        _busy = true;
        try
        {
            bool ok = false;
            try { ok = action.TryChangeSkill(targetId); }
            catch (Exception ex) { LogWarn($"force: TryChangeSkill({targetId}) 失败 -> {ex.Message}"); }

            if (!ok)
            {
                try
                {
                    SkillModel t = SpecialSkillSwap.FindSkill(unit, targetId);
                    if (t != null)
                    {
                        action.ChangeSkill(t, true);
                        ok = action.GetSkillID() == targetId;
                    }
                }
                catch (Exception ex) { LogWarn($"force: ChangeSkill({targetId}) 失败 -> {ex.Message}"); }
            }

            return ok;
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// 动作生成时把「罗佳专属技能」改写为该单位自己的同层技能：
    /// 追击窗口里的解兔走一技能逻辑，其余（解鹿/处置/解象等由机制派发的技能）走通用映射。
    /// </summary>
    internal static void SwapIfRabbit(BattleActionModel action, string from)
    {
        if (action == null || _busy) return;

        _busy = true;
        try
        {
            int skillId = action.GetSkillID();
            bool isRodion = SpecialSkillSwap.IsRodionSkill(skillId);

            BattleUnitModel unit = null;
            try { unit = action.Model; } catch { }
            if (unit == null)
            {
                try { unit = action._model; } catch { }
            }

            if (_inPursuit || isRodion)
            {
                string un = unit == null ? "null" : SpecialSkillSwap.SafeName(unit);
                Diag.Log("pursuit.now", $"{from}: skillId={skillId} win={_inPursuit} rodion={isRodion} unit={un}");
            }

            if (!isRodion) return;
            if (unit == null) return;

            if (SpecialSkillSwap.IsRodionBody(unit)) return;

            int pickedId;
            if (skillId == RabbitSkillId)
            {
                SkillModel first = PickFirstSkill(unit, out pickedId);
                if (first == null || pickedId <= 0 || pickedId == RabbitSkillId) return;
            }
            else
            {
                pickedId = SpecialSkillSwap.Resolve(unit, skillId, from);
                if (pickedId <= 0) return;
            }

            bool ok = false;
            try { ok = action.TryChangeSkill(pickedId); }
            catch (Exception ex) { LogWarn($"{from}: TryChangeSkill({pickedId}) 失败 -> {ex.Message}"); }

            if (!ok)
            {
                try
                {
                    SkillModel target = SpecialSkillSwap.FindSkill(unit, pickedId);
                    if (target != null)
                    {
                        action.ChangeSkill(target, true);
                        ok = action.GetSkillID() == pickedId;
                    }
                }
                catch (Exception ex) { LogWarn($"{from}: ChangeSkill({pickedId}) 失败 -> {ex.Message}"); }
            }

            if (ok)
            {
                _swapCount++;
                LogInfo($"{from}: 罗佳技能 {skillId} -> {pickedId}（{SafeName(unit)}，窗口={_inPursuit}，第 {_swapCount} 次）");
            }
            else
            {
                LogWarn($"{from}: 技能改写未生效，仍为 {action.GetSkillID()}");
            }
        }
        catch (Exception ex)
        {
            LogWarn($"{from}: 追击技能改写异常 -> {ex.Message}");
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// 取该单位自己的一技能：技能层 1、非防御、可拼点的常规攻击技能。
    /// 2026-12-24 修正：同层存在强化/特殊版（ID != GetOriginalSkillByTier(1)）时优先取强化版，
    /// 没有强化版才回退原版一技能；两者都没有时才退化「技能列表里第一个非防御攻击技能」。
    /// 原实现「取 ID 最小」在多数人格上正好命中原版一技能，表现为战斗界面最左边技能槽
    /// 永远是普通一技能、过热后也不转强化版。
    /// </summary>
    internal static SkillModel PickFirstSkill(BattleUnitModel unit, out int pickedId)
    {
        pickedId = 0;
        Il2CppSystem.Collections.Generic.List<SkillModel> list;
        try { list = unit.GetSkillList(); }
        catch (Exception ex) { LogWarn("GetSkillList 失败 -> " + ex.Message); return null; }

        DumpSkillList(unit, list);

        if (list == null) return null;

        int origin = 0;
        try { if (unit != null) origin = unit.GetOriginalSkillByTier(1); }
        catch { origin = 0; }

        SkillModel enh = null; int enhId = 0;      // 强化/特殊版一技能
        SkillModel orig = null; int origId = 0;    // 原版一技能
        SkillModel any = null; int anyId = 0;      // 无原版信息时的最小 ID
        SkillModel fallback = null;                // 第一个非防御攻击技能

        for (int i = 0; i < list.Count; i++)
        {
            SkillModel s;
            try { s = list[i]; }
            catch { continue; }
            if (s == null) continue;

            int id;
            try { id = s.GetID(); }
            catch { continue; }
            if (id == RabbitSkillId || id == PredictSkillId) continue;

            // DEFENSE_TYPE 枚举值与游戏实际返回值对不上（攻击技实测 dt=4），只信 IsDefense()
            bool isDefense = false;
            try { isDefense = s.IsDefense(); }
            catch { }
            if (isDefense) continue;

            if (fallback == null) fallback = s;

            int tier = -1;
            try { tier = s.GetSkillTier(); }
            catch { }
            if (tier != 1) continue;

            bool canDuel = true;
            try { canDuel = s.skillData == null || s.skillData.canDuel; }
            catch { }
            if (!canDuel) continue;

            if (origin > 0)
            {
                if (id != origin)
                {
                    if (enh == null || id < enhId) { enh = s; enhId = id; }
                }
                else
                {
                    if (orig == null) { orig = s; origId = id; }
                }
            }
            else
            {
                if (any == null || id < anyId) { any = s; anyId = id; }
            }
        }

        SkillModel best = enh ?? orig ?? any;
        if (best != null)
        {
            pickedId = enh != null ? enhId : (orig != null ? origId : anyId);
            LogInfo($"一技能择优：unit={SafeName(unit)} 原版={origin} 强化={enhId} 原版候选={origId} -> 选中 {pickedId}");
            return best;
        }

        if (fallback != null)
        {
            try { pickedId = fallback.GetID(); }
            catch { pickedId = 0; }
            if (pickedId == RabbitSkillId || pickedId == PredictSkillId) { pickedId = 0; return null; }
            LogInfo($"一技能退化：unit={SafeName(unit)} 无 1 层常规技能，取 {pickedId}");
            return fallback;
        }

        return null;
    }

    private static string SafeName(BattleUnitModel unit)
    {
        try { return "unit" + unit.GetOriginUnitID(); } catch { }
        return "?";
    }

    private static void LogInfo(string msg)
    {
        try { Plugin.Logger?.LogInfo("[MirrorBoost][pursuit] " + msg); } catch { }
    }

    private static void LogWarn(string msg)
    {
        try { Plugin.Logger?.LogWarning("[MirrorBoost][pursuit] " + msg); } catch { }
    }
}

/* ---------- 追击窗口：进/出 AttackAfterEvade 的 OnTryEvade ---------- */

[HarmonyPatch(typeof(SkillAbility_AttackAfterEvade1091608), "OnTryEvade")]
internal static class Patch_PursuitWindow
{
    // 2026-12-24 回滚：上一轮改成 IntPtr __0/__1 造成 InvalidProgramException——
    // 目标 OnTryEvade 是 (BattleActionModel, BattleActionModel, BATTLE_EVENT_TIMING)，
    // 补丁把对象参数声明成 IntPtr 会让 Harmony 生成的 DMD 产生非法 IL，
    // 整个方法每次调用都抛 InvalidProgramException，追击窗口从未打开。
    // 结论：参数类型必须与目标签名一致，强类型才是对的。
    private static void Prefix(BattleActionModel action, BattleActionModel attackerAction)
    {
        PursuitSwap.InPursuit = true;
        try
        {
            int sid = -1;
            string an = "?";
            try { sid = action != null ? action.GetSkillID() : -1; } catch { }
            try
            {
                BattleUnitModel m = action != null ? action.Model : null;
                if (m != null) an = SpecialSkillSwap.SafeName(m);
            }
            catch { }
            Diag.Log("pursuit.win", $"OnTryEvade 进入 self={sid} unit={an}");
        }
        catch { }
    }

    private static void Finalizer(Exception __exception)
    {
        PursuitSwap.InPursuit = false;
        if (__exception != null) Diag.Log("pursuit.win", "OnTryEvade 抛异常 -> " + __exception.Message);
    }
}

/* ---------- 兜底：任何取技能 ID 的场合都把罗佳技能改成本单位同层技能 ---------- */

[HarmonyPatch(typeof(BattleActionModel), nameof(BattleActionModel.GetSkillID))]
internal static class Patch_ActionSkillIdEnforce
{
    private static void Postfix(BattleActionModel __instance, ref int __result)
    {
        if (PursuitSwap.Busy) return;
        if (__result <= 0) return;
        if (!SpecialSkillSwap.IsRodionSkill(__result)) return;

        BattleUnitModel unit = null;
        try { unit = __instance.Model; } catch { }
        if (unit == null) { try { unit = __instance._model; } catch { } }
        if (unit == null) return;
        if (SpecialSkillSwap.IsRodionBody(unit)) return;

        int original = __result;
        int target;
        if (original == PursuitSwap.RabbitSkillId)
        {
            int pickedId;
            SkillModel first = PursuitSwap.PickFirstSkill(unit, out pickedId);
            if (first == null || pickedId <= 0) return;
            target = pickedId;
        }
        else
        {
            target = SpecialSkillSwap.Resolve(unit, original, "id.enforce");
            if (target <= 0) return;
        }

        if (target == original) return;

        if (PursuitSwap.TryForceChange(__instance, unit, target))
        {
            Diag.Log("pursuit.enforce", $"{original} -> {target}（{SpecialSkillSwap.SafeName(unit)}）");
        }
        __result = target;
    }
}

/* ---------- 拦截：追击动作一经生成就换技能 ---------- */

[HarmonyPatch]
internal static class Patch_PursuitActionHook
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (var ctor in typeof(BattleActionModel).GetConstructors())
            yield return ctor;

        var change = AccessTools.Method(typeof(BattleActionModel), nameof(BattleActionModel.ChangeSkill));
        if (change != null) yield return change;

        var tryChange = AccessTools.Method(typeof(BattleActionModel), nameof(BattleActionModel.TryChangeSkill));
        if (tryChange != null) yield return tryChange;
    }

    private static void Postfix(BattleActionModel __instance)
    {
        string tag = "action";
        try
        {
            PursuitSwap.SwapIfRabbit(__instance, tag);
        }
        catch { }
    }
}

/* ---------- 技能派发入口：靠近原版「用某技能插一刀」的真实通道 ---------- */

/// <summary>
/// 原版 SkillAbility_AttackAfterEvade1091608 的闪避追击并不是「改动作」，
/// 而是走 <c>Util.CutInActionBySkillId(unit, 1091605, ...)</c> 直接按技能 ID 插一条行动。
/// 别人格里没有 1091605，于是不产生追击。这里在入口处把技能 ID 换成本单位自己的技能。
/// </summary>
[HarmonyPatch(typeof(Util), nameof(Util.CutInActionBySkillId))]
internal static class Patch_CutInSkillId
{
    private static void Prefix(BattleUnitModel __0, ref int __1)
    {
        try
        {
            if (__0 == null) return;
            __1 = SpecialSkillSwap.RewriteEntry(__0, __1, "cutin.id", true);
        }
        catch (Exception ex)
        {
            Diag.Log("entry.cutin.id", "前缀异常 -> " + ex.Message);
        }
    }
}

/// <summary>按技能层插行动（CutInActionByTier）：只做观测，确认有没有走这条路。</summary>
[HarmonyPatch(typeof(Util), nameof(Util.CutInActionByTier))]
internal static class Patch_CutInTier
{
    private static void Prefix(BattleUnitModel __0, int __1)
    {
        try
        {
            string un = __0 == null ? "null" : SpecialSkillSwap.SafeName(__0);
            Diag.Log("entry.cutin.tier", $"unit={un} tier={__1}");
        }
        catch { }
    }
}

/// <summary>用技能 ID 新建一条 sin action（追击/额外行动的另一条常见通道）。</summary>
#if false // v2 停用：改写型高风险入口，疑似 coreclr 崩溃源
[HarmonyPatch(typeof(BattleUnitModel), nameof(BattleUnitModel.AddNewSinActionModelWithSkill))]
internal static class Patch_SinActionWithSkill
{
    private static void Prefix(BattleUnitModel __instance, ref int __0)
    {
        try
        {
            __0 = SpecialSkillSwap.RewriteEntry(__instance, __0, "sinaction.add", true);
        }
        catch (Exception ex)
        {
            Diag.Log("entry.sinaction.add", "前缀异常 -> " + ex.Message);
        }
    }
}

/// <summary>技能 ID 覆盖入口（部分机制用 OverwriteSkillID 把技能换成别的）。</summary>
[HarmonyPatch(typeof(BattleUnitModel), nameof(BattleUnitModel.OverwriteSkillID))]
internal static class Patch_OverwriteSkillID
{
    private static void Prefix(BattleUnitModel __instance, ref int __0)
    {
        try
        {
            __0 = SpecialSkillSwap.RewriteEntry(__instance, __0, "overwrite.id", true);
        }
        catch (Exception ex)
        {
            Diag.Log("entry.overwrite.id", "前缀异常 -> " + ex.Message);
        }
    }
}

#endif
/* ---------- 闪避结算链观测：OnFailedEvade / OnEndEnemyAttack / AddAbilityThisRound ---------- */

#if false // 2026-12-24 彻底停用：此补丁是崩溃源头，不可恢复
// 结论：目标 OnFailedEvade 的 IL2CPP 原生实现只有 `mov byte ptr [rcx+68h],1; ret`，
// 方法体完全不读取 evadeAction / attackAction，调用方合法地可以传 null。
// 而 Harmony 为 il2cpp 方法生成的 (il2cpp -> managed) bridge 会无条件把每个对象参数
// 交给 Il2CppObjectPool.Get -> il2cpp_object_get_class，null/野指针即 AccessViolation。
// 关键：bridge 的参数转换由**目标方法签名**决定，与补丁声明的类型无关，
// 因此把参数改成 IntPtr __0/__1 **完全无效**（实测 bridge 签名已变为 3 个 IntPtr 仍崩）。
// 唯一安全做法：不 patch 这个方法。此处仅为保留诊断代码历史。
[HarmonyPatch(typeof(SystemAbility_CheckEvade1091608), "OnFailedEvade")]
internal static class Patch_EvadeFailedHook
{
    private static void Prefix(IntPtr __0, IntPtr __1)
    {
        try
        {
            Diag.Log("evade.fail", $"闪避失败 a0=0x{__0.ToInt64():X} a1=0x{__1.ToInt64():X}");
        }
        catch { }
    }
}
#endif

#if false // v2 停用：Postfix __exception 在 IL2CPP 目标上不支持
[HarmonyPatch(typeof(SystemAbility_CheckEvade1091608), "OnEndEnemyAttack")]
internal static class Patch_EvadeEndHook
{
    private static void Prefix(BattleActionModel action)
    {
        try
        {
            int s = action != null ? action.GetSkillID() : -1;
            string un = "?";
            try
            {
                BattleUnitModel m = action != null ? action.Model : null;
                if (m != null) un = SpecialSkillSwap.SafeName(m);
            }
            catch { }
            Diag.Log("evade.end", $"进入 self={s} unit={un}");
        }
        catch { }
    }

    private static void Postfix(System.Exception __exception)
    {
        if (__exception != null) Diag.Log("evade.end", "异常 -> " + __exception.Message);
    }
}

#endif
[HarmonyPatch(typeof(BattleUnitModel), nameof(BattleUnitModel.AddAbilityThisRound))]
internal static class Patch_AbilityThisRound
{
    private static void Prefix(BattleUnitModel __instance, SYSTEM_ABILITY_KEYWORD __0)
    {
        try
        {
            int kw = (int)__0;
            if (kw != 501 && kw != 502) return;
            Diag.Log("ability.round", $"unit={SpecialSkillSwap.SafeName(__instance)} kw={kw}");
        }
        catch { }
    }
}
