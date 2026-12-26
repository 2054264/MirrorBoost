using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime.InteropTypes;

namespace MirrorBoost;

/// <summary>
/// 配置台「选 boss / 小怪」的数据源：直接从游戏静态数据表里取全部敌方单位。
/// BOSS 判定 = 异想体本体 / 异想体部位 / 带 BOSS 类单位关键字。
/// </summary>
internal static class EnemyCatalog
{
    internal sealed class Entry
    {
        public int Id;
        public string Name = "";
        public bool Boss;
        public int StartSlot = 4;
        public int MaxSlot = 7;
    }

    private static readonly object Gate = new object();

    /// <summary>BOSS 类单位关键字（与 BoostDot.BossKeywords 同一套）</summary>
    private static readonly int[] BossKeywordValues =
    {
        (int)UNIT_KEYWORD.BOSS_RAID_MAIN_UNIT,
        (int)UNIT_KEYWORD.UNDERBOSS_FIRED,
        (int)UNIT_KEYWORD.THUMB_LEVEL_MIDDLE_CAPO_UNDERBOSS,
        (int)UNIT_KEYWORD.DISTORTION,
        (int)UNIT_KEYWORD.FINGER_CANCELED,
        (int)UNIT_KEYWORD.KING_OF_ALL_COCKROACHES
    };

    private static List<Entry> _list;
    private static Dictionary<int, Entry> _map;
    private static int _revision;

    internal static int Revision
    {
        get { lock (Gate) { return _revision; } }
    }

    /// <summary>全部敌方单位（首次调用时建表，之后走缓存）</summary>
    internal static List<Entry> All()
    {
        lock (Gate)
        {
            if (_list != null) return _list;
        }
        Rebuild();
        lock (Gate)
        {
            return _list ?? new List<Entry>();
        }
    }

    /// <summary>按单位 ID 查（含行动槽信息）</summary>
    internal static Entry Find(int id)
    {
        Dictionary<int, Entry> map;
        lock (Gate) { map = _map; }
        if (map == null)
        {
            Rebuild();
            lock (Gate) { map = _map; }
        }
        Entry e;
        return (map != null && map.TryGetValue(id, out e)) ? e : null;
    }

    internal static void Rebuild()
    {
        var list = new List<Entry>();
        var map = new Dictionary<int, Entry>();
        try
        {
            StaticDataManager sdm = Singleton<StaticDataManager>.Instance;
            if (sdm == null)
            {
                Plugin.Logger?.LogWarning("[MirrorBoost] 敌方单位表未就绪：StaticDataManager 为空");
            }
            else
            {
                var bossIds = new HashSet<int>();

                // 异想体本体
                var ab = sdm.AbnormalityUnitList;
                if (ab != null)
                {
                    var arr = ab.GetList();
                    for (int i = 0; arr != null && i < arr.Count; i++)
                    {
                        var d = arr[i];
                        if (d == null) continue;
                        bossIds.Add(d.id);
                        Add(list, map, d);
                    }
                }

                // 异想体部位
                var part = sdm.AbnormalityPartList;
                if (part != null)
                {
                    var arr = part.GetList();
                    for (int i = 0; arr != null && i < arr.Count; i++)
                    {
                        var d = arr[i];
                        if (d == null) continue;
                        bossIds.Add(d.id);
                        Add(list, map, d);
                    }
                }

                // 普通敌方单位
                var en = sdm.EnemyUnitList;
                if (en != null)
                {
                    var arr = en.GetList();
                    for (int i = 0; arr != null && i < arr.Count; i++)
                    {
                        var d = arr[i];
                        if (d == null) continue;
                        Add(list, map, d);
                    }
                }

                foreach (Entry e in list)
                {
                    if (bossIds.Contains(e.Id)) e.Boss = true;
                }
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning("[MirrorBoost] 建敌方单位表失败: " + ex.Message);
        }

        list.Sort((a, b) => a.Id.CompareTo(b.Id));
        lock (Gate)
        {
            _list = list;
            _map = map;
            _revision++;
        }
        Plugin.Logger?.LogInfo($"[MirrorBoost] 敌方单位表 v{_revision}：{list.Count} 条");
    }

    private static void Add(List<Entry> list, Dictionary<int, Entry> map, UnitStaticData d)
    {
        int id;
        try { id = d.id; }
        catch { return; }
        if (id <= 0 || map.ContainsKey(id)) return;

        var e = new Entry { Id = id };

        try { e.Name = d.GetName() ?? ""; }
        catch { }
        if (string.IsNullOrEmpty(e.Name)) e.Name = id.ToString();

        // BOSS 关键字
        try
        {
            var kws = d._unitKeywordList;
            for (int i = 0; kws != null && i < kws.Count && !e.Boss; i++)
            {
                int kw = (int)kws[i];
                for (int j = 0; j < BossKeywordValues.Length; j++)
                {
                    if (kw == BossKeywordValues[j]) { e.Boss = true; break; }
                }
            }
        }
        catch { }

        // 行动槽（进战单位数据里带）
        try
        {
            var inc = d.TryCast<IncontrollableUnitStaticData>();
            if (inc != null)
            {
                int mx = inc.maxActionSlotNum;
                if (mx > 0) e.MaxSlot = mx;
                var st = inc.startActionSlotNumList;
                if (st != null && st.Count > 0)
                {
                    int s0 = st[0];
                    if (s0 > 0) e.StartSlot = s0;
                }
            }
        }
        catch { }

        try
        {
            var ab = d.TryCast<AbnormalityStaticData>();
            if (ab != null)
            {
                int s = ab.startActionSlotNum;
                if (s > 0) e.StartSlot = s;
            }
        }
        catch { }

        if (e.StartSlot > e.MaxSlot) e.StartSlot = e.MaxSlot;

        map[id] = e;
        list.Add(e);
    }
}
