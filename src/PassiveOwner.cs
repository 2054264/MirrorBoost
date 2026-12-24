using System;
using System.Collections.Generic;
using System.Text;

namespace MirrorBoost;

/// <summary>
/// 被动归属反查：把每条被动 ID 映射回「哪个（些）人格带了它」「哪个异想体 / BOSS 或敌方单位带了它」。
/// 数据全部来自游戏静态数据表（UnitStaticData.passiveSet 里的 passiveIdList / supportPassiveIdList），
/// 只读，不写盘。配置台靠它在每条被动下面标注来源。
/// </summary>
internal static class PassiveOwner
{
    internal const int KindPersona = 0;   // 人格（含支援人格的支援被动）
    internal const int KindEnemy = 1;     // 普通敌方单位
    internal const int KindBoss = 2;      // 异想体本体 / 部位（游戏的 BOSS 位）

    internal sealed class Owner
    {
        internal string Name = "";
        internal int Kind;
    }

    /* 一条被动最多记几个来源：多了也没意义，还会把目录 JSON 撑大 */
    private const int MaxOwnerPerPassive = 6;
    private const int MaxNameLen = 40;

    private static readonly object Gate = new object();
    private static readonly Dictionary<int, List<Owner>> EmptyMap = new Dictionary<int, List<Owner>>();

    private static Dictionary<int, List<Owner>> _map;
    private static int _revision;
    private static string _note = "";

    internal static int Revision { get { lock (Gate) { return _revision; } } }

    internal static string Note { get { lock (Gate) { return _note ?? ""; } } }

    /// <summary>归属表（首次调用建表；静态数据表还没就绪时返回空表，下次请求再试）</summary>
    internal static Dictionary<int, List<Owner>> Map()
    {
        lock (Gate) { if (_map != null) return _map; }
        Rebuild();
        lock (Gate) { return _map ?? EmptyMap; }
    }

    internal static void Reset()
    {
        lock (Gate) { _map = null; _note = ""; }
    }

    internal static void Rebuild()
    {
        var map = new Dictionary<int, List<Owner>>();
        string note = "";
        bool ready = false;
        try
        {
            StaticDataManager sdm = Singleton<StaticDataManager>.Instance;
            if (sdm == null)
            {
                note = "静态数据表未就绪";
            }
            else
            {
                ready = true;
                /* 人格：PersonalityStaticData.passiveSet 里就是这个人格自带的被动 */
                try { Scan(sdm.PersonalityStaticDataList.GetList(), KindPersona, map); }
                catch (Exception ex) { Diag.Log("owner.persona.err", ex.GetType().Name + ":" + ex.Message); }

                /* 异想体本体 + 部位：游戏里 BOSS 位就是这两张表 */
                try { Scan(sdm.AbnormalityUnitList.GetList(), KindBoss, map); }
                catch (Exception ex) { Diag.Log("owner.abn.err", ex.GetType().Name + ":" + ex.Message); }
                try { Scan(sdm.AbnormalityPartList.GetList(), KindBoss, map); }
                catch (Exception ex) { Diag.Log("owner.abnpart.err", ex.GetType().Name + ":" + ex.Message); }

                /* 普通敌方单位 */
                try { Scan(sdm.EnemyUnitList.GetList(), KindEnemy, map); }
                catch (Exception ex) { Diag.Log("owner.enemy.err", ex.GetType().Name + ":" + ex.Message); }

                note = "归属表 " + map.Count + " 条";
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning("[MirrorBoost] 被动归属表建表失败: " + ex.Message);
            note = "";
            ready = false;
        }

        lock (Gate)
        {
            /* 静态数据没就绪就别缓存空表，下次请求重试 */
            _map = ready ? map : null;
            _revision++;
            _note = note;
        }
        if (ready)
            Plugin.Logger?.LogInfo($"[MirrorBoost] 被动归属表 v{_revision}：{map.Count} 条被动有来源");
    }

    private static void Scan<T>(Il2CppSystem.Collections.Generic.List<T> arr, int kind,
        Dictionary<int, List<Owner>> map) where T : UnitStaticData
    {
        if (arr == null) return;
        int n;
        try { n = arr.Count; } catch { return; }
        for (int i = 0; i < n; i++)
        {
            UnitStaticData d = null;
            try { d = arr[i]; } catch { continue; }
            if (d == null) continue;

            string name = "";
            try { name = d.GetName() ?? ""; } catch { }
            if (string.IsNullOrEmpty(name))
            {
                try { name = d.id.ToString(); } catch { name = ""; }
            }
            if (string.IsNullOrEmpty(name)) continue;
            name = Flat(name);

            PassiveSetInfo set = null;
            try { set = d.passiveSet; } catch { continue; }
            if (set == null) continue;

            try { Take(set.passiveIdList, kind, name, map); } catch { }
            /* 支援人格的支援被动也挂在这份 set 上 */
            try { Take(set.supportPassiveIdList, kind, name, map); } catch { }
        }
    }

    private static void Take(Il2CppSystem.Collections.Generic.List<int> ids, int kind, string name,
        Dictionary<int, List<Owner>> map)
    {
        if (ids == null) return;
        int n;
        try { n = ids.Count; } catch { return; }
        for (int i = 0; i < n; i++)
        {
            int id;
            try { id = ids[i]; } catch { continue; }
            if (id <= 0) continue;
            AddOwner(map, id, name, kind);
        }
    }

    private static void AddOwner(Dictionary<int, List<Owner>> map, int passiveId, string name, int kind)
    {
        List<Owner> list;
        if (!map.TryGetValue(passiveId, out list))
        {
            list = new List<Owner>(2);
            map[passiveId] = list;
        }
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Kind == kind && string.Equals(list[i].Name, name, StringComparison.Ordinal)) return;
        }
        if (list.Count >= MaxOwnerPerPassive) return;
        list.Add(new Owner { Name = name, Kind = kind });
    }

    private static string Flat(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        string t = s.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
        return t.Length <= MaxNameLen ? t : t.Substring(0, MaxNameLen) + "…";
    }

    /// <summary>某条被动在某一档里的来源名字，逗号分隔（最多 3 个，多的折成「等 N 个」）</summary>
    internal static string NamesOf(int passiveId, int kind)
    {
        return NamesOf(Map(), passiveId, kind);
    }

    /// <summary>同上，但由调用方先把归属表取出来，批量输出时不重复加锁</summary>
    internal static string NamesOf(Dictionary<int, List<Owner>> map, int passiveId, int kind)
    {
        List<Owner> list;
        if (map == null || !map.TryGetValue(passiveId, out list) || list == null) return "";
        var sb = new StringBuilder();
        int shown = 0, total = 0;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Kind != kind) continue;
            total++;
            if (shown >= 3) continue;
            if (shown > 0) sb.Append('、');
            sb.Append(list[i].Name);
            shown++;
        }
        if (total > shown) sb.Append(" 等 ").Append(total).Append(" 个");
        return sb.ToString();
    }

    /// <summary>某条被动的主归属档（人格 0 / 敌方 1 / BOSS 2）；没有归属返回 -1</summary>
    internal static int MainKind(int passiveId)
    {
        Dictionary<int, List<Owner>> map = Map();
        List<Owner> list;
        if (map == null || !map.TryGetValue(passiveId, out list) || list == null) return -1;
        /* 优先报 BOSS：一条被动同时被杂兵和 BOSS 带的时候，用户想知道的是那个 BOSS */
        bool foe = false;
        for (int i = 0; i < list.Count; i++)
        {
            if (list[i].Kind == KindBoss) return KindBoss;
            if (list[i].Kind == KindEnemy) foe = true;
        }
        return foe ? KindEnemy : (list.Count > 0 ? KindPersona : -1);
    }
}
