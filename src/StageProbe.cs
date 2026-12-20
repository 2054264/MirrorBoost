using System;
using System.Collections.Generic;

namespace MirrorBoost;

/// <summary>
/// 配置台「站位预览 / 站位适配」的数据源：
/// 1) 站位表取自 TeamPositionDataList（positionId → 一组 x/y 坐标点），这是战斗里真正的排布表；
/// 2) 每个站位适合多少人，靠扫全部关卡波次统计（该 positionId 在原生关卡里常用几个人）。
/// </summary>
internal static class StageProbe
{
    internal sealed class PosSet
    {
        public int Id;
        public float FocusY;
        public float FocusZ;
        public List<float> Xs = new List<float>();
        public List<float> Ys = new List<float>();
        /// <summary>人数 → 该站位在原生关卡里被用到的次数</summary>
        public Dictionary<int, int> PeopleUse = new Dictionary<int, int>();
        /// <summary>最常用的人数（0 = 无统计）</summary>
        public int BestPeople;
        public int BestPeopleHits;
    }

    private static readonly object Gate = new object();
    private static List<PosSet> _list;
    private static Dictionary<int, PosSet> _map;
    private static int _revision;

    internal static int Revision
    {
        get { lock (Gate) { return _revision; } }
    }

    internal static List<PosSet> All()
    {
        lock (Gate)
        {
            if (_list != null) return _list;
        }
        Rebuild();
        lock (Gate) { return _list ?? new List<PosSet>(); }
    }

    internal static PosSet Find(int id)
    {
        Dictionary<int, PosSet> map;
        lock (Gate) { map = _map; }
        if (map == null)
        {
            Rebuild();
            lock (Gate) { map = _map; }
        }
        PosSet p;
        return (map != null && map.TryGetValue(id, out p)) ? p : null;
    }

    internal static void Rebuild()
    {
        var list = new List<PosSet>();
        var map = new Dictionary<int, PosSet>();
        try
        {
            StaticDataManager sdm = Singleton<StaticDataManager>.Instance;
            if (sdm == null)
            {
                Plugin.Logger?.LogWarning("[MirrorBoost] 站位表未就绪：StaticDataManager 为空");
            }
            else
            {
                // ① 站位表本体
                try
                {
                    var dataList = sdm.TeamPositionList;
                    if (dataList != null)
                    {
                        var arr = dataList.GetList();
                        for (int i = 0; arr != null && i < arr.Count; i++)
                        {
                            var d = arr[i];
                            if (d == null) continue;
                            int id;
                            try { id = d.id; } catch { continue; }
                            if (id <= 0 || map.ContainsKey(id)) continue;

                            var ps = new PosSet { Id = id };
                            try { ps.FocusY = d.cameraFocusY; } catch { }
                            try { ps.FocusZ = d.cameraFocusZ; } catch { }
                            try
                            {
                                var pts = d.positionList;
                                for (int k = 0; pts != null && k < pts.Count; k++)
                                {
                                    var pt = pts[k];
                                    if (pt == null) continue;
                                    ps.Xs.Add(pt.x);
                                    ps.Ys.Add(pt.y);
                                }
                            }
                            catch { }

                            if (ps.Xs.Count == 0) continue;
                            map[id] = ps;
                            list.Add(ps);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Logger?.LogWarning("[MirrorBoost] 读站位表失败: " + ex.Message);
                }

                // ② 扫关卡：统计每个站位被用了几个人
                try { ScanStages(sdm, map); }
                catch (Exception ex)
                {
                    Plugin.Logger?.LogWarning("[MirrorBoost] 扫关卡站位统计失败: " + ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning("[MirrorBoost] 建站位表失败: " + ex.Message);
        }

        foreach (PosSet ps in list)
        {
            int best = 0, hits = 0;
            foreach (KeyValuePair<int, int> kv in ps.PeopleUse)
            {
                if (kv.Value > hits || (kv.Value == hits && kv.Key < best))
                {
                    best = kv.Key;
                    hits = kv.Value;
                }
            }
            ps.BestPeople = best;
            ps.BestPeopleHits = hits;
        }

        list.Sort((a, b) => a.Id.CompareTo(b.Id));
        lock (Gate)
        {
            _list = list;
            _map = map;
            _revision++;
        }
        Plugin.Logger?.LogInfo($"[MirrorBoost] 站位表 v{_revision}：{list.Count} 套");
    }

    private static void ScanStages(StaticDataManager sdm, Dictionary<int, PosSet> map)
    {
        var bags = new global::System.Collections.Generic.List<StageStaticDataList>();

        try { var x = sdm.storyBattleStageList; if (x != null) bags.Add(x); } catch { }
        try { var x = sdm.dungeonBattleStageList; if (x != null) bags.Add(x); } catch { }
        try { var x = sdm.abBattleStageList; if (x != null) bags.Add(x); } catch { }
        try { var x = sdm.BossRaidBattleStageList; if (x != null) bags.Add(x); } catch { }
        try { var x = sdm.RailwayDungeonBattleList; if (x != null) bags.Add(x); } catch { }
        try { var x = sdm.ThreadDungeonBattleList; if (x != null) bags.Add(x); } catch { }
        try { var x = sdm.ExpDungeonBattleList; if (x != null) bags.Add(x); } catch { }

        int stages = 0, waves = 0;

        foreach (StageStaticDataList bag in bags)
        {
            Il2CppSystem.Collections.Generic.List<StageStaticData> arr;
            try { arr = bag.GetList(); }
            catch { continue; }
            for (int i = 0; arr != null && i < arr.Count; i++)
            {
                StageStaticData st;
                try { st = arr[i]; }
                catch { continue; }
                if (st == null) continue;
                stages++;

                Il2CppSystem.Collections.Generic.List<Wave> wl;
                try { wl = st.StaticWaveList; }
                catch { continue; }
                for (int w = 0; wl != null && w < wl.Count; w++)
                {
                    Wave wave;
                    try { wave = wl[w]; }
                    catch { continue; }
                    if (wave == null) continue;

                    int posId;
                    try { posId = wave.enemyPositionID; }
                    catch { continue; }
                    if (posId <= 0) continue;

                    PosSet ps;
                    if (!map.TryGetValue(posId, out ps)) continue;

                    int people = 0;
                    try
                    {
                        var ul = wave.unitList;
                        for (int u = 0; ul != null && u < ul.Count; u++)
                        {
                            var ed = ul[u];
                            if (ed == null) continue;
                            int c = ed.unitCount;
                            people += c > 0 ? c : 1;
                        }
                    }
                    catch { }
                    if (people <= 0) continue;

                    waves++;
                    int old;
                    if (ps.PeopleUse.TryGetValue(people, out old)) ps.PeopleUse[people] = old + 1;
                    else ps.PeopleUse[people] = 1;
                }
            }
        }

        Plugin.Logger?.LogInfo($"[MirrorBoost] 站位统计：扫了 {stages} 个关卡 / {waves} 个波次");
    }
}
