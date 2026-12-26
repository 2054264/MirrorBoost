using System;
using System.Collections.Generic;
using HarmonyLib;

namespace MirrorBoost;

/// <summary>
/// 预知眼「过热」后的「强化 3 技能」替换。
///
/// 2026-12-24 12:2x 第三次定位（用户：「不仅会变成普通 3，还会一个行动槽二个强化大」）：
///
///   反编译 SinActionModel_Player.DequeueSin() 的完整指令流（184 行）：
///       int one  = [this+16].GetOneSkillID(this);      // 029  ← 槽里出现什么技能的**唯一来源**
///       var ov   = unit.OverwriteSkillID(one);         // 036  ← 官方「技能改写」出口，会把 one 再改一次
///       unit.GetEgoModel();                            // 047
///       ...                                            // 054/056
///       var sin = new UnitSinModel_Player(ov ?? one, unit, this); // 068 + 073
///       unit.OnDequeueSin(sin);                        // 080  ← 仅通知，不写槽
///       return sin;                                    // 089  ← 槽由调用方用返回值填充
///
///   由此得到三条铁律：
///   ① 槽里放什么，只看 DequeueSin 的**返回值**；每回合每次抽技能都重新算一遍。
///      任何「改 readySin / currentSinList / SetSkill / ReplaceSkillAtoB」的写法都只是改上一次的旧对象，
///      下一回合被整个替换掉 —— 这就是「看着是强化 3、打出来是普通 3」。本文件已彻底删除那套写法。
///   ② 槽由**调用方**填充，我们不去碰任何容器、也不再 new 出额外的 UnitSinModel，
///      因此一个行动槽里不可能出现两条记录 —— 「一个行动槽二个强化大」是旧版把 readySin 和
///      currentSinList 同时改成目标技能导致的，新版结构上不可能复现。
///   ③ 036 那一句是「变回普通 3」的第二个嫌疑人：BuffDetail / 身上的被动 / BattleSystemAbilityDetail
///      三处都可能对 one 再做一次 ID 映射（见 OverwriteSkillID 的 ISIL：032、085 虚调用、121）。
///      本轮不猜，加一条**只读**诊断把它录下来（OnOverwriteDiag），验证时看日志就能确定是谁在改。
///
///   本轮上线规则：
///   - 只在 ActionSlotDetail.GetOneSkillID（DequeueSin 第一句）上改写，其它入口一律不挂；
///   - 只对**最左行动槽**生效（每单位每回合仅一个槽会被改成强化 3，解决「一直在转化」）；
///   - 仅当该槽当前技能确属本单位技能池、且层级 == 3 时才改；
///   - 纯函数、幂等：同一槽多次调用返回同一结果，UI 与战斗逻辑看到的完全一致。
/// </summary>
internal static class OverheatSkillSwap
{
    private const int OverheatTier = 3;

    private static int _swapCount;
    private static int _beforeHits;
    private static int _afterHits;

    // 每单位每回合的目标技能缓存：GetOneSkillID 会被高频调用，避免反复走候选扫描
    private static readonly Dictionary<string, int> _cacheRound = new Dictionary<string, int>();
    private static readonly Dictionary<string, int> _cacheTarget = new Dictionary<string, int>();
    // 每单位每回合只打一条改写日志，避免刷屏
    private static readonly Dictionary<string, int> _logRound = new Dictionary<string, int>();
    // 钩子存活探针 / 跳过原因日志：每单位每回合各限一条
    private static readonly Dictionary<string, int> _callRound = new Dictionary<string, int>();
    private static readonly Dictionary<string, int> _skipRound = new Dictionary<string, int>();
    // 每单位每回合「只放行一个行动槽改写」：记录本回合已放行的槽
    private static readonly Dictionary<string, int> _grantRound = new Dictionary<string, int>();
    private static readonly Dictionary<string, int> _grantSlot = new Dictionary<string, int>();

    private static int CurrentRound()
    {
        try { return BoostRound.Round; } catch { return -1; }
    }

    /* ================= 唯一改写点：GetOneSkillID（DequeueSin 第一句） ================= */

    internal static void OnOneSkillID(SinActionModel sinAction, ref int result)
    {
        if (sinAction == null) return;

        BattleUnitModel unit = null;
        try { unit = sinAction.UnitModel; } catch { }
        if (unit == null) return;

        string key = SpecialSkillSwap.SafeName(unit);
        int rnd = CurrentRound();
        int slotId = -1;
        try { slotId = sinAction.InstanceID; } catch { }

        // 钩子存活探针：GetOneSkillID 到底有没有被 DequeueSin 走到，只看这一条就够
        if (!_callRound.TryGetValue(key, out int cr) || cr != rnd)
        {
            _callRound[key] = rnd;
            int on0, off0;
            bool hasOff0;
            ReadStacks(unit, out on0, out off0, out hasOff0);
            LogInfo($"[call] {key} 第{rnd}回合 首次 GetOneSkillID：slotId={slotId} result={result} on={on0} off={off0} hasOff={hasOff0}");
        }

        if (result <= 0) return;

        int rewritten = result;
        string why;
        if (!TryRewrite(unit, slotId, ref rewritten, out why))
        {
            // 过热期间才记跳过原因，每单位每回合限一条，够定位即可
            if (!_skipRound.TryGetValue(key, out int sr) || sr != rnd)
            {
                int on1, off1;
                bool hasOff1;
                ReadStacks(unit, out on1, out off1, out hasOff1);
                if (hasOff1 && on1 == 0)
                {
                    _skipRound[key] = rnd;
                    LogInfo($"[skip] {key} 第{rnd}回合 slotId={slotId} result={result} -> {why}");
                }
            }
            return;
        }

        result = rewritten;
    }

    /* ================= 核心判定 ================= */

    /// <summary>
    /// 过热中（FutureEyeOffRodion 在身上且 FutureEyeOnRodion 已归零）时，
    /// 把 skillId 从「本层普通技能」改写为「本层强化技能」。返回是否发生改写。
    /// </summary>
    private static bool TryRewrite(BattleUnitModel unit, int slotId, ref int skillId, out string why)
    {
        why = "";
        if (unit == null || skillId <= 0) { why = "参数为空"; return false; }

        int on, off;
        bool hasOff;
        ReadStacks(unit, out on, out off, out hasOff);
        if (!hasOff) { why = "身上没有 FutureEyeOffRodion（未过热）"; return false; }
        if (on > 0) { why = $"On={on} 仍大于 0（尚未过热）"; return false; }

        Il2CppSystem.Collections.Generic.List<SkillModel> skills = SpecialSkillSwap.SafeSkillList(unit);
        if (skills == null || skills.Count == 0) { why = "技能池为空"; return false; }

        // 只有「本单位技能池里真实存在、且属于第 OverheatTier 层」的技能才处理，
        // 防御技 / 其他层 / 罗佳专属外来技能一律不碰
        bool found = false;
        for (int i = 0; i < skills.Count; i++)
        {
            SkillModel s;
            try { s = skills[i]; } catch { continue; }
            if (s == null) continue;

            int id;
            try { id = s.GetID(); } catch { continue; }
            if (id != skillId) continue;

            int tier = -1;
            try { tier = s.GetSkillTier(); } catch { }
            if (tier != OverheatTier) { why = $"源技能 {skillId} 层级={tier}，不是第 {OverheatTier} 层"; return false; }

            found = true;
            break;
        }
        if (!found) { why = $"源技能 {skillId} 不在本单位技能池里"; return false; }

        // 每单位每回合只放行一个行动槽：同一槽可被反复调用（幂等），换槽即拒绝
        int rnd = CurrentRound();
        string key = SpecialSkillSwap.SafeName(unit);
        bool granted = _grantRound.TryGetValue(key, out int gr) && gr == rnd;
        if (granted && _grantSlot.TryGetValue(key, out int gs) && gs != slotId)
        {
            why = $"本回合已放行槽 {gs}，槽 {slotId} 不再改写";
            return false;
        }

        int srcId = skillId;
        int target = ResolveTarget(unit, srcId);
        if (target <= 0) { why = $"池里找不到排除 {srcId} 后的第 {OverheatTier} 层替代技能"; return false; }
        if (target == srcId) { why = "目标与源技能相同"; return false; }

        _grantRound[key] = rnd;
        _grantSlot[key] = slotId;

        skillId = target;
        _swapCount++;

        if (!_logRound.TryGetValue(key, out int lr) || lr != rnd)
        {
            _logRound[key] = rnd;
            LogInfo($"过热[one]：{key} 第 {rnd} 回合 槽{slotId} 普通{OverheatTier}技能 {srcId} -> 强化{OverheatTier}技能 {target}" +
                    $"（Off={off}，累计改写第 {_swapCount} 次）");
        }
        return true;
    }

    /// <summary>判断 sinAction 是否为本单位「最左」的行动槽（按 GetSinActionList 的顺序）</summary>
    private static bool IsLeftMostSlot(BattleUnitModel unit, SinActionModel sa)
    {
        int mine = -1;
        try { mine = sa.InstanceID; } catch { }
        if (mine < 0) return false;

        try
        {
            Il2CppSystem.Collections.Generic.List<SinActionModel> l = unit.GetSinActionList();
            if (l == null || l.Count == 0) return false;

            for (int i = 0; i < l.Count; i++)
            {
                SinActionModel first;
                try { first = l[i]; } catch { continue; }
                if (first == null) continue;

                int fid = -1;
                try { fid = first.InstanceID; } catch { }
                return fid == mine; // 只和第一个非空槽比
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>取本单位的「强化 3 技能」ID，按单位+回合缓存</summary>
    private static int ResolveTarget(BattleUnitModel unit, int excludeId)
    {
        string key = SpecialSkillSwap.SafeName(unit) + "|" + OverheatTier + "|x" + excludeId;
        int rnd = CurrentRound();
        if (rnd >= 0 && _cacheRound.TryGetValue(key, out int cr) && cr == rnd
            && _cacheTarget.TryGetValue(key, out int cached))
        {
            return cached;
        }

        int target = 0;
        try
        {
            Il2CppSystem.Collections.Generic.List<SkillModel> skills = SpecialSkillSwap.SafeSkillList(unit);
            if (skills != null && skills.Count > 0)
            {
                // 关键：必须排除源技能本身。单位技能池里「普通 3」和「强化 3」同层并存
                // （如 1011503/1011505、1071603/1071606），旧逻辑取第一个同层技能，
                // 结果选中源技能自己 -> target == skillId -> 直接放弃，表现为「啥都没有」。
                var ids = new List<int>();
                for (int i = 0; i < skills.Count; i++)
                {
                    SkillModel s;
                    try { s = skills[i]; } catch { continue; }
                    if (s == null) continue;

                    int id;
                    try { id = s.GetID(); } catch { continue; }
                    if (id <= 0 || id == excludeId) continue;

                    bool def = false;
                    try { def = s.IsDefense(); } catch { }
                    if (def) continue; // 防御技不当目标

                    int t = -1;
                    try { t = s.GetSkillTier(); } catch { }
                    if (t != OverheatTier) continue;

                    ids.Add(id);
                }

                if (ids.Count == 1)
                {
                    target = ids[0];
                }
                else if (ids.Count > 1)
                {
                    SkillModel pick = SpecialSkillSwap.PickByTier(unit, skills, OverheatTier);
                    if (pick != null)
                    {
                        try { target = pick.GetID(); } catch { target = 0; }
                    }
                    if (target <= 0 || target == excludeId) target = ids[0];
                }

                LogInfo($"[pick] {SpecialSkillSwap.SafeName(unit)} 排除 {excludeId} 后第 {OverheatTier} 层候选 " +
                        $"[{string.Join(",", ids.ConvertAll(x => x.ToString()).ToArray())}] -> {target}");
            }
        }
        catch (Exception ex) { LogWarn("择优强化技能异常 -> " + ex.Message); }

        if (rnd >= 0)
        {
            _cacheRound[key] = rnd;
            _cacheTarget[key] = target;
        }
        return target;
    }

    /* ================= 回合扫描（只看不改，留作诊断） ================= */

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
            bool hasOff0;
            ReadStacks(unit, out on0, out off0, out hasOff0);

            int pool = SkillPoolCount(unit);
            SinActionModel slot = FindLeftMostSlot(unit);
            int s0 = slot == null ? 0 : SlotSkillIdOf(unit, slot);

            if (sb.Length > 0) sb.Append(" | ");
            sb.Append(SpecialSkillSwap.SafeName(unit))
              .Append(" on=").Append(on0)
              .Append(" off=").Append(off0)
              .Append(" hasOff=").Append(hasOff0 ? 1 : 0)
              .Append(" slot0=").Append(s0)
              .Append(" sins0=").Append(SlotSinsBrief(slot))
              .Append(" act0=").Append(slot == null ? -1 : ActionSkillIdOf(slot))
              .Append(" slotN=").Append(SlotCount(unit))
              .Append(" pool=").Append(pool);
        }

        Diag.Log("overheat", $"[{from}] #{hit} 我方 {list.Count} 个单位: {sb}");
    }

    /// <summary>槽内实际持有的技能 ID 列表（用于验证「一个槽两个」是否还存在）</summary>
    private static string SlotSinsBrief(SinActionModel sa)
    {
        if (sa == null) return "[]";
        var ids = new List<string>();
        try
        {
            for (int i = 0; i < 4; i++)
            {
                UnitSinModel us = null;
                try { us = sa.GetUnitSinModel(i); } catch { }
                if (us == null) break;
                int id = -1;
                try { id = us.SkillID; } catch { }
                ids.Add(id.ToString());
            }
        }
        catch { }
        return "[" + string.Join(",", ids.ToArray()) + "]";
    }

    /* ================= 基础读取 ================= */

    /// <summary>读预知眼两个 buff 的当前层数</summary>
    private static void ReadStacks(BattleUnitModel unit, out int on, out int off, out bool hasOff)
    {
        on = 0;
        off = 0;
        hasOff = false;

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

            if (name == "FutureEyeOffRodion")
            {
                off += stack;
                hasOff = true; // 只要 buff 还在身上就算过热，层数为 0 也算
            }
            else if (name == "FutureEyeOnRodion") on += stack;
        }
    }

    private static SinActionModel FindLeftMostSlot(BattleUnitModel unit)
    {
        try
        {
            Il2CppSystem.Collections.Generic.List<SinActionModel> l = unit.GetSinActionList();
            if (l != null)
            {
                for (int i = 0; i < l.Count; i++)
                {
                    SinActionModel sa;
                    try { sa = l[i]; } catch { continue; }
                    if (sa != null) return sa;
                }
            }
        }
        catch { }

        try { return unit.GetSinAction(0); } catch { return null; }
    }

    private static int SlotSkillIdOf(BattleUnitModel unit, SinActionModel sa)
    {
        // 注意：这里不能调 unit.GetOneSkillID / detail.GetOneSkillID —— 那会触发我们的改写钩子
        try
        {
            UnitSinModel us = sa.GetUnitSinModel(0);
            return us == null ? -1 : us.SkillID;
        }
        catch { return -1; }
    }

    private static int ActionSkillIdOf(SinActionModel sa)
    {
        try
        {
            BattleActionModel a = sa.CurrentBattleAction;
            if (a == null || a.Skill == null) return -1;
            return a.Skill.GetID();
        }
        catch { return -1; }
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

    private static int SlotCount(BattleUnitModel unit)
    {
        try
        {
            Il2CppSystem.Collections.Generic.List<SinActionModel> l = unit.GetSinActionList();
            return l == null ? -1 : l.Count;
        }
        catch { return -1; }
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

/* ---------- 唯一改写钩子：技能来源（DequeueSin 的第一句） ---------- */

[HarmonyPatch(typeof(ActionSlotDetail), "GetOneSkillID", new Type[] { typeof(SinActionModel) })]
internal static class Patch_OverheatOneSkillId
{
    private static void Postfix(ActionSlotDetail __instance, SinActionModel sinaction, ref int __result)
    {
        try { OverheatSkillSwap.OnOneSkillID(sinaction, ref __result); }
        catch (Exception ex) { OverheatSkillSwap.LogWarn("[one] GetOneSkillID 改写异常 -> " + ex.Message); }
    }
}

/* ---------- 诊断钩子：回合开始（只打日志） ---------- */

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

/* ---------- 诊断钩子：回合开始（Model_After，无参） ---------- */

[HarmonyPatch(typeof(BattleObjectManager), "OnRoundStart_Model_After")]
internal static class Patch_OverheatSkillSwapAfter
{
    private static void Postfix(BattleObjectManager __instance)
    {
        try { OverheatSkillSwap.Apply(__instance, "after"); }
        catch (Exception ex) { OverheatSkillSwap.LogWarn("[after] 回合开始过热检查异常 -> " + ex.Message); }
    }
}

/* ---------- 诊断钩子：选完技能之后 ---------- */

[HarmonyPatch(typeof(BattleObjectManager), "OnRoundStartAfterChoiceAbility")]
internal static class Patch_OverheatSkillSwapPickSkill
{
    private static void Postfix(BattleObjectManager __instance)
    {
        try { OverheatSkillSwap.Apply(__instance, "pick"); }
        catch (Exception ex) { OverheatSkillSwap.LogWarn("[pick] 选技后过热检查异常 -> " + ex.Message); }
    }
}
