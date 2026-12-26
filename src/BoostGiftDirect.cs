using System;
using System.Collections.Generic;

namespace MirrorBoost;

/// <summary>
/// 饰品注入入口（连战用）。
///
/// 改造后这里只剩「接线」：饰品 → List&lt;DungeonMapEgoGift&gt; → 游戏原生 EgoGiftManager（BoostNativeGiftManager），
/// 单位接入与相位派发都在 BoostNativeGiftManager 里做，本类只负责
/// 1）按战斗事件时机把在场单位接上去；2）把原生生命周期转发成相位派发。
///
/// 旧的「自建 EGOGiftAbility + ApplyFakeDungeonAbility」整条链路已删除：
/// 手工造出来的能力实例脱离原生 manager，内部状态不完整，实测大量饰品静默失效。
/// </summary>
internal static class BoostGiftDirect
{
    private const string Tag = "gift.direct";

    /// <summary>自检只跑一次</summary>
    private static bool _probed;
    private static int _probeWaits;

    private static readonly object _sdGate = new object();
    private static Dictionary<int, EGOGiftStaticData> _sdMap;
    private static int _sdRebuilds;
    private static readonly HashSet<int> _failLogged = new HashSet<int>();

    /* ---------------- 对外接线 ---------------- */

    /// <summary>战斗 / 关卡结束：释放自建原生 manager（饰品列表保留，F5 弹窗还要用）</summary>
    internal static void ClearBattle()
    {
        try { BoostNativeGiftManager.ClearBattle(); } catch (Exception ex) { Diag.Log(Tag, "清理异常 " + ex.GetType().Name + ":" + ex.Message); }
        lock (_sdGate) { }
        _failLogged.Clear();
    }

    /// <summary>把配置里勾的饰品通过原生 manager 接到所有在场我方单位上</summary>
    internal static void Apply(BattleObjectManager bom, string timing)
    {
        if (bom == null) return;
        try
        {
            int n = BoostNativeGiftManager.ApplyToAll(bom, timing);
            if (n > 0) Diag.Log(Tag, $"原生注入 {timing} 新接入单位={n} {BoostNativeGiftManager.Status()}");
        }
        catch (Exception ex) { Diag.Log(Tag, "注入异常 " + ex.GetType().Name + ":" + ex.Message); }
    }

    /// <summary>
    /// 关卡开始 / 换人入场前的单点注入：原生 manager 在单位加入战斗时会调 OnAddUnitModel，
    /// 这里提前把它接上，保证「开局给」类能力（等级加成 / 开局 buff / 开局改行动槽）赶在游戏结算之前生效。
    /// 返回是否真的接入了（已接入过 / 非我方 / 已死亡都返回 false）。
    /// </summary>
    internal static bool EnsureOnUnit(BattleUnitModel unit)
    {
        if (unit == null) return false;
        try { return BoostNativeGiftManager.AttachTo(unit, "单位入场"); }
        catch (Exception ex)
        {
            Diag.Log(Tag, "单点接入异常 " + ex.GetType().Name + ":" + ex.Message);
            return false;
        }
    }

    /* ---------------- 原生生命周期 → 相位派发 ---------------- */

    /// <summary>战斗开始（timing 由补丁从原生方法实参透传，取不到时由 manager 回落到 ON_BATTLE_START）</summary>
    internal static void NativeBattleStart(BattleObjectManager bom, BATTLE_EVENT_TIMING timing)
    {
        Apply(bom, "战斗开始");
        Phase("战斗开始", timing, delegate (BATTLE_EVENT_TIMING t) { BoostNativeGiftManager.DispatchBattleStart(t); });
    }

    /// <summary>波次开始（原生 OnWaveStart 不带 timing，实参仅用于日志）</summary>
    internal static void NativeWaveStart(BattleObjectManager bom, BATTLE_EVENT_TIMING timing)
    {
        Apply(bom, "波次开始");
        Phase("波次开始", timing, delegate (BATTLE_EVENT_TIMING t) { BoostNativeGiftManager.DispatchWaveStart(); });
    }

    /// <summary>关卡开始（原生无 ON_START_STAGE，取不到确切值时回落 ON_START_WAVE）</summary>
    internal static void NativeStageStart(BattleObjectManager bom, BATTLE_EVENT_TIMING timing)
    {
        Apply(bom, "关卡开始");
        Phase("关卡开始", timing, delegate (BATTLE_EVENT_TIMING t) { BoostNativeGiftManager.DispatchStageStart(t); });
    }

    /// <summary>回合开始（事件结算之后）：原生时机就是 ON_START_ROUND</summary>
    internal static void NativeRoundStartAfterEvent(BattleObjectManager bom, BATTLE_EVENT_TIMING timing)
    {
        Apply(bom, "回合开始");
        Phase("回合开始", timing, delegate (BATTLE_EVENT_TIMING t) { BoostNativeGiftManager.DispatchRoundStartAfterEvent(t); });
    }

    /// <summary>回合结束（原生时机 ON_END_ROUND）</summary>
    internal static void NativeRoundEnd(BattleObjectManager bom, BATTLE_EVENT_TIMING timing)
    {
        Phase("回合结束", timing, delegate (BATTLE_EVENT_TIMING t) { BoostNativeGiftManager.DispatchRoundEnd(t); });
    }

    /// <summary>
    /// 关卡结束：先派发一次 OnStageEndCommon，随后释放 manager（下一场按新配置重建）。
    /// 注意只在这里派发一次——ClearBattle 内部已经包含同样的收尾派发，两处都调会重复结算。
    /// </summary>
    internal static void NativeStageEnd(BattleObjectManager bom)
    {
        ClearBattle();
    }

    /// <summary>
    /// 相位调用统一包一层：timing 由补丁从原生方法实参透传（BATTLE_EVENT_TIMING 已经是这些钩子的形参），
    /// 取到越界值 / NONE 时交给 BoostNativeGiftManager.Normalize 回落到该相位的自然时机。
    /// </summary>
    private static void Phase(string name, BATTLE_EVENT_TIMING timing, Action<BATTLE_EVENT_TIMING> call)
    {
        if (call == null) return;
        if (!BoostNativeGiftManager.Built) return;
        try { call(timing); }
        catch (Exception ex) { Diag.Log(Tag, $"{name} 派发异常 {ex.GetType().Name}:{ex.Message}"); }
    }

    /* ---------------- 自检 ---------------- */

    /// <summary>一次性的自检：静态数据就绪后把原生通道状态写进日志</summary>
    internal static void Tick()
    {
        if (_probed) return;

        List<KeyValuePair<int, int>> wants;
        try { wants = BoostConfig.GiftLevelSnapshot(); }
        catch (Exception ex) { Diag.Log(Tag, "自检读勾选异常 " + ex.GetType().Name + ":" + ex.Message); return; }
        if (wants == null || wants.Count == 0) { Diag.Log(Tag, "自检：配置里没有勾饰品"); _probed = true; return; }

        /* 静态数据要等游戏把表读进来，没就绪就先等（最多等约 60 秒再强行试一次） */
        _probeWaits++;
        bool ready = false;
        try
        {
            StaticDataManager sdm = Singleton<StaticDataManager>.Instance;
            if (sdm != null)
            {
                for (int i = 0; i < wants.Count && !ready; i++)
                {
                    int wid = wants[i].Key;
                    if (wid <= 0) continue;
                    if (ResolveStatic(wid) != null) ready = true;
                }
            }
        }
        catch { }
        if (!ready) return;
        _probed = true;
        Diag.Log(Tag, $"自检开始 等帧={_probeWaits} 静态数据就绪={ready}");

        for (int i = 0; i < wants.Count; i++)
        {
            int id = wants[i].Key;
            int lv = wants[i].Value;
            if (id <= 0) continue;
            try
            {
                EGOGiftStaticData sd = ResolveStatic(id);
                string name = "";
                int tier = -1;
                try { if (sd != null) { name = sd.GetName(); tier = sd.GetTier(); } } catch { }
                Diag.Log(Tag, $"自检 #{id}「{name}」T{tier} 档位={lv} 静态数据={(sd == null ? "缺失" : "就绪")}");
            }
            catch (Exception ex) { Diag.Log(Tag, $"自检 #{id} 异常 {ex.GetType().Name}:{ex.Message}"); }
        }
        Diag.Log(Tag, "自检结束 " + BoostNativeGiftManager.Status());
    }

    /* ---------------- 饰品静态数据（GiftInventory 图标/名称用） ---------------- */

    /// <summary>按 id 找饰品静态数据：先问管理器，再退到饰品表里自己翻（连战大厅里 GetEgoGift 常返空）</summary>
    internal static EGOGiftStaticData ResolveStatic(int id)
    {
        if (id <= 0) return null;

        EGOGiftStaticData sd = null;
        try
        {
            StaticDataManager sdm = Singleton<StaticDataManager>.Instance;
            if (sdm != null)
            {
                try { sd = sdm.GetEgoGift(id); } catch { }
                if (sd == null) { try { sd = sdm.GetMirrorEgoGift(id); } catch { } }
            }
        }
        catch { }
        if (sd != null) return sd;

        Dictionary<int, EGOGiftStaticData> map;
        lock (_sdGate)
        {
            map = _sdMap;
            if (map == null || map.Count == 0 || (!map.ContainsKey(id) && _sdRebuilds < 400))
            {
                _sdRebuilds++;
                map = BuildStaticMap();
                if (map.Count > 0) _sdMap = map;
            }
        }
        if (map == null) return null;
        EGOGiftStaticData found;
        return map.TryGetValue(id, out found) ? found : null;
    }

    /// <summary>把饰品静态数据表（迷宫 + 故事）扫成 id 字典</summary>
    private static Dictionary<int, EGOGiftStaticData> BuildStaticMap()
    {
        var map = new Dictionary<int, EGOGiftStaticData>();
        StaticDataManager sdm = null;
        try { sdm = Singleton<StaticDataManager>.Instance; } catch { }
        if (sdm == null) return map;

        try
        {
            var ml = sdm.MirrorDungeonEgoGiftList;
            if (ml != null)
            {
                var list = ml.GetList();
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        EGOGiftStaticData e = null;
                        try { e = list[i]; } catch { }
                        if (e == null) continue;
                        int gid = -1;
                        try { gid = e.ID; } catch { }
                        if (gid <= 0 || map.ContainsKey(gid)) continue;
                        map[gid] = e;
                    }
                }
            }
        }
        catch (Exception ex) { Diag.Log(Tag, "扫迷宫饰品表异常 " + ex.GetType().Name + ":" + ex.Message); }

        try
        {
            var sl = sdm._storydungeon_egoGiftList;
            if (sl != null)
            {
                var list = sl.GetList();
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        EGOGiftStaticData e = null;
                        try { e = list[i]; } catch { }
                        if (e == null) continue;
                        int gid = -1;
                        try { gid = e.ID; } catch { }
                        if (gid <= 0 || map.ContainsKey(gid)) continue;
                        map[gid] = e;
                    }
                }
            }
        }
        catch (Exception ex) { Diag.Log(Tag, "扫故事饰品表异常 " + ex.GetType().Name + ":" + ex.Message); }

        return map;
    }
}