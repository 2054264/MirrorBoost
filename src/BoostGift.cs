using System;
using System.Collections.Generic;
using HarmonyLib;

namespace MirrorBoost;

/// <summary>
/// 给饰品（被动 / Buff 指派 → 给饰品，配置项 gift.&lt;ID&gt;=1）：
/// 配置里勾上的饰品，在迷宫战斗流程里自动塞进「已获得饰品」列表，缺什么补什么。
///
/// 拿不到 EgoGiftManager 外部引用，所以不主动找实例，而是挂在 EgoGiftManager 自己的回调上，
/// 用 __instance 施加：波次开始 / 阶段开始 / 战斗开始各补一次，回合开始再兜一次漏。
/// </summary>
internal static class BoostGift
{
    private const string Tag = "gift";

    private static readonly HashSet<int> _granted = new HashSet<int>();
    private static readonly HashSet<int> _dead = new HashSet<int>();
    private static readonly HashSet<int> _logged = new HashSet<int>();
    private static readonly object Gate = new object();
    private static bool _busy;

    /// <summary>新一波 / 新阶段开始，失败过的饰品允许重试</summary>
    internal static void ResetSoft()
    {
        lock (Gate) _dead.Clear();
    }

    private static int _applyCalls;

    private static EgoGiftManager _cachedMgr;
    private static bool _scanDone;

    /// <summary>
    /// 反射找「返回 EgoGiftManager 的静态无参取法」（游戏中确实有一个 GetEgoGiftManager 静态口），
    /// 找到后缓存；扫描只做一次，全程 try 包裹，失败只记日志不影响游戏。
    /// </summary>
    internal static EgoGiftManager FindManager()
    {
        if (_cachedMgr != null && _cachedMgr.Pointer != IntPtr.Zero) return _cachedMgr;
        if (_scanDone) return _cachedMgr;
        _scanDone = true;
        try
        {
            var asm = typeof(EgoGiftManager).Assembly;
            Type[] ts;
            try { ts = asm.GetTypes(); }
            catch (System.Reflection.ReflectionTypeLoadException ex)
            {
                var keep = new List<Type>();
                for (int i = 0; i < ex.Types.Length; i++) if (ex.Types[i] != null) keep.Add(ex.Types[i]);
                ts = keep.ToArray();
            }
            var cand = new System.Text.StringBuilder();
            for (int i = 0; i < ts.Length; i++)
            {
                var t = ts[i];
                if (t == null) continue;
                var n = t.Name;
                if (n.IndexOf("Manager", StringComparison.OrdinalIgnoreCase) < 0
                    && n.IndexOf("Dungeon", StringComparison.OrdinalIgnoreCase) < 0
                    && n.IndexOf("Battle", StringComparison.OrdinalIgnoreCase) < 0
                    && n.IndexOf("Stage", StringComparison.OrdinalIgnoreCase) < 0) continue;
                System.Reflection.MethodInfo[] ms;
                try
                {
                    ms = t.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic
                        | System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.DeclaredOnly);
                }
                catch { continue; }
                for (int k = 0; k < ms.Length; k++)
                {
                    var m = ms[k];
                    if (m.GetParameters().Length != 0) continue;
                    if (m.ReturnType != typeof(EgoGiftManager)) continue;
                    if (cand.Length < 400) cand.Append(t.Name).Append('.').Append(m.Name).Append(' ');
                    try
                    {
                        var r = m.Invoke(null, null) as EgoGiftManager;
                        if (r != null && r.Pointer != IntPtr.Zero)
                        {
                            _cachedMgr = r;
                            Diag.Log(Tag, $"反射找到 EgoGiftManager：{t.Name}.{m.Name}");
                            return _cachedMgr;
                        }
                    }
                    catch { }
                }
            }
            Diag.Log(Tag, $"反射未取到 EgoGiftManager，候选：{cand}");
        }
        catch (Exception ex) { Diag.Log(Tag, "反射扫描异常 " + ex.GetType().Name + ":" + ex.Message); }
        return _cachedMgr;
    }

    internal static void Apply(EgoGiftManager mgr, string timing)
    {
        bool trace = System.Threading.Interlocked.Increment(ref _applyCalls) <= 6;
        if (mgr == null) { if (trace) Diag.Log(Tag, $"跳过：mgr 为空（{timing}）"); return; }
        if (_busy) { if (trace) Diag.Log(Tag, $"跳过：重入占忙（{timing}）"); return; }
        System.Collections.Generic.List<KeyValuePair<int, int>> wants;
        try { wants = BoostConfig.GiftLevelSnapshot(); }
        catch (Exception ex) { Diag.Log(Tag, $"跳过：读勾选快照异常（{timing}）{ex.GetType().Name}:{ex.Message}"); return; }
        if (wants == null || wants.Count == 0) { if (trace) Diag.Log(Tag, $"跳过：勾选列表为空（{timing}）"); return; }
        if (trace)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < wants.Count && i < 8; i++) sb.Append('#').Append(wants[i].Key).Append("(lv").Append(wants[i].Value).Append(") ");
            Diag.Log(Tag, $"进入 {timing}：待施加 {wants.Count} 件 {sb}");
        }

        lock (Gate)
        {
            if (_busy) return;
            _busy = true;
        }

        int done = 0;
        try
        {
            for (int i = 0; i < wants.Count; i++)
            {
                int id = wants[i].Key;
                int lv = wants[i].Value;
                if (id <= 0) continue;
                if (_dead.Contains(id)) continue;

                bool has;
                try { has = mgr.HasEGOGift(id); }
                catch { has = false; }
                if (has)
                {
                    if (_granted.Add(id)) Diag.Log(Tag, $"#{id} 已在身上，跳过");
                    continue;
                }

                try
                {
                    if (Grant(mgr, id, lv, timing)) { _granted.Add(id); done++; }
                    else
                    {
                        _dead.Add(id);
                        if (_logged.Add(id)) Diag.Log(Tag, $"#{id} 施加失败（{timing}）");
                    }
                }
                catch (Exception ex)
                {
                    _dead.Add(id);
                    if (_logged.Add(id)) Diag.Log(Tag, $"#{id} 施加异常（{timing}）{ex.GetType().Name}:{ex.Message}");
                }
            }
        }
        finally
        {
            lock (Gate) _busy = false;
        }

        if (done > 0) Diag.Log(Tag, $"本次补入 {done} 件，时机={timing} 回合={BoostRound.Round}");
    }

    private static bool Grant(EgoGiftManager mgr, int id, int lv, string timing)
    {
        /* 方式一：直接造一件塞进已获得列表（游戏内正常获得饰品走的就是这条） */
        try
        {
            var targets = new Il2CppSystem.Collections.Generic.List<UnitDataModel>();
            var gift = mgr.CreateNewEgoGift(id, targets);
            if (gift != null)
            {
                /* 升级档（＋ / ＋＋）：造出来的是原样，这里把档位塞进去再让游戏按新档重算能力 */
                if (lv > 0) ApplyLevel(gift, id, lv);

                var list = mgr.GetAcquiredEgoGiftList();
                if (list != null) list.Add(gift);
                try { gift.OnAcquireEgoGift(); }
                catch (Exception ex) { Diag.Log(Tag, $"#{id} OnAcquireEgoGift 异常 {ex.GetType().Name}"); }
                if (mgr.HasEGOGift(id))
                {
                    Diag.Log(Tag, $"#{id} 已塞入（新建，档位 {(lv <= 0 ? "原样" : lv == 1 ? "＋" : "＋＋")}）时机={timing} 回合={BoostRound.Round}");
                    return true;
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log(Tag, $"#{id} CreateNewEgoGift 失败 {ex.GetType().Name}:{ex.Message}");
        }

        /* 方式二：走候选池激活（部分饰品只在候选态下才能被点亮） */
        try
        {
            var cand = mgr.GetCandidateEgoGiftIds();
            if (cand != null) cand[id] = true;
            mgr.ApplyCandidateEgoGift(id, true);
            if (mgr.HasEGOGift(id))
            {
                Diag.Log(Tag, $"#{id} 已塞入（候选激活）时机={timing} 回合={BoostRound.Round}");
                return true;
            }
        }
        catch (Exception ex)
        {
            Diag.Log(Tag, $"#{id} ApplyCandidateEgoGift 失败 {ex.GetType().Name}:{ex.Message}");
        }

        return false;
    }

    /// <summary>
    /// 把「已获得饰品」的升级档改成 lv（0=原样 / 1=＋ / 2=＋＋），改完让游戏按新档重算能力。
    /// 游戏对外只有走存档包才升级，这里直接改 AcquiredEgoGift 的 _upgradeLevel 再 UpdateEgoGiftAbility()。
    /// </summary>
    private static void ApplyLevel(AcquiredEgoGift gift, int id, int lv)
    {
        if (gift == null || lv <= 0) return;
        if (lv > BoostConfig.GiftLevelMax) lv = BoostConfig.GiftLevelMax;

        try
        {
            gift._upgradeLevel = lv;
            gift.UpdateEgoGiftAbility();
            int got = -1;
            try { got = gift.GetUpgradeLevel(); } catch { }
            if (got == lv)
            {
                Diag.Log(Tag, $"#{id} 升级档设为 {(lv == 1 ? "＋" : "＋＋")}");
                return;
            }
            Diag.Log(Tag, $"#{id} 升级档写入后读数 {got}，期望 {lv}（能力可能还是原档）");
        }
        catch (Exception ex)
        {
            Diag.Log(Tag, $"#{id} 升级档设置失败 {ex.GetType().Name}:{ex.Message}");
        }
    }
}

[HarmonyPatch(typeof(EgoGiftManager), "OnWaveStart", new Type[0])]
internal static class Patch_GiftOnWaveStart
{
    private static int _hit;
    private static void Postfix(EgoGiftManager __instance)
    {
        if (System.Threading.Interlocked.Increment(ref _hit) <= 2) Diag.Log("gift.hit", "OnWaveStart 触发");
        try
        {
            BoostGift.ResetSoft();
            BoostGift.Apply(__instance, "波次开始");
        }
        catch { }
    }
}

[HarmonyPatch(typeof(EgoGiftManager), "OnStageStart", new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_GiftOnStageStart
{
    private static int _hit;
    private static void Postfix(EgoGiftManager __instance)
    {
        if (System.Threading.Interlocked.Increment(ref _hit) <= 2) Diag.Log("gift.hit", "OnStageStart 触发");
        try
        {
            BoostGift.ResetSoft();
            BoostGift.Apply(__instance, "阶段开始");
        }
        catch { }
    }
}

[HarmonyPatch(typeof(EgoGiftManager), "OnBattleStart", new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_GiftOnBattleStart
{
    private static int _hit;
    private static void Postfix(EgoGiftManager __instance)
    {
        if (System.Threading.Interlocked.Increment(ref _hit) <= 2) Diag.Log("gift.hit", "OnBattleStart 触发");
        try { BoostGift.Apply(__instance, "战斗开始"); }
        catch { }
    }
}

[HarmonyPatch(typeof(EgoGiftManager), "OnRoundStart_After_Event", new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_GiftOnRoundStart
{
    private static int _hit;
    private static void Postfix(EgoGiftManager __instance)
    {
        if (System.Threading.Interlocked.Increment(ref _hit) <= 4) Diag.Log("gift.hit", "OnRoundStart_After_Event 触发");
        try { BoostGift.Apply(__instance, "回合开始"); }
        catch { }
    }
}
