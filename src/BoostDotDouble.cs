using System;
using HarmonyLib;

namespace MirrorBoost;

/// <summary>
/// dot 施加翻倍（强化配置 → dot 施加翻倍，配置项 dot.double=1）：
/// 我方单位给敌方施加 dot（燃烧 38 / 出血 39 / 震颤 40 / 破裂 41 / 沉沦 42）时，本次施加的层数 ×2。
///
/// 收口在真正落层数的两个入口上：
///   BattleUnitModel.AddBuff_Giver      —— 技能 / 人格 / 带施加者来源的施加（giver 非空）
///   BattleUnitModel.AddBuff_NonGiver   —— 无施加者来源的施加，靠 actionOrNull 判施加方
/// 只改 stack 入参，上限 clamp、溢出、回合数全交给游戏自己算，不去碰 buff 表结构。
/// </summary>
[HarmonyPatch]
internal static class Patch_DotGiveDoubleGiver
{
    private static System.Reflection.MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(BattleUnitModel), "AddBuff_Giver", new Type[]
        {
            typeof(BUFF_UNIQUE_KEYWORD), typeof(int), typeof(BattleUnitModel), typeof(BATTLE_EVENT_TIMING),
            typeof(int), typeof(int), typeof(ABILITY_SOURCE_TYPE), typeof(BattleActionModel),
            typeof(int).MakeByRefType(), typeof(int).MakeByRefType(), typeof(int).MakeByRefType(), typeof(int).MakeByRefType(),
            typeof(bool), typeof(bool)
        });
    }

    private static void Prefix(BattleUnitModel __instance, BUFF_UNIQUE_KEYWORD newKeyword, ref int stack, BattleUnitModel giver)
    {
        try
        {
            if (stack <= 0) return;
            if (!BoostConfig.DotDoubleEnabled) return;
            if (BoostDot.KindOf((int)newKeyword) != BoostKind.Dot) return;
            if (__instance == null || giver == null) return;

            /* 只认「我方给敌方」，同阵营之间不加倍 */
            int giverSide = (int)giver.Faction;
            int targetSide = (int)__instance.Faction;
            if (giverSide == targetSide) return;
            /* 我方阵营号 = 挑战模式翻转后的 0 */
            if (BoostConfig.FlipFaction(giverSide) != 0) return;

            int before = stack;
            stack = stack * 2;
            Diag.Log("dot.double", $"kw={newKeyword}({BoostDot.KeywordName((int)newKeyword)}) 来源uid={BoostUtil.UnitIdOf(giver)} 目标uid={BoostUtil.UnitIdOf(__instance)} 层数 {before}->{stack} 回合={BoostRound.Round}");
        }
        catch { }
    }
}

[HarmonyPatch]
internal static class Patch_DotGiveDoubleNonGiver
{
    private static System.Reflection.MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(BattleUnitModel), "AddBuff_NonGiver", new Type[]
        {
            typeof(BUFF_UNIQUE_KEYWORD), typeof(int), typeof(int), typeof(int), typeof(ABILITY_SOURCE_TYPE),
            typeof(BATTLE_EVENT_TIMING), typeof(BattleActionModel),
            typeof(int).MakeByRefType(), typeof(int).MakeByRefType(), typeof(int).MakeByRefType(), typeof(int).MakeByRefType()
        });
    }

    private static void Prefix(BattleUnitModel __instance, BUFF_UNIQUE_KEYWORD newKeyword, ref int stack, BattleActionModel actionOrNull)
    {
        try
        {
            if (stack <= 0) return;
            /* 没有行动来源的一律不动（常驻 buff 补层走的就是这条路，不该被翻倍） */
            if (actionOrNull == null) return;
            if (!BoostConfig.DotDoubleEnabled) return;
            if (BoostDot.KindOf((int)newKeyword) != BoostKind.Dot) return;
            if (__instance == null) return;

            var f = BoostUtil.FactionOf(actionOrNull);
            if (!f.HasValue) return;
            int giverSide = BoostConfig.FlipFaction(f.Value);
            if (giverSide != 0) return;
            if ((int)__instance.Faction == giverSide) return;

            int before = stack;
            stack = stack * 2;
            Diag.Log("dot.double", $"kw={newKeyword}({BoostDot.KeywordName((int)newKeyword)}) 来源uid={BoostUtil.UnitIdOf(actionOrNull)} 目标uid={BoostUtil.UnitIdOf(__instance)} 层数 {before}->{stack} 回合={BoostRound.Round}");
        }
        catch { }
    }
}
