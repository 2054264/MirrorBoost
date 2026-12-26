using System;
using System.Collections.Generic;
using HarmonyLib;

namespace MirrorBoost;

/* ---------------- 回合与倍率状态 ---------------- */

/// <summary>
/// 统一倍率：所有效果都是「每回合 ×2」累积。
/// 第 1 回合 ×2、第 2 回合 ×4、第 3 回合 ×8 …… 即倍率 = 2^回合数。
/// 战斗开始时归零（倍率 1，未生效），每回合开始前 +1。
/// </summary>
internal static class BoostRound
{
    private const int MaxExponent = 20;   // 2^20 ≈ 104 万倍，防 int 溢出
    private const int MaxAdder = 100000000; // 加值上限，避免游戏内后续运算溢出

    private static int _round;
    private static IntPtr _battlePtr = IntPtr.Zero;
    private static bool _needsReset = true;
    private static DateTime _lastRoundAt = DateTime.MinValue;
    private const double StaleBattleSeconds = 120d;

    internal static int Round => _round;

    /// <summary>
    /// 判定是否换了一场战斗：
    /// 1) 战斗对象实例指针变化；2) 距上次回合开始超过 120 秒（结算/换场/挂机后重进）。
    /// 注意 OnBattleStart_Model / OnBattleEnd_Model 是回合级事件，每回合成对触发，不能用作边界。
    /// </summary>
    internal static void TouchBattle(IntPtr ptr)
    {
        if (ptr == IntPtr.Zero) return;
        bool changed = ptr != _battlePtr;
        bool stale = _lastRoundAt != DateTime.MinValue
                     && (DateTime.UtcNow - _lastRoundAt).TotalSeconds > StaleBattleSeconds;
        if (changed || stale)
        {
            _battlePtr = ptr;
            _needsReset = true;
        }
    }

    internal static void MarkRoundStart()
    {
        _lastRoundAt = DateTime.UtcNow;
    }

    internal static void EnsureBattle()
    {
        if (_needsReset)
        {
            _round = 0;
            _needsReset = false;
        }
    }

    internal static void BeginBattle()
    {
        _round = 0;
        _needsReset = false;
    }

    internal static void MarkBattleEnded()
    {
        _needsReset = true;
    }

    internal static void NextRound()
    {
        if (_round < MaxExponent) _round++;
    }

    /// <summary>当前倍率：2^round</summary>
    internal static long Multiply => 1L << _round;

    /// <summary>把基数按当前倍率放大后返回加值（倍率 1 时返回 0）</summary>
    internal static int Adder(int baseValue)
    {
        if (_round <= 0 || baseValue == 0) return 0;
        long add = (long)baseValue * (Multiply - 1L);
        if (add > MaxAdder) add = MaxAdder;
        else if (add < -MaxAdder) add = -MaxAdder;
        return (int)add;
    }
}

/// <summary>诊断日志：每个 tag 最多输出若干条，用于确认补丁是否真的被调用。</summary>
internal static class Diag
{
    private const int MaxPerTag = 200;
    private static readonly object Gate = new object();
    private static readonly Dictionary<string, int> Counts = new Dictionary<string, int>(StringComparer.Ordinal);
    private static readonly Dictionary<string, int> Hits = new Dictionary<string, int>(StringComparer.Ordinal);

    internal static void Log(string tag, string msg) => LogCore(tag, MaxPerTag, msg);

    /// <summary>采样日志：仅当 hit 为真时输出，每 tag 最多 maxPerTag 条；未命中只累计，每 200 次调用打一条汇总。</summary>
    internal static void LogHit(string tag, bool hit, Func<string> msg, int maxPerTag = 20)
    {
        int total, logged;
        bool allow = false, summary = false;
        lock (Gate)
        {
            Hits.TryGetValue(tag, out total);
            total += 1;
            Hits[tag] = total;
            Counts.TryGetValue(tag, out logged);
            if (hit && logged < maxPerTag)
            {
                logged += 1;
                Counts[tag] = logged;
                allow = true;
            }
            else if (!hit && total % 200 == 0)
            {
                summary = true;
            }
        }
        if (allow)
        {
            string text;
            try { text = msg(); } catch { text = "<msg-error>"; }
            Plugin.Logger?.LogInfo($"[MirrorBoost][{tag}] {DateTime.Now:HH:mm:ss.fff} {text}");
        }
        else if (summary)
        {
            Plugin.Logger?.LogInfo($"[MirrorBoost][{tag}.skip] {DateTime.Now:HH:mm:ss.fff} 累计 {total} 次调用，命中 {CountOf(tag)} 次（明细仅记前 {maxPerTag} 条）");
        }
    }

    private static int CountOf(string tag)
    {
        lock (Gate) { Counts.TryGetValue(tag, out int n); return n; }
    }

    private static void LogCore(string tag, int maxPerTag, string msg)
    {
        bool allow;
        lock (Gate)
        {
            Counts.TryGetValue(tag, out int n);
            allow = n < maxPerTag;
            if (allow) Counts[tag] = n + 1;
        }
        if (allow) Plugin.Logger?.LogInfo($"[MirrorBoost][{tag}] {DateTime.Now:HH:mm:ss.fff} {msg}");
    }
}

internal static class BoostUtil
{
    /// <summary>取行动所属单位的阵营（0=玩家方 1=敌方），失败返回 null</summary>
    internal static int? FactionOf(BattleActionModel action)
    {
        try
        {
            if (action == null) return null;
            var unit = action.Model;
            if (unit == null) return null;
            return (int)unit.Faction;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>取战斗单位的 unitID（UnitStaticData.id），失败返回 -1</summary>
    internal static int UnitIdOf(BattleUnitModel unit)
    {
        try
        {
            if (unit == null) return -1;
            var ud = unit.UnitDataModel;
            if (ud == null) return -1;
            var info = ud._classInfo;
            if (info == null) return -1;
            return info.id;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>取行动所属单位的 unitID，失败返回 -1</summary>
    internal static int UnitIdOf(BattleActionModel action)
    {
        try
        {
            if (action == null) return -1;
            return UnitIdOf(action.Model);
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>带来源说明的阵营判定，便于诊断</summary>
    internal static string Describe(BattleActionModel action)
    {
        try
        {
            if (action == null) return "action=null";
            var unit = action.Model;
            if (unit == null) return "unit=null";
            return $"faction={(int)unit.Faction} uid={UnitIdOf(unit)}";
        }
        catch (Exception ex)
        {
            return "err:" + ex.GetType().Name;
        }
    }

    internal static bool Match(BattleActionModel action, string effect)
    {
        var f = FactionOf(action);
        if (!f.HasValue) return false;
        // 挑战模式：效果作用到反方向阵营，白名单也跟着反（我方单位的倍率改查敌方名单）
        int ef = BoostConfig.FlipFaction(f.Value);
        if (!BoostConfig.Has(ef, effect)) return false;
        // 生效单位白名单：按效果类别分开查（生命/基础威力/硬币威力各自独立，其余算 buff 类）
        var name = NameOf(action.Model);
        if (!BoostConfig.AllowedFor(ef, name, ScopeOfEffect(effect))) return false;
        return true;
    }

    /// <summary>效果名 → 范围类别，对应配置里的 scope.&lt;kind&gt;.&lt;persons|foes&gt;</summary>
    internal static string ScopeOfEffect(string effect)
    {
        if (effect == BoostConfig.EffectCoin) return BoostConfig.ScopeCoin;
        if (effect == BoostConfig.EffectPower) return BoostConfig.ScopePower;
        if (effect == BoostConfig.EffectHp) return BoostConfig.ScopeHp;
        return BoostConfig.ScopeBuff;
    }

    /// <summary>单位是否命中「buff 类」生效范围（上限/不消耗/常驻 buff/被动）</summary>
    internal static bool PersonPass(BattleUnitModel unit, int faction)
    {
        return BoostConfig.AllowedFor(faction, NameOf(unit), BoostConfig.ScopeBuff);
    }

    /// <summary>单位是否命中「最大生命」生效范围</summary>
    internal static bool PersonPassHp(BattleUnitModel unit, int faction)
    {
        return BoostConfig.AllowedFor(faction, NameOf(unit), BoostConfig.ScopeHp);
    }

    /// <summary>单位显示名，取不到时回退 unitId</summary>
    internal static string NameOf(BattleUnitModel unit)
    {
        try
        {
            if (unit == null) return "";
            string n = unit.GetName();
            return string.IsNullOrEmpty(n) ? "" : n;
        }
        catch
        {
            return "";
        }
    }
}

/* ---------------- 硬币威力：每回合 ×2 ---------------- */

[HarmonyPatch(typeof(SkillModel), "GetCoinScaleAdder",
    new Type[] { typeof(BattleActionModel), typeof(CoinModel), typeof(BattleActionModel) })]
internal static class Patch_CoinScaleAdder
{
    private static void Postfix(SkillModel __instance, BattleActionModel action, ref int __result)
    {
        try
        {
            if (__instance == null) return;
            int baseScale = 0;
            int add = 0;
            bool match = false;
            try
            {
                baseScale = __instance.GetCoinScale();
                match = BoostUtil.Match(action, BoostConfig.EffectCoin);
                if (match) add = BoostRound.Adder(baseScale);
            }
            catch (Exception ex)
            {
                Diag.Log("coin.live.err", ex.GetType().Name + ":" + ex.Message);
                return;
            }
            int before = __result;
            if (add != 0) __result += add;
            int after = __result;
            Diag.LogHit("coin.live", add != 0, () =>
                $"{BoostUtil.Describe(action)} match={match} round={BoostRound.Round} base={baseScale} add={add} {before}->{after}");
        }
        catch { }
    }
}

[HarmonyPatch(typeof(SkillModel), "GetExpectedCoinScaleAdder",
    new Type[]
    {
        typeof(BattleActionModel), typeof(CoinModel), typeof(COIN_ROLL_TYPE), typeof(SinActionModel)
    })]
internal static class Patch_ExpectedCoinScaleAdder
{
    private static void Postfix(SkillModel __instance, BattleActionModel action, ref int __result)
    {
        try
        {
            if (__instance == null) return;
            int baseScale = 0;
            int add = 0;
            bool match = false;
            try
            {
                baseScale = __instance.GetCoinScale();
                match = BoostUtil.Match(action, BoostConfig.EffectCoin);
                if (match) add = BoostRound.Adder(baseScale);
            }
            catch (Exception ex)
            {
                Diag.Log("coin.expect.err", ex.GetType().Name + ":" + ex.Message);
                return;
            }
            int before = __result;
            if (add != 0) __result += add;
            int after = __result;
            Diag.LogHit("coin.expect", add != 0, () =>
                $"{BoostUtil.Describe(action)} match={match} round={BoostRound.Round} base={baseScale} add={add} {before}->{after}");
        }
        catch { }
    }
}

/* ---------------- 基础威力：每回合 ×2 ---------------- */

[HarmonyPatch(typeof(SkillModel), "GetSkillPowerAdder",
    new Type[]
    {
        typeof(BattleActionModel), typeof(COIN_ROLL_TYPE),
        typeof(Il2CppSystem.Collections.Generic.List<CoinModel>)
    })]
internal static class Patch_SkillPowerAdder
{
    private static void Postfix(SkillModel __instance, BattleActionModel action, ref int __result)
    {
        try
        {
            if (__instance == null) return;
            int basePower = 0;
            int add = 0;
            bool match = false;
            try
            {
                basePower = __instance.GetSkillDefaultPower();
                match = BoostUtil.Match(action, BoostConfig.EffectPower);
                if (match) add = BoostRound.Adder(basePower);
            }
            catch (Exception ex)
            {
                Diag.Log("power.live.err", ex.GetType().Name + ":" + ex.Message);
                return;
            }
            int before = __result;
            if (add != 0) __result += add;
            int after = __result;
            Diag.LogHit("power.live", add != 0, () =>
                $"{BoostUtil.Describe(action)} match={match} round={BoostRound.Round} base={basePower} add={add} {before}->{after}");
        }
        catch { }
    }
}

[HarmonyPatch(typeof(SkillModel), "GetExpectedSkillPowerAdder",
    new Type[] { typeof(BattleActionModel), typeof(COIN_ROLL_TYPE), typeof(SinActionModel) })]
internal static class Patch_ExpectedSkillPowerAdder
{
    private static void Postfix(SkillModel __instance, BattleActionModel action, ref int __result)
    {
        try
        {
            if (__instance == null) return;
            int basePower = 0;
            int add = 0;
            bool match = false;
            try
            {
                basePower = __instance.GetSkillDefaultPower();
                match = BoostUtil.Match(action, BoostConfig.EffectPower);
                if (match) add = BoostRound.Adder(basePower);
            }
            catch (Exception ex)
            {
                Diag.Log("power.expect.err", ex.GetType().Name + ":" + ex.Message);
                return;
            }
            int before = __result;
            if (add != 0) __result += add;
            int after = __result;
            // 只在真正加成才记明细（每 tag 上限 20 条），未命中仅累计，避免刷屏
            Diag.LogHit("power.expect", add != 0, () =>
                $"{BoostUtil.Describe(action)} match={match} round={BoostRound.Round} base={basePower} add={add} {before}->{after}");
        }
        catch { }
    }
}

/* ---------------- 血量：每回合 ×2 ---------------- */

internal static class HpApply
{
    private const int MaxHp = 1000000000;

    internal static void ApplyBoth(BattleObjectManager manager)
    {
        if (manager == null) return;
        ApplySide(manager, 0);
        ApplySide(manager, 1);
    }

    private static void ApplySide(BattleObjectManager manager, int faction)
    {
        // 挑战模式：判定阵营与作用对象一起反向（faction 仍是实际被改血量的那一边）
        int ef = BoostConfig.FlipFaction(faction);
        if (!BoostConfig.Has(ef, BoostConfig.EffectHp)) return;
        int done = 0;
        try
        {
            var list = manager.GetAliveList(false, (UNIT_FACTION)faction);
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                BattleUnitModel unit = list[i];
                if (unit == null) continue;
                if (!BoostUtil.PersonPassHp(unit, ef)) continue;

                var ud = unit.UnitDataModel;
                if (ud == null) continue;
                int current = ud._maxHp;
                if (current <= 0 || current >= MaxHp) continue;

                int hpBefore = -1;
                try { hpBefore = unit.Hp; } catch { }

                long target = (long)current * 2L;
                if (target > MaxHp) target = MaxHp;
                ud._maxHp = (int)target;

                // 当前血量按同一比例翻倍：满血 1000、现在 700 → 上限 2000、当前 1400。
                // 走 CharacterState.SetHp 直接改值，不触发治疗事件与回血动画。
                int maxAfter = (int)target;
                try
                {
                    var state = unit._state;
                    if (state != null)
                    {
                        state.SetMaxHp(unit.MaxHp);   // 先抬上限
                        maxAfter = unit.MaxHp;
                        if (hpBefore > 0)
                        {
                            long want = (long)hpBefore * 2L;
                            if (want > maxAfter) want = maxAfter;
                            state.SetHp((int)want);   // 再同步当前血量
                        }
                    }
                }
                catch (Exception ex)
                {
                    Diag.Log("hp.state.err", ex.GetType().Name + ":" + ex.Message);
                }
                if (done == 0)
                {
                    int hpAfter = -1;
                    try { hpAfter = unit.Hp; } catch { }
                    Diag.Log("hp.trace", $"faction={faction} max {current}->{target} hp {hpBefore}->{hpAfter}");
                }
                done++;
            }
            if (done > 0)
                Plugin.Logger?.LogInfo($"[MirrorBoost] 血量 ×2 生效 faction={faction} 回合={BoostRound.Round} 单位数={done}");
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning($"[MirrorBoost] 血量 ×2 失败 faction={faction}: {ex.Message}");
        }
    }
}

/// <summary>
/// 关卡开始：在游戏遍历该单位饰品能力表之前，把配置里勾选的饰品能力先注入进去。
/// 这是连战里「开局给」类饰品的唯一有效时机——等战斗开始/回合开始的钩子再挂，等级加成、
/// 开局加 buff 这类一次性结算的东西早就算完了，表现就是勾了不生效。
/// </summary>
[HarmonyPatch(typeof(DungeonAbilityDetail_Battle), "OnStageStart",
    new Type[] { typeof(BattleUnitModel), typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_GiftInjectOnStageStart
{
    private static int _hits;

    private static void Prefix(BattleUnitModel owner)
    {
        try
        {
            var n = System.Threading.Interlocked.Increment(ref _hits);
            if (n <= 12) Diag.Log("gift.direct", $"关卡开始注入 第 {n} 次 单位={BoostUtil.UnitIdOf(owner)}");
            BoostGiftDirect.EnsureOnUnit(owner);
        }
        catch (Exception ex) { Diag.Log("gift.direct", "关卡开始注入异常 " + ex.GetType().Name + ":" + ex.Message); }
    }
}

[HarmonyPatch(typeof(BattleObjectManager), "OnBattleStart_Model",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_OnBattleStartRound
{
    private static int _seen;

    private static void Postfix(BattleObjectManager __instance, BATTLE_EVENT_TIMING __0)
    {
        // 只登记战斗实例，不再无条件清零（清零时机交给 OnRoundStart 前的 EnsureBattle）
        try
        {
            IntPtr ptr = __instance != null ? __instance.Pointer : IntPtr.Zero;
            BoostRound.TouchBattle(ptr);
            BoostDot.RememberManager(__instance);
            Patch_OnRoundStartRound.RememberPlayerPersons(__instance);
            Patch_OnRoundStartRound.RememberEnemies(__instance);
            _seen++;
            Diag.Log("battle.start", $"第 {_seen} 次触发 ptr={(long)ptr} round={BoostRound.Round}");
            /* 兜底入口：EgoGiftManager 自己的 OnBattleStart 万一没被调到，这里再推一次给饰品 */
            if (_seen <= 3)
            {
                try
                {
                    var gm = BoostGift.FindManager();
                    Diag.Log("gift.hit", $"反射取 EgoGiftManager 为空={gm == null}");
                    if (gm != null) BoostGift.Apply(gm, "战斗开始(兜底)");
                }
                catch (Exception ex) { Diag.Log("gift.hit", "取 EgoGiftManager 失败 " + ex.GetType().Name + ":" + ex.Message); }
            }
            /* 连战没有游戏自带 EgoGiftManager：走自建原生 manager，先接单位，再派发「战斗开始」相位 */
            try { BoostGiftDirect.NativeBattleStart(__instance, __0); }
            catch (Exception ex) { Diag.Log("gift.direct", "战斗开始原生注入异常 " + ex.GetType().Name + ":" + ex.Message); }
        }
        catch { }
    }
}

[HarmonyPatch(typeof(BattleObjectManager), "OnBattleEnd_Model",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_OnBattleEndRound
{
    private static void Postfix(BattleObjectManager __instance)
    {
        // 实测 OnBattleEnd_Model / OnBattleStart_Model 是「回合战斗阶段」事件，每回合成对触发，
        // 不能作为整场战斗边界，否则每回合都被清零、倍率永远停在 ×2。这里只记录，不清零。
        try
        {
            IntPtr ptr = __instance != null ? __instance.Pointer : IntPtr.Zero;
            Diag.Log("battle.end", $"ptr={(long)ptr} round={BoostRound.Round}");
        }
        catch { }
    }
}

[HarmonyPatch(typeof(BattleObjectManager), "OnRoundStart_Model_Before",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_OnRoundStartRound
{
    private static void Postfix(BattleObjectManager __instance)
    {
        try
        {
            IntPtr ptr = __instance != null ? __instance.Pointer : IntPtr.Zero;
            BoostRound.TouchBattle(ptr);
            BoostRound.EnsureBattle();
            BoostRound.MarkRoundStart();
        }
        catch { }
        BoostRound.NextRound();
        BoostDot.RememberManager(__instance);
        /* 主线程预热被动归属表：HTTP 线程首次建表可能拿到未就绪的静态数据，导致归属表 0 条 */
        PassiveOwner.WarmIfNeeded();
        RememberPlayerPersons(__instance);
        RememberEnemies(__instance);
        HpApply.ApplyBoth(__instance);
        BoostKeep.Apply(__instance);
        /* 连战补挂饰品：每波新上场的单位是新对象，每回合开始都补一次。
           这里在「事件结算前」，只做注入接入；相位派发在 OnRoundStart_Model_After_Event。 */
        try { BoostGiftDirect.Apply(__instance, "回合开始(注入)"); }
        catch (Exception ex) { Diag.Log("gift.direct", "回合开始注入异常 " + ex.GetType().Name + ":" + ex.Message); }
        Plugin.Logger?.LogInfo($"[MirrorBoost] 回合 {BoostRound.Round} 开始，当前倍率 ×{BoostRound.Multiply}");
    }

    /// <summary>把本场玩家方实际出战的人格记进名单，供配置台勾选</summary>
    internal static void RememberPlayerPersons(BattleObjectManager manager)
    {
        RememberUnits(manager, 0);
    }

    /// <summary>记录本场敌方实际出战单位，供配置台勾选（只强化某个 boss 时用）</summary>
    internal static void RememberEnemies(BattleObjectManager manager)
    {
        RememberUnits(manager, 1);
    }

    private static void RememberUnits(BattleObjectManager manager, int faction)
    {
        try
        {
            if (manager == null) return;
            var list = manager.GetAliveList(false, (UNIT_FACTION)faction);
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                var unit = list[i];
                if (unit == null) continue;
                BoostDot.RememberOwner(unit);
                int uid = BoostUtil.UnitIdOf(unit);
                if (uid <= 0) continue;
                bool boss = faction != 0 && BoostDot.IsBoss(unit);
                BoostConfig.RecordSeen(faction, uid, BoostUtil.NameOf(unit), boss);
            }
        }
        catch (Exception ex)
        {
            Diag.Log("person.track.err", ex.GetType().Name + ":" + ex.Message);
        }
    }
}

/* ---------------- 对面伤害弱化 ---------------- */

/// <summary>
/// 我方挨打时按百分比削减伤害：攻击方是敌方才生效，攻击方属于 BOSS 时走 BOSS 档。
/// 配置 weak.foe / weak.boss = 伤害保留百分比（100=不变，30=只吃 30% 伤害，-1=不干预）。
/// 同一枚硬币的同一次结果只处理一次，避免多次结算被连续削。
/// </summary>
[HarmonyPatch]
internal static class Patch_ChangeTakeDamage
{
    private const int SeenCap = 4096;
    private static readonly object SeenGate = new object();
    private static readonly Dictionary<string, byte> Seen = new Dictionary<string, byte>(StringComparer.Ordinal);

    private static System.Reflection.MethodBase TargetMethod()
    {
        return AccessTools.Method(typeof(BattleUnitModel), "ChangeTakeDamage");
    }

    private static void Postfix(BattleUnitModel __instance, BattleActionModel attackActionOrNull,
        CoinModel coinOrNull, int resultDmg, ref int __result)
    {
        try
        {
            if (__result <= 0) return;
            if (__instance == null || attackActionOrNull == null) return;
            if ((int)__instance.Faction != 0) return;              // 只削我方挨的伤害

            BattleUnitModel attacker = null;
            try { attacker = attackActionOrNull.Model; } catch { attacker = null; }
            if (attacker == null) return;
            if ((int)attacker.Faction == 0) return;                // 我方打出去的不动

            int uid = BoostUtil.UnitIdOf(attacker);
            if (!BoostConfig.FoeAllowed(BoostUtil.NameOf(attacker))) return;

            bool isBoss = BoostDot.IsBoss(attacker) && BoostConfig.BossAllowed(BoostUtil.NameOf(attacker));
            int tier = isBoss ? BoostConfig.TierBoss : BoostConfig.TierFoe;
            int pct = BoostConfig.WeakOf(tier);
            if (pct < 0 || pct >= 100) return;

            long coinPtr = 0;
            try { if (coinOrNull != null) coinPtr = (long)coinOrNull.Pointer; } catch { coinPtr = 0; }
            string key = (long)attacker.Pointer + "|" + (long)__instance.Pointer + "|" + coinPtr + "|" + resultDmg;
            lock (SeenGate)
            {
                if (Seen.ContainsKey(key)) return;
                if (Seen.Count > SeenCap) Seen.Clear();
                Seen[key] = 1;
            }

            int before = __result;
            long after = (long)before * pct / 100L;
            if (after < 0) after = 0;
            if (after >= before) return;
            __result = (int)after;
            Diag.Log("weak.take", $"atk uid={uid} boss={isBoss} {before}->{after} 保留{pct}%");
        }
        catch { }
    }
}


/* ---------------- 人格等级上限 ---------------- */

/// <summary>
/// 人格等级上限：Util.GetPersonalityMaxLevel() 是原版对人格等级的硬上限，
/// 缘分残片这类「给等级」的饰品加的等级会被它钳住 —— 加多少都只顶到上限，
/// 表现就是「给了等级但上限被锁」。这里把返回值统一放开 level.cap 级（默认 30）。
/// </summary>
[HarmonyPatch(typeof(Util), "GetPersonalityMaxLevel", new Type[0])]
internal static class Patch_PersonalityMaxLevelCap
{
    private static int _logged;

    private static void Postfix(ref int __result)
    {
        try
        {
            int add = BoostConfig.LevelCapAdd;
            if (add <= 0) return;
            int origin = __result;
            __result = origin + add;
            if (System.Threading.Interlocked.CompareExchange(ref _logged, 1, 0) == 0)
                Diag.Log("gift.levelcap", $"人格等级上限 {origin} -> {__result}（放开 {add} 级）");
        }
        catch { }
    }
}

/* ---------------- 原生饰品相位派发（自建 EgoGiftManager） ---------------- */
/*
 * 连战里没有游戏自带的 EgoGiftManager，饰品能力挂在单位的饰品能力表里，
 * 但没人去调它们的生命周期回调 —— 于是「回合开始给 3 层易损」这类效果永远不触发。
 * 下面这几个补丁把 BattleObjectManager 的原生战斗事件转成 EgoGiftManager 的相位派发，
 * 全部交给 BoostGiftDirect → BoostNativeGiftManager 处理，实现与原生一致，
 * 且派发是通用的（哪个饰品实现了哪个相位由它自己的类型决定，不写死 ID 表）。
 */

/// <summary>关卡开始：接单位 + 派发 OnStageStart（原生实参是 BATTLE_EVENT_TIMING，必须按真实签名打补丁）</summary>
[HarmonyPatch(typeof(BattleObjectManager), "OnStageStart_Model",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_GiftNativeStageStart
{
    private static void Postfix(BattleObjectManager __instance, BATTLE_EVENT_TIMING __0)
    {
        try { BoostGiftDirect.NativeStageStart(__instance, __0); }
        catch (Exception ex) { Diag.Log("gift.native", "关卡开始派发异常 " + ex.GetType().Name + ":" + ex.Message); }
    }
}

/// <summary>波次开始：接单位 + 派发 OnWaveStart（连战换波的主要接入点）</summary>
[HarmonyPatch(typeof(BattleObjectManager), "OnWaveStart",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_GiftNativeWaveStart
{
    private static void Postfix(BattleObjectManager __instance, BATTLE_EVENT_TIMING __0)
    {
        try { BoostGiftDirect.NativeWaveStart(__instance, __0); }
        catch (Exception ex) { Diag.Log("gift.native", "波次开始派发异常 " + ex.GetType().Name + ":" + ex.Message); }
    }
}

/// <summary>回合开始（事件结算之后）：原生就是在这里给饰品结算，时机必须对齐</summary>
[HarmonyPatch(typeof(BattleObjectManager), "OnRoundStart_Model_After_Event",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_GiftNativeRoundStartAfterEvent
{
    private static void Postfix(BattleObjectManager __instance, BATTLE_EVENT_TIMING __0)
    {
        try { BoostGiftDirect.NativeRoundStartAfterEvent(__instance, __0); }
        catch (Exception ex) { Diag.Log("gift.native", "回合开始派发异常 " + ex.GetType().Name + ":" + ex.Message); }
    }
}

/// <summary>回合结束：派发 OnRoundEnd</summary>
[HarmonyPatch(typeof(BattleObjectManager), "OnRoundEnd",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_GiftNativeRoundEnd
{
    private static void Postfix(BattleObjectManager __instance, BATTLE_EVENT_TIMING __0)
    {
        try { BoostGiftDirect.NativeRoundEnd(__instance, __0); }
        catch (Exception ex) { Diag.Log("gift.native", "回合结束派发异常 " + ex.GetType().Name + ":" + ex.Message); }
    }
}

/// <summary>关卡结束：派发 OnStageEndCommon（native 收尾都在这一个方法里）</summary>
[HarmonyPatch(typeof(BattleObjectManager), "OnStageEnd",
    new Type[] { typeof(bool) })]
internal static class Patch_GiftNativeStageEnd
{
    private static int _hits;

    private static void Postfix(BattleObjectManager __instance, bool __0)
    {
        try
        {
            var n = System.Threading.Interlocked.Increment(ref _hits);
            if (n <= 5) Diag.Log("gift.native", $"关卡结束派发 第 {n} 次 实参={__0}");
            BoostGiftDirect.NativeStageEnd(__instance);
        }
        catch (Exception ex) { Diag.Log("gift.native", "关卡结束派发异常 " + ex.GetType().Name + ":" + ex.Message); }
    }
}

/// <summary>
/// 单位入场：连战换波 / 换人上场时，新单位是全新对象，等下一相位再接入会晚一拍。
/// 这里在 BattleObjectManager.AddUnit 之后立刻把它接到自建原生 manager 上（去重由 manager 保证），
/// 保证替补上场第一刻饰品就已经在单位的饰品能力表里。
/// </summary>
[HarmonyPatch(typeof(BattleObjectManager), "AddUnit")]
internal static class Patch_GiftNativeAddUnit
{
    private static int _hits;

    private static void Postfix(BattleObjectManager __instance, BattleUnitModel __0)
    {
        try
        {
            if (__0 == null) return;
            bool attached = BoostGiftDirect.EnsureOnUnit(__0);
            if (attached)
            {
                var n = System.Threading.Interlocked.Increment(ref _hits);
                if (n <= 20)
                    Diag.Log("gift.native", $"换人入场即时接入 第 {n} 次 单位={BoostUtil.UnitIdOf(__0)}");
            }
        }
        catch (Exception ex) { Diag.Log("gift.native", "换人入场接入异常 " + ex.GetType().Name + ":" + ex.Message); }
    }
}
