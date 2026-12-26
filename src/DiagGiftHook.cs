using System;
using HarmonyLib;

namespace MirrorBoost;

/// <summary>
/// 只读诊断：饰品能力「命中成功」回调（DungeonAbility.OnSucceedAttack）到底有没有被游戏调到。
///
/// 用来区分两种完全不同的病因：
///   1) 能力根本没挂上（或游戏造了个基类空壳）—— 日志里一条都不出现；
///   2) 能力挂上了、回调也来了，但目标/条件不满足 —— 日志里有记录，能直接看到目标是谁、能力是哪个类。
/// 例如 #9314「请遵从管制」的「打击技能命中时对目标施加 1 层 DefenseDown」就走这个回调。
///
/// 只读不改：Prefix 只记日志，不跳过原方法、不改参数、不动返回值。
/// </summary>
[HarmonyPatch(typeof(DungeonAbility), "OnSucceedAttack")]
internal static class Patch_DiagGiftOnSucceedAttack
{
    private const string Tag = "gift.hook";

    private static int _hit;

    private static void Prefix(DungeonAbility __instance, object[] __args, System.Reflection.MethodBase __originalMethod)
    {
        try
        {
            int n = System.Threading.Interlocked.Increment(ref _hit);
            if (n > 60) return;

            string cls = RealClassName(__instance);

            string tgt = "?";
            string atk = "?";
            try
            {
                if (__args != null)
                {
                    if (__args.Length > 0 && __args[0] is BattleActionModel act && act != null)
                    {
                        try { atk = BoostUtil.Describe(act) + "「" + BoostUtil.NameOf(act.Model) + "」"; } catch { atk = "?"; }
                    }
                    if (__args.Length > 1 && __args[1] is BattleUnitModel t && t != null)
                        tgt = BoostUtil.NameOf(t);
                }
            }
            catch { }

            string decl = "";
            try { decl = __originalMethod != null && __originalMethod.DeclaringType != null ? __originalMethod.DeclaringType.Name : ""; }
            catch { }

            Diag.Log(Tag, $"OnSucceedAttack #{n} 能力类={cls} 攻击者={atk} 目标={tgt} 声明类={decl}");
        }
        catch { }
    }

    private static string RealClassName(DungeonAbility ab)
    {
        try
        {
            IntPtr klass = ab.ObjectClass;
            if (klass != IntPtr.Zero)
            {
                string n = Il2CppInterop.Runtime.IL2CPP.il2cpp_class_get_name_(klass);
                if (!string.IsNullOrEmpty(n)) return n;
            }
        }
        catch { }
        try { return ab.GetType().Name; } catch { return "?"; }
    }
}
