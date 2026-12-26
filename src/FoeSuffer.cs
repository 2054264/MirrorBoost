using System;
using System.Collections.Generic;
using HarmonyLib;

namespace MirrorBoost;

/// <summary>
/// 敌方「苦难」：把镜牢苦难那套维度搬到本作，直接作用在敌方单位身上。
///   suffer.on=1          总开关（热键关闭时一并失效）
///   suffer.atk=N         敌方攻击等级 +N
///   suffer.def=N         敌方防御等级 +N
///   suffer.clash=N       敌方拼点威力 +N
///   suffer.final=N       敌方最终威力 +N
///   suffer.taken=125     我方受到敌方伤害的百分比（100=不变，125=+25%）【面板已隐藏，仅兼容旧配置】
///   suffer.dr=80         敌方受到我方伤害的百分比（100=不变，80=敌方受到的伤害降到 80%，即减伤 20%）
///   suffer.foe.hp=125    普通敌 体力上限百分比（100=不变，125=+25%）
///   suffer.boss.hp=125   BOSS    体力上限百分比
///   suffer.foe.dmg=120   普通敌 技能造成伤害百分比（120=+20%）
///   suffer.boss.dmg=120  BOSS    技能造成伤害百分比
///
/// 体力上限在 OnRoundStart_Model_Before 统一刷一次（幂等，改配置下一回合生效）；
/// 伤害系数（敌方伤害 / 受到伤害）在 Patch_ChangeTakeDamage 里与「对面伤害弱化」的保留率相乘，顺序无关；
/// 等级与威力四项走 LimtoEnemyScaling 的静态加成 getter（见文件末尾的 patch），只在战斗内生效。
/// </summary>
internal static class FoeSuffer
{
    private const int MaxHpCap = 1000000000;

    /* ── 战斗内门闸 ────────────────────────────────────
       等级/威力是全局静态加成，必须在「有战斗」时才算数：
       战斗开始（回合开始 / 单位入场）打点，关卡结束关门，另有 180 秒兜底，
       保证退出战斗后既不生效也不残留。 */
    private const int LiveWindowMs = 180000;

    private static volatile bool _inBattle;
    private static int _lastTouchTick;

    /// <summary>战斗内打点：回合开始、单位入场时调用</summary>
    internal static void TouchBattle()
    {
        _lastTouchTick = Environment.TickCount;
        _inBattle = true;
    }

    /// <summary>关卡结束：立刻关门，静态加成随之失效</summary>
    internal static void LeaveBattle()
    {
        _inBattle = false;
    }

    /// <summary>当前是否处于战斗内（带 180 秒兜底，避免异常退出残留）</summary>
    internal static bool BattleLive
    {
        get
        {
            if (!_inBattle) return false;
            int dt = unchecked(Environment.TickCount - _lastTouchTick);
            return dt >= 0 && dt < LiveWindowMs;
        }
    }

    /* ── 等级/威力缓存 ────────────────────────────────
       这四个 getter 会被游戏的每次伤害/拼点计算反复调用，
       配置值每 500ms 从 BoostConfig 刷一次缓存，热路径只读 int。 */
    private static int _atk, _def, _clash, _final;
    private static int _takenPct = 100;
    private static int _drPct = 100;
    private static bool _scalingOn;
    private static int _refreshedTick = Environment.TickCount - 1000;

    private static void RefreshScaling()
    {
        int a = 0, d = 0, c = 0, f = 0, t = 100, dr = 100;
        bool on = false;
        try
        {
            on = BoostConfig.SufferOn;
            if (on)
            {
                a = BoostConfig.SufferLevelOf(0);
                d = BoostConfig.SufferLevelOf(1);
                c = BoostConfig.SufferLevelOf(2);
                f = BoostConfig.SufferLevelOf(3);
                t = BoostConfig.SufferTakenPct;
                dr = BoostConfig.SufferDrPct;
            }
        }
        catch
        {
            on = false;
            a = d = c = f = 0;
            t = 100;
            dr = 100;
        }
        _atk = a; _def = d; _clash = c; _final = f; _takenPct = t; _drPct = dr;
        _scalingOn = on && (a != 0 || d != 0 || c != 0 || f != 0 || t != 100);
    }

    private static void RefreshIfDue()
    {
        int now = Environment.TickCount;
        int dt = unchecked(now - _refreshedTick);
        if (dt >= 0 && dt < 500) return;
        _refreshedTick = now;
        RefreshScaling();
    }

    /// <summary>苦难等级/威力：0=攻击等级 1=防御等级 2=拼点威力 3=最终威力；只在战斗内返回非 0</summary>
    internal static int ScalingAdd(int which)
    {
        try
        {
            if (!BattleLive) return 0;
            RefreshIfDue();
            if (!_scalingOn) return 0;
            switch (which)
            {
                case 0: return _atk;
                case 1: return _def;
                case 2: return _clash;
                case 3: return _final;
                default: return 0;
            }
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>苦难·受到伤害百分比（100=不变）；只在战斗内生效</summary>
    internal static int TakenPct
    {
        get
        {
            try
            {
                if (!BattleLive) return 100;
                RefreshIfDue();
                if (!_scalingOn) return 100;
                return _takenPct;
            }
            catch
            {
                return 100;
            }
        }
    }

    /// <summary>苦难·敌方减伤百分比（100=不变，80=敌方受到的伤害降到 80%）；只在战斗内生效</summary>
    internal static int DrPct
    {
        get
        {
            try
            {
                if (!BattleLive) return 100;
                RefreshIfDue();
                return _drPct;
            }
            catch
            {
                return 100;
            }
        }
    }

    /// <summary>苦难是否在本次战斗中改动了等级/威力（供 IsActive 兜底）</summary>
    internal static bool ScalingLive
    {
        get
        {
            try
            {
                if (!BattleLive) return false;
                RefreshIfDue();
                return _scalingOn;
            }
            catch
            {
                return false;
            }
        }
    }

    private static readonly object Gate = new object();

    /// <summary>单位首次被强化时的原始体力上限（基准，避免每回合叠乘）</summary>
    private static readonly Dictionary<int, int> BaseHp = new Dictionary<int, int>();

    /// <summary>上一次由本模块写入的体力上限（用于判断当前值是否被外部改过）</summary>
    private static readonly Dictionary<int, int> AppliedHp = new Dictionary<int, int>();

    /// <summary>档位：命中 BOSS 白名单的走 BOSS 档，其余按普通敌方</summary>
    internal static int TierOf(BattleUnitModel unit, string name)
    {
        try
        {
            if (BoostDot.IsBoss(unit) && BoostConfig.BossAllowed(name)) return BoostConfig.TierBoss;
        }
        catch { }
        return BoostConfig.TierFoe;
    }

    /// <summary>敌方技能伤害倍数：1 = 不干预；返回 0.01 精度用整数百分比表达</summary>
    internal static int DamagePct(BattleUnitModel attacker)
    {
        try
        {
            if (attacker == null) return 100;
            if (!BoostConfig.SufferOn) return 100;
            if ((int)attacker.Faction == 0) return 100;
            string name = BoostUtil.NameOf(attacker);
            if (!BoostConfig.FoeAllowed(name)) return 100;
            int tier = TierOf(attacker, name);
            int pct = BoostConfig.SufferDmgOf(tier);
            if (pct <= 100) return 100;
            return pct;
        }
        catch
        {
            return 100;
        }
    }

    /// <summary>回合开始刷一遍敌方体力上限</summary>
    internal static void Apply(BattleObjectManager manager)
    {
        if (manager == null) return;
        /* 进战斗：开门 + 立刻把苦难等级/威力缓存刷一遍，不等到下一次 500ms 节拍 */
        TouchBattle();
        RefreshScaling();
        _refreshedTick = Environment.TickCount;
        if (!BoostConfig.SufferOn) return;
        int done = 0;
        try
        {
            var list = manager.GetAliveList(false, (UNIT_FACTION)1);
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                BattleUnitModel unit = list[i];
                if (unit == null) continue;

                string name = BoostUtil.NameOf(unit);
                if (!BoostConfig.FoeAllowed(name)) continue;

                int tier = TierOf(unit, name);
                int pct = BoostConfig.SufferHpOf(tier);
                if (pct <= 100) continue;

                var ud = unit.UnitDataModel;
                if (ud == null) continue;

                int uid = BoostUtil.UnitIdOf(unit);
                if (uid <= 0) continue;

                int cur = ud._maxHp;
                if (cur <= 0 || cur >= MaxHpCap) continue;

                int baseHp = 0;
                int applied = 0;
                bool known;
                lock (Gate)
                {
                    known = BaseHp.TryGetValue(uid, out baseHp) & AppliedHp.TryGetValue(uid, out applied);
                }
                /* 当前值和上次写入的不一样 → 说明被外部改过（换波次、游戏自己成长），以当前值为新基准 */
                if (!known || cur != applied) baseHp = cur;

                long want = (long)baseHp * pct / 100L;
                if (want <= 0) continue;
                if (want > MaxHpCap) want = MaxHpCap;

                if (cur == (int)want)
                {
                    lock (Gate) { BaseHp[uid] = baseHp; AppliedHp[uid] = (int)want; }
                    continue;
                }

                int hpBefore = -1;
                try { hpBefore = unit.Hp; } catch { }

                ud._maxHp = (int)want;
                try
                {
                    var state = unit._state;
                    if (state != null)
                    {
                        state.SetMaxHp(unit.MaxHp);
                        int maxAfter = unit.MaxHp;
                        if (hpBefore > 0)
                        {
                            long hp = (long)hpBefore * want / Math.Max(1L, (long)cur);
                            if (hp > maxAfter) hp = maxAfter;
                            if (hp > 0) state.SetHp((int)hp);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Diag.Log("suffer.hp.err", ex.GetType().Name + ":" + ex.Message);
                }

                lock (Gate) { BaseHp[uid] = baseHp; AppliedHp[uid] = (int)want; }

                if (done == 0)
                    Diag.Log("suffer.hp", $"uid={uid} boss={tier == BoostConfig.TierBoss} 上限 {cur}->{want} (基准{baseHp} {pct}%)");
                done++;
            }
            if (done > 0)
                Plugin.Logger?.LogInfo($"[MirrorBoost] 苦难：体力上限已强化 单位数={done} 回合={BoostRound.Round}");
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning("[MirrorBoost] 苦难：体力上限强化失败 " + ex.Message);
        }
    }
}

/* ---------------- 苦难·等级 / 威力（静态加成） ----------------
   LimtoEnemyScaling 的四个静态加成是全局量，游戏在算敌方攻击等级、防御等级、
   拼点威力、最终威力时都会读它们。这里在 getter 上叠加配置值：
     · 只在战斗内叠加（FoeSuffer.BattleLive：回合开始/单位入场打点，关卡结束关门）
     · 非战斗状态、未开苦难、该项为 0 时一律原样返回，不残留
   四个维度：0=攻击等级 1=防御等级 2=拼点威力 3=最终威力 */

[HarmonyPatch(typeof(Limtochess.LimtoEnemyScaling), "get_EnemyAttackLevelBonus")]
internal static class Patch_SufferAttackLevel
{
    private static void Postfix(ref int __result)
    {
        try
        {
            int add = FoeSuffer.ScalingAdd(0);
            if (add != 0) __result += add;
        }
        catch { }
    }
}

[HarmonyPatch(typeof(Limtochess.LimtoEnemyScaling), "get_EnemyDefenseLevelBonus")]
internal static class Patch_SufferDefenseLevel
{
    private static void Postfix(ref int __result)
    {
        try
        {
            int add = FoeSuffer.ScalingAdd(1);
            if (add != 0) __result += add;
        }
        catch { }
    }
}

[HarmonyPatch(typeof(Limtochess.LimtoEnemyScaling), "get_EnemyClashPowerBonus")]
internal static class Patch_SufferClashPower
{
    private static void Postfix(ref int __result)
    {
        try
        {
            int add = FoeSuffer.ScalingAdd(2);
            if (add != 0) __result += add;
        }
        catch { }
    }
}

[HarmonyPatch(typeof(Limtochess.LimtoEnemyScaling), "get_EnemyFinalPowerBonus")]
internal static class Patch_SufferFinalPower
{
    private static void Postfix(ref int __result)
    {
        try
        {
            int add = FoeSuffer.ScalingAdd(3);
            if (add != 0) __result += add;
        }
        catch { }
    }
}

/// <summary>
/// IsActive 兜底：原版这套加成只在「苦难窗口」开着时才算数。
/// 我们改了 getter 但没开原版窗口时，把 IsActive 一起点亮，保证读到的是叠加后的值；
/// 只在本模块确实有等级/威力配置且在战斗内时点亮，其余情况完全不动。
/// </summary>
[HarmonyPatch(typeof(Limtochess.LimtoEnemyScaling), "get_IsActive")]
internal static class Patch_SufferScalingActive
{
    private static void Postfix(ref bool __result)
    {
        try
        {
            if (__result) return;
            if (FoeSuffer.ScalingLive) __result = true;
        }
        catch { }
    }
}
