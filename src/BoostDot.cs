using System;
using System.Collections.Generic;
using HarmonyLib;

namespace MirrorBoost;

/// <summary>
/// Dot（燃烧/破裂/震颤/出血/沉没）与自身增益（呼吸/充能）强化：
///   dotstack / breathstack / chargestack  强度无上限（放开 buff 的最大强度）
///   dotturn  / breathturn  / chargeturn   层数不消耗（回合结束 / 使用时不减 turn）
/// 判定依据是 buff 的主关键字，作用对象是 buff 的持有单位本身，
/// 阵营与具体单位跟随配置台里勾选的玩家方 / 敌方白名单。
/// </summary>
internal static class BoostDot
{
    /// <summary>强度上限放大到的目标值</summary>
    internal const int MaxStackCap = 999999;

    /// <summary>dot 关键字：Combustion(38) Laceration(39) Vibration(40) Burst(41) Sinking(42)</summary>
    private static readonly HashSet<int> DotKeywords = new HashSet<int> { 38, 39, 40, 41, 42 };

    private static BattleObjectManager _manager;

    private static readonly object KwGate = new object();
    private static readonly Dictionary<int, string> _kwNames = new Dictionary<int, string>();

    internal static void RememberManager(BattleObjectManager manager)
    {
        if (manager != null) _manager = manager;
    }

    /// <summary>关键字枚举名缓存（呼吸 / 充能按其名称归类，避免硬编码数值）</summary>
    internal static string KeywordName(int keyword)
    {
        lock (KwGate)
        {
            string cached;
            if (_kwNames.TryGetValue(keyword, out cached)) return cached;
            string name = "";
            try { name = Enum.GetName(typeof(BUFF_UNIQUE_KEYWORD), keyword) ?? ""; }
            catch { }
            _kwNames[keyword] = name;
            return name;
        }
    }

    /// <summary>
    /// dot 的枚举名前缀：震颤等 dot 被「转化」后是独立关键字（VibrationIgnition=1002 等），
    /// 数值不在 DotKeywords 里，必须按名字前缀一并归入 dot，否则上限与不消耗都漏掉。
    /// </summary>
    private static readonly string[] DotNamePrefixes = { "Vibration" };

    /// <summary>按主关键字归类：dot / 呼吸 / 充能 / 其他</summary>
    internal static BoostKind KindOf(int keyword)
    {
        string name = KeywordName(keyword);
        if (name.IndexOf("Breath", StringComparison.OrdinalIgnoreCase) >= 0) return BoostKind.Breath;
        if (name.IndexOf("Charge", StringComparison.OrdinalIgnoreCase) >= 0) return BoostKind.Charge;
        if (DotKeywords.Contains(keyword)) return BoostKind.Dot;
        for (int i = 0; i < DotNamePrefixes.Length; i++)
        {
            if (name.StartsWith(DotNamePrefixes[i], StringComparison.OrdinalIgnoreCase)) return BoostKind.Dot;
        }
        return BoostKind.Other;
    }

    internal static BoostKind KindOf(BuffModel buff)
    {
        try
        {
            if (buff == null) return BoostKind.Other;
            return KindOf((int)buff.GetMainKeyword());
        }
        catch
        {
            return BoostKind.Other;
        }
    }

    private static readonly object OwnerGate = new object();
    private static readonly Dictionary<int, BattleUnitModel> _owners = new Dictionary<int, BattleUnitModel>();

    /// <summary>登记单位，供 buff 反查持有者（BuffModel 内部只存 _ownerInstanceID）</summary>
    internal static void RememberOwner(BattleUnitModel unit)
    {
        if (unit == null) return;
        try
        {
            int id = unit.InstanceID;
            lock (OwnerGate) _owners[id] = unit;
        }
        catch { }
    }

    /// <summary>buff 的持有单位，取不到返回 null（此时不干预）</summary>
    internal static BattleUnitModel OwnerOf(BuffModel buff)
    {
        try
        {
            if (buff == null) return null;
            int id = buff.GetOwnerInstanceID();
            lock (OwnerGate)
            {
                BattleUnitModel unit;
                if (_owners.TryGetValue(id, out unit) && unit != null) return unit;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>类别对应的配置表列号：0=dot 1=呼吸 2=充能 3=其余</summary>
    internal static int CapIndex(BoostKind kind)
    {
        switch (kind)
        {
            case BoostKind.Dot: return 0;
            case BoostKind.Breath: return 1;
            case BoostKind.Charge: return 2;
            default: return 3;
        }
    }

    /// <summary>
    /// 配置档位：我方 / 敌方 / 敌方里的 BOSS。
    /// BOSS 白名单（bosses=）非空时，名单外的 BOSS 退回普通敌方档，等于走原版。
    /// </summary>
    internal static int TierOf(BattleUnitModel unit, int faction)
    {
        if (faction == 0) return BoostConfig.TierMe;
        if (!IsBoss(unit)) return BoostConfig.TierFoe;
        return BoostConfig.BossAllowed(BoostUtil.NameOf(unit)) ? BoostConfig.TierBoss : BoostConfig.TierFoe;
    }

    private static readonly UNIT_KEYWORD[] BossKeywords =
    {
        UNIT_KEYWORD.BOSS_RAID_MAIN_UNIT,
        UNIT_KEYWORD.UNDERBOSS_FIRED,
        UNIT_KEYWORD.THUMB_LEVEL_MIDDLE_CAPO_UNDERBOSS,
        UNIT_KEYWORD.DISTORTION,
        UNIT_KEYWORD.FINGER_CANCELED,
        UNIT_KEYWORD.KING_OF_ALL_COCKROACHES
    };

    /// <summary>BOSS 判定：异想体/部位，或带 BOSS 类单位关键字</summary>
    internal static bool IsBoss(BattleUnitModel unit)
    {
        try
        {
            if (unit == null) return false;
            if (unit.IsAbnormalityOrPart) return true;
            for (int i = 0; i < BossKeywords.Length; i++)
            {
                try
                {
                    if (unit.HasUnitKeyword(BossKeywords[i])) return true;
                }
                catch { }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>该 buff 的强度上限设定：-1 不干预，0 无上限，N 上限固定为 N</summary>
    internal static int CapOf(BuffModel buff)
    {
        try
        {
            if (buff == null) return BoostConfig.CapUnset;
            var unit = OwnerOf(buff);
            if (unit == null) return BoostConfig.CapUnset;
            int faction = (int)unit.Faction;
            if (!BoostUtil.PersonPass(unit, faction)) return BoostConfig.CapUnset;
            int tier = TierOf(unit, faction);
            int kw = -1;
            try { kw = (int)buff.GetMainKeyword(); }
            catch { kw = -1; }
            if (kw >= 0)
            {
                int custom = BoostConfig.CustomOf(tier, kw);
                if (custom >= 0) return custom;
            }
            return BoostConfig.CapOf(tier, CapIndex(KindOf(kw)));
        }
        catch
        {
            return BoostConfig.CapUnset;
        }
    }

    /// <summary>该 buff 是否吃「层数不消耗」（只作用于持有者自身）</summary>
    internal static bool WantTurn(BuffModel buff)
    {
        try
        {
            if (buff == null) return false;
            var unit = OwnerOf(buff);
            if (unit == null) return false;
            int faction = (int)unit.Faction;
            if (!BoostUtil.PersonPass(unit, faction)) return false;
            int tier = TierOf(unit, faction);
            if (faction == 0)
            {
                // 我方常驻 buff：配了 keep.关键字 的一律不消耗层数
                int keepKw = -1;
                try { keepKw = (int)buff.GetMainKeyword(); } catch { keepKw = -1; }
                if (keepKw >= 0 && BoostConfig.KeepOf(keepKw) > 0) return true;
            }
            return BoostConfig.TurnOn(tier, CapIndex(KindOf(buff)));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>关键字名或数字解析成关键字值，失败返回 -1</summary>
    internal static int KeywordValue(string raw)
    {
        string s = (raw ?? "").Trim();
        if (s.Length == 0) return -1;
        int n;
        if (int.TryParse(s, out n)) return n >= 0 ? n : -1;
        try
        {
            foreach (var name in Enum.GetNames(typeof(BUFF_UNIQUE_KEYWORD)))
            {
                if (string.Equals(name, s, StringComparison.OrdinalIgnoreCase))
                    return (int)Enum.Parse(typeof(BUFF_UNIQUE_KEYWORD), name);
            }
        }
        catch { }
        return -1;
    }

    /// <summary>按 BuffDetail 层拿到的单位判断层数不消耗</summary>
    internal static bool WantTurn(BattleUnitModel unit, BUFF_UNIQUE_KEYWORD keyword)
    {
        try
        {
            if (unit == null) return false;
            int faction = (int)unit.Faction;
            if (!BoostUtil.PersonPass(unit, faction)) return false;
            int tier = TierOf(unit, faction);
            string pname = BoostUtil.NameOf(unit);
            if (faction == 0 && BoostConfig.KeepOf((int)keyword) > 0)
                return BoostConfig.KeepPersonAllowed((int)keyword, pname, true);
            return BoostConfig.TurnOn(tier, CapIndex(KindOf((int)keyword)));
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>buff 归类：dot / 呼吸 / 充能（后两者为自身增益）/ 其余</summary>
internal enum BoostKind
{
    Dot,
    Breath,
    Charge,
    Other
}

/* ---------------- 持有者登记 ---------------- */

[HarmonyPatch(typeof(BuffModel), "Init", new Type[] { typeof(BattleUnitModel) })]
internal static class Patch_BuffInit
{
    private static void Postfix(BattleUnitModel owner)
    {
        BoostDot.RememberOwner(owner);
    }
}

/* ---------------- 强度无上限 ---------------- */

[HarmonyPatch(typeof(BuffModel), "GetMaxStack", new Type[0])]
internal static class Patch_BuffMaxStack
{
    private static void Postfix(BuffModel __instance, ref int __result)
    {
        try
        {
            int cap = BoostDot.CapOf(__instance);
            if (cap < 0) return;
            int target = cap == 0 ? BoostDot.MaxStackCap : cap;
            if (__result == target) return;
            int before = __result;
            __result = target;
            int kw = (int)__instance.GetMainKeyword();
            Diag.Log("buff.maxstack", $"主关键字={kw}({BoostDot.KeywordName(kw)}) 归类={BoostDot.KindOf(kw)} 上限 {before}->{target}");
        }
        catch { }
    }
}

// 每回合可叠加的上限：仅记录实际返回值，先观察再决定是否改写，避免误伤其他 buff
[HarmonyPatch(typeof(BuffModel), "GetStackLimitPerTurn", new Type[0])]
internal static class Patch_BuffStackLimitPerTurn
{
    private static void Postfix(BuffModel __instance, ref Il2CppSystem.Nullable<int> __result)
    {
        try
        {
            int kw = (int)__instance.GetMainKeyword();
            var kind = BoostDot.KindOf(kw);
            if (kind != BoostKind.Dot) return;
            bool has = __result.HasValue;
            Diag.Log("dot.limit", $"主关键字={kw}({BoostDot.KeywordName(kw)}) 每回合上限={(has ? __result.Value.ToString() : "无限制")}");
        }
        catch { }
    }
}

/* ---------------- 层数不消耗：BuffModel 层 ---------------- */

[HarmonyPatch]
internal static class Patch_BuffLoseTurn
{
    private static System.Reflection.MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(BuffModel), "LoseTurn",
            new Type[] { typeof(BattleUnitModel), typeof(BATTLE_EVENT_TIMING), typeof(int).MakeByRefType(), typeof(int) });
    }

    private static bool Prefix(BuffModel __instance, ref int __result, ref int lostTurn)
    {
        try
        {
            if (!BoostDot.WantTurn(__instance)) return true;
        }
        catch { return true; }
        lostTurn = 0;
        __result = 0;
        return false;
    }
}

[HarmonyPatch(typeof(BuffModel), "LoseAllTurn",
    new Type[] { typeof(BattleUnitModel), typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_BuffLoseAllTurn
{
    private static bool Prefix(BuffModel __instance)
    {
        try { return !BoostDot.WantTurn(__instance); }
        catch { return true; }
    }
}

[HarmonyPatch]
internal static class Patch_BuffUseTurn
{
    private static System.Reflection.MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(BuffModel), "UseTurn",
            new Type[] { typeof(BattleUnitModel), typeof(BATTLE_EVENT_TIMING), typeof(int).MakeByRefType(), typeof(int) });
    }

    private static bool Prefix(BuffModel __instance, ref int usedTurn)
    {
        try
        {
            if (!BoostDot.WantTurn(__instance)) return true;
        }
        catch { return true; }
        usedTurn = 0;
        return false;
    }
}

[HarmonyPatch]
internal static class Patch_BuffUseAllTurn
{
    private static System.Reflection.MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(BuffModel), "UseAllTurn",
            new Type[] { typeof(BattleUnitModel), typeof(BATTLE_EVENT_TIMING), typeof(int).MakeByRefType() });
    }

    private static bool Prefix(BuffModel __instance, ref int usedTurn)
    {
        try
        {
            if (!BoostDot.WantTurn(__instance)) return true;
        }
        catch { return true; }
        usedTurn = 0;
        return false;
    }
}

/* ---------------- 层数不消耗：BuffDetail 层（按关键字批量操作） ---------------- */

[HarmonyPatch(typeof(BuffDetail), "LoseBuffTurn",
    new Type[] { typeof(BattleUnitModel), typeof(BUFF_UNIQUE_KEYWORD), typeof(int), typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_DetailLoseBuffTurn
{
    private static bool Prefix(BattleUnitModel unit, BUFF_UNIQUE_KEYWORD keyword)
    {
        try { return !BoostDot.WantTurn(unit, keyword); }
        catch { return true; }
    }
}

[HarmonyPatch(typeof(BuffDetail), "LoseBuffAllTurn",
    new Type[] { typeof(BattleUnitModel), typeof(BUFF_UNIQUE_KEYWORD), typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_DetailLoseBuffAllTurn
{
    private static bool Prefix(BattleUnitModel unit, BUFF_UNIQUE_KEYWORD keyword)
    {
        try { return !BoostDot.WantTurn(unit, keyword); }
        catch { return true; }
    }
}

[HarmonyPatch(typeof(BuffDetail), "UseBuffTurn",
    new Type[] { typeof(BattleUnitModel), typeof(BUFF_UNIQUE_KEYWORD), typeof(int), typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_DetailUseBuffTurn
{
    private static bool Prefix(BattleUnitModel unit, BUFF_UNIQUE_KEYWORD keyword)
    {
        try { return !BoostDot.WantTurn(unit, keyword); }
        catch { return true; }
    }
}

[HarmonyPatch]
internal static class Patch_DetailUseBuffTurnOut
{
    private static System.Reflection.MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(BuffDetail), "UseBuffTurn",
            new Type[] { typeof(BattleUnitModel), typeof(BUFF_UNIQUE_KEYWORD), typeof(int), typeof(BATTLE_EVENT_TIMING), typeof(int).MakeByRefType() });
    }

    private static bool Prefix(BattleUnitModel unit, BUFF_UNIQUE_KEYWORD keyword, ref int usedTurn)
    {
        try
        {
            if (!BoostDot.WantTurn(unit, keyword)) return true;
        }
        catch { return true; }
        usedTurn = 0;
        return false;
    }
}

[HarmonyPatch]
internal static class Patch_DetailUseBuffAllTurn
{
    private static System.Reflection.MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(BuffDetail), "UseBuffAllTurn",
            new Type[] { typeof(BattleUnitModel), typeof(BUFF_UNIQUE_KEYWORD), typeof(BATTLE_EVENT_TIMING), typeof(int).MakeByRefType() });
    }

    private static bool Prefix(BattleUnitModel unit, BUFF_UNIQUE_KEYWORD keyword, ref int usedTurn)
    {
        try
        {
            if (!BoostDot.WantTurn(unit, keyword)) return true;
        }
        catch { return true; }
        usedTurn = 0;
        return false;
    }
}
