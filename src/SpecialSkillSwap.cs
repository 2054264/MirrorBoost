using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace MirrorBoost;

/* ---------- 罗佳专属技能外挂到别人格时，换成本人格同层技能 ---------- */

/// <summary>
/// 10916「拇指 父辈 罗佳」的专属技能（1/2/3 技能与特殊技能）在挂到别人格身上后，
/// 技能池与行动槽里出现的仍是罗佳的技能 ID，表现为「过载后发出强化 3 技能或 3 技能」
/// 这类效果用到的是别人的招式。
/// 本类把这些 ID 统一改写为「承载被动的那个单位」自己同技能层的技能：
///   1 层：1091601 / 1091605（解兔）  -&gt; 该单位 1 技能
///   2 层：1091602 / 1091606（解鹿）  -&gt; 该单位 2 技能
///   3 层：1091603（解象）/ 1091607（处置） -&gt; 该单位 3 技能
/// 罗佳本体（originUnitID = 10916）或该单位本身已拥有该技能时一律不动。
/// </summary>
internal static class SpecialSkillSwap
{
    internal const int RodionIdentityId = 10916;

    internal const int KillSkillId = 1091607;   // 处置（特殊 3 技能）
    internal const int EsotericSkillId = 1091603; // 解象（3 技能）
    internal const int DeerSkillId = 1091606;   // 解鹿（特殊 2 技能）
    internal const int RabbitSkillId = 1091605; // 解兔（特殊 1 技能）

    private static readonly Dictionary<int, int> TierMap = new Dictionary<int, int>
    {
        { 1091601, 1 }, { 1091605, 1 },
        { 1091602, 2 }, { 1091606, 2 },
        { 1091603, 3 }, { 1091607, 3 },
    };

    private static int _swapCount;

    /// <summary>该技能 ID 是否属于罗佳专属技能表</summary>
    internal static bool IsRodionSkill(int skillId)
    {
        return TierMap.ContainsKey(skillId);
    }

    /// <summary>
    /// 计算替换目标：外来技能且本单位不拥有时，返回本单位同层技能 ID；否则返回 0。
    /// </summary>
    internal static int Resolve(BattleUnitModel unit, int skillId, string from)
    {
        if (unit == null) return 0;
        if (!TierMap.TryGetValue(skillId, out int tier)) return 0;

        int originTierId = 0;
        try { if (unit != null) originTierId = unit.GetOriginalSkillByTier(tier); }
        catch { originTierId = 0; }

        if (IsRodionBody(unit))
        {
            Diag.Log("swap.skip", $"{from}: {skillId} 罗佳本体({SafeName(unit)})不动");
            return 0;
        }

        // 只有当该技能本来就是「本单位该技能层的原版技能」时才放行；
        // 绝不能拿运行时技能池判断——机制把罗佳技能塞进池子后，池子里本来就有它。
        if (originTierId == skillId) return 0;

        Il2CppSystem.Collections.Generic.List<SkillModel> list = SafeSkillList(unit);
        if (list == null || list.Count == 0) return 0;

        SkillModel pick = PickByTier(unit, list, tier);
        if (pick == null)
        {
            Diag.Log("swap.none", $"{from}: {skillId}({tier} 层) 在 {SafeName(unit)} 技能池里找不到同层候选");
            return 0;
        }

        int pickedId;
        try { pickedId = pick.GetID(); }
        catch { return 0; }

        if (pickedId <= 0 || pickedId == skillId) return 0;

        _swapCount++;
        LogInfo($"{from}: 罗佳技能 {skillId}({tier} 层) -> 本单位 {pickedId}（{SafeName(unit)}，第 {_swapCount} 次）");
        return pickedId;
    }

    /// <summary>
    /// 统一的「技能派发入口」改写：罗佳专属技能一律换成该单位自己的同层技能。
    /// 1 层（含解兔 1091605）用「一技能优先」策略，其余按层择优。
    /// </summary>
    internal static int RewriteEntry(BattleUnitModel unit, int skillId, string from, bool preferFirst = true)
    {
        if (unit == null || skillId <= 0) return skillId;
        if (!TierMap.TryGetValue(skillId, out int tier)) return skillId;

        string un = SafeName(unit);
        Diag.Log("entry." + from, $"{skillId}({tier}层) unit={un}");

        if (IsRodionBody(unit)) return skillId;

        if (preferFirst && tier == 1)
        {
            int pickedId;
            SkillModel first = PursuitSwap.PickFirstSkill(unit, out pickedId);
            if (first != null && pickedId > 0 && pickedId != skillId)
            {
                _swapCount++;
                Diag.Log("entry." + from, $"{skillId} -> {pickedId}（{un} 一技能，第 {_swapCount} 次）");
                return pickedId;
            }
        }

        int repl = Resolve(unit, skillId, from);
        return repl > 0 ? repl : skillId;
    }

    /// <summary>技能池添加前改写技能 ID</summary>
    internal static void RewriteForPool(BattleUnitModel unit, ref int skillId, string from)
    {
        int repl = Resolve(unit, skillId, from);
        if (repl > 0) skillId = repl;
    }

    /// <summary>技能替换目标改写（a -&gt; b 里的 b）</summary>
    internal static void RewriteForReplace(BattleUnitModel unit, ref int skillId, string from)
    {
        int repl = Resolve(unit, skillId, from);
        if (repl > 0) skillId = repl;
    }

    internal static bool IsRodionBody(BattleUnitModel unit)
    {
        try
        {
            if (unit.GetOriginUnitID() == RodionIdentityId) return true;
        }
        catch { }
        return false;
    }

    internal static Il2CppSystem.Collections.Generic.List<SkillModel> SafeSkillList(BattleUnitModel unit)
    {
        try { return unit.GetSkillList(); }
        catch (Exception ex) { LogWarn("GetSkillList 失败 -> " + ex.Message); return null; }
    }

    internal static bool ContainsSkill(Il2CppSystem.Collections.Generic.List<SkillModel> list, int skillId)
    {
        for (int i = 0; i < list.Count; i++)
        {
            SkillModel s;
            try { s = list[i]; } catch { continue; }
            if (s == null) continue;
            int id;
            try { id = s.GetID(); } catch { continue; }
            if (id == skillId) return true;
        }
        return false;
    }

    /// <summary>
    /// 按技能层挑本单位技能：非防御、非罗佳专属、层数匹配。
    /// 同层有多个时优先「强化/特殊版」（即该单位 GetOriginalSkillByTier 之外的技能），
    /// 没有强化版时退回该单位本层的三技能（原版技能）。
    /// </summary>
    internal static SkillModel PickByTier(BattleUnitModel unit, Il2CppSystem.Collections.Generic.List<SkillModel> list, int tier)
    {
        var cands = new List<SkillModel>();
        var candIds = new List<int>();
        var duel = new List<bool>();

        for (int i = 0; i < list.Count; i++)
        {
            SkillModel s;
            try { s = list[i]; } catch { continue; }
            if (s == null) continue;

            int id;
            try { id = s.GetID(); } catch { continue; }
            if (id <= 0) continue;
            if (TierMap.ContainsKey(id)) continue;

            // DEFENSE_TYPE 枚举值与游戏实际返回值对不上（攻击技实测 dt=4），只信 IsDefense()
            bool isDefense = false;
            try { isDefense = s.IsDefense(); }
            catch { }
            if (isDefense) continue;

            int st = -1;
            try { st = s.GetSkillTier(); } catch { }
            if (st != tier) continue;

            bool canDuel = true;
            try { canDuel = s.skillData == null || s.skillData.canDuel; }
            catch { }

            cands.Add(s);
            candIds.Add(id);
            duel.Add(canDuel);
        }

        if (cands.Count == 0) return null;
        if (cands.Count == 1) return cands[0];

        // 优先可对战技能
        int pool = 0;
        for (int i = 0; i < cands.Count; i++) if (duel[i]) pool++;
        if (pool == 0) for (int i = 0; i < cands.Count; i++) duel[i] = true;

        int origin = 0;
        try { if (unit != null) origin = unit.GetOriginalSkillByTier(tier); }
        catch { origin = 0; }

        int pickIdx = -1;

        // 1) 优先强化/特殊版：本层技能中不等于「原版技能」的那个
        if (origin > 0)
        {
            for (int i = 0; i < cands.Count; i++)
                if (duel[i] && candIds[i] != origin) { pickIdx = i; break; }
            if (pickIdx < 0)
                for (int i = 0; i < cands.Count; i++)
                    if (duel[i] && candIds[i] == origin) { pickIdx = i; break; }
        }

        // 2) 无原版信息时取 ID 最小者（与旧行为一致）
        if (pickIdx < 0)
        {
            int minId = int.MaxValue;
            for (int i = 0; i < cands.Count; i++)
                if (duel[i] && candIds[i] < minId) { minId = candIds[i]; pickIdx = i; }
        }

        if (pickIdx < 0) pickIdx = 0;
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < candIds.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(candIds[i]);
        }
        LogInfo($"{tier} 层择优：候选 [{sb}] 原版={origin} -> 选中 {candIds[pickIdx]}");
        return cands[pickIdx];
    }

    /// <summary>按技能 ID 从该单位技能列表取技能对象</summary>
    internal static SkillModel FindSkill(BattleUnitModel unit, int skillId)
    {
        var list = SafeSkillList(unit);
        if (list == null) return null;
        for (int i = 0; i < list.Count; i++)
        {
            SkillModel s;
            try { s = list[i]; } catch { continue; }
            if (s == null) continue;
            try { if (s.GetID() == skillId) return s; } catch { }
        }
        return null;
    }

    internal static string SafeName(BattleUnitModel unit)
    {
        try { return "unit" + unit.GetOriginUnitID(); } catch { }
        return "?";
    }

    internal static void LogInfo(string msg)
    {
        try { Plugin.Logger?.LogInfo("[MirrorBoost][skillswap] " + msg); } catch { }
    }

    internal static void LogWarn(string msg)
    {
        try { Plugin.Logger?.LogWarning("[MirrorBoost][skillswap] " + msg); } catch { }
    }
}

/* ---------- 技能池添加：过载/击杀等机制把罗佳技能塞进池子时改写 ---------- */

[HarmonyPatch(typeof(BattleUnitModel), nameof(BattleUnitModel.AddSkillToSkillPool))]
internal static class Patch_SkillSwapPoolAdd
{
    private static void Prefix(BattleUnitModel __instance, ref int __0)
    {
        try { __0 = SpecialSkillSwap.RewriteEntry(__instance, __0, "pool.add"); }
        catch (Exception ex) { SpecialSkillSwap.LogWarn("pool.add 前缀异常 -> " + ex.Message); }
    }
}

/* ---------- 技能槽替换：a 换成 b ---------- */

[HarmonyPatch(typeof(BattleUnitModel), nameof(BattleUnitModel.ReplaceSkillAtoB))]
internal static class Patch_SkillSwapReplaceAtoB
{
    private static void Prefix(BattleUnitModel __instance, ref int __1)
    {
        try { __1 = SpecialSkillSwap.RewriteEntry(__instance, __1, "replace.a2b"); }
        catch (Exception ex) { SpecialSkillSwap.LogWarn("replace.a2b 前缀异常 -> " + ex.Message); }
    }
}

/* ---------- 备战技能替换：b 是替换目标 ---------- */

[HarmonyPatch(typeof(BattleUnitModel), nameof(BattleUnitModel.ReplaceReadySkillAtoB))]
internal static class Patch_SkillSwapReplaceReady
{
    private static void Prefix(BattleUnitModel __instance, ref int __0)
    {
        try { __0 = SpecialSkillSwap.RewriteEntry(__instance, __0, "replace.ready"); }
        catch (Exception ex) { SpecialSkillSwap.LogWarn("replace.ready 前缀异常 -> " + ex.Message); }
    }
}

/* ---------- 防御技能加入：预知眼等机制把罗佳防御技塞进来时改写 ---------- */

[HarmonyPatch(typeof(BattleUnitModel), nameof(BattleUnitModel.AddDefenseSkillByID))]
internal static class Patch_SkillSwapAddDefense
{
    private static void Prefix(BattleUnitModel __instance, ref int __0)
    {
        try { __0 = SpecialSkillSwap.RewriteEntry(__instance, __0, "add.defense"); }
        catch (Exception ex) { SpecialSkillSwap.LogWarn("add.defense 前缀异常 -> " + ex.Message); }
    }
}

/* ---------- 默认技能加入 ---------- */

[HarmonyPatch(typeof(BattleUnitModel), nameof(BattleUnitModel.AddDefaultSkillById))]
internal static class Patch_SkillSwapAddDefault
{
    private static void Prefix(BattleUnitModel __instance, ref int __0)
    {
        try { __0 = SpecialSkillSwap.RewriteEntry(__instance, __0, "add.default"); }
        catch (Exception ex) { SpecialSkillSwap.LogWarn("add.default 前缀异常 -> " + ex.Message); }
    }
}
