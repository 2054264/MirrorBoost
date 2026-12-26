using System;
using HarmonyLib;

namespace MirrorBoost;

/// <summary>
/// 「枷锁」饰品（9754 / 19754 / 29754）兜底：
/// 原生效果是「关卡开始时全体友方体力上限 +(当前阶层 × 2/3/5)%，上限 20/30/50%」，
/// 三个实现类都只暴露 GetMaxHpMultiplier(UnitModel) 一个入口，倍率 = 阶层 × 每层系数，封顶 limit。
/// 连战（GauntletRunner 直发）与普通战斗没有镜牢楼层上下文，阶层取不到 → 倍率恒 0，饰品等于白带。
/// 这里在原生返回「吃不到任何层数」（≤0）时补成满值，镜牢内照旧按楼层算。
/// </summary>
internal static class GiftFloorFix
{
    internal const string Tag = "gift.floor";

    /// <summary>总开关：false 时完全不干预，走原生楼层逻辑</summary>
    internal static bool Enabled = true;

    internal static float Apply(float native, float limit, string gift)
    {
        if (!Enabled) return native;
        bool fallback = native <= 0.0001f;
        float result = fallback ? limit : native;
        Diag.LogHit(Tag, fallback, () => $"{gift} 原生={native:P1} 满值={limit:P1} → {result:P1}", 12);
        return result;
    }
}

/// <summary>枷锁（T1）：每层 2%，上限 20%</summary>
[HarmonyPatch(typeof(EGOGiftAbility_9754), "GetMaxHpMultiplier", new Type[] { typeof(UnitModel) })]
internal static class Patch_Floor_9754
{
    private const float FallbackLimit = 0.2f;

    private static void Postfix(EGOGiftAbility_9754 __instance, ref float __result)
    {
        try
        {
            float limit = FallbackLimit;
            try { limit = __instance._MAX_HP_MUL_LIMIT; } catch { }
            __result = GiftFloorFix.Apply(__result, limit, "#9754");
        }
        catch (Exception ex)
        {
            Diag.Log("gift.floor.err", "#9754 " + ex.GetType().Name + ":" + ex.Message);
            if (__result <= 0.0001f) __result = FallbackLimit;
        }
    }
}

/// <summary>枷锁+（T2）：每层 3%，上限 30%</summary>
[HarmonyPatch(typeof(EGOGiftAbility_19754), "GetMaxHpMultiplier", new Type[] { typeof(UnitModel) })]
internal static class Patch_Floor_19754
{
    private const float FallbackLimit = 0.3f;

    private static void Postfix(EGOGiftAbility_19754 __instance, ref float __result)
    {
        try
        {
            float limit = FallbackLimit;
            try { limit = __instance._MAX_HP_MUL_LIMIT; } catch { }
            __result = GiftFloorFix.Apply(__result, limit, "#19754");
        }
        catch (Exception ex)
        {
            Diag.Log("gift.floor.err", "#19754 " + ex.GetType().Name + ":" + ex.Message);
            if (__result <= 0.0001f) __result = FallbackLimit;
        }
    }
}

/// <summary>枷锁++（T3）：每层 5%，上限 50%</summary>
[HarmonyPatch(typeof(EGOGiftAbility_29754), "GetMaxHpMultiplier", new Type[] { typeof(UnitModel) })]
internal static class Patch_Floor_29754
{
    private const float FallbackLimit = 0.5f;

    private static void Postfix(EGOGiftAbility_29754 __instance, ref float __result)
    {
        try
        {
            float limit = FallbackLimit;
            try { limit = __instance._MAX_HP_MUL_LIMIT; } catch { }
            __result = GiftFloorFix.Apply(__result, limit, "#29754");
        }
        catch (Exception ex)
        {
            Diag.Log("gift.floor.err", "#29754 " + ex.GetType().Name + ":" + ex.Message);
            if (__result <= 0.0001f) __result = FallbackLimit;
        }
    }
}
