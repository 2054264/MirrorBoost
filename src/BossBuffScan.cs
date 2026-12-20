using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MirrorBoost;

/// <summary>
/// 采集「对面 BOSS 身上已经存在的 buff」：主关键字、显示名、当前层数、原版上限、出现的 BOSS。
/// 配置台的「BOSS 已有 buff」页直接列出这些 buff 让用户逐条设上限，
/// 上限写回 custom.&lt;关键字&gt;.boss，只作用于 BOSS 档。
/// </summary>
internal static class BossBuffScan
{
    internal sealed class Entry
    {
        public int Keyword;
        public string EnumName = "";
        public string DisplayName = "";
        public int Vanila;
        public int Stack;
        public readonly List<string> Owners = new List<string>();
    }

    private static readonly object Gate = new object();
    private static readonly Dictionary<int, Entry> _map = new Dictionary<int, Entry>();
    /// <summary>本场战斗出现过的 BOSS 名；用来判断条目是不是「当前这场」的，本场里没有的 BOSS 的 buff 会被丢掉</summary>
    private static readonly HashSet<string> _battleBosses = new HashSet<string>();
    private static string _path = "";

    public static void Init(string modDir)
    {
        try
        {
            _path = Path.Combine(modDir ?? "", "boss_buffs_seen.txt");
        }
        catch { _path = ""; }
        Load();
    }

    private static void Load()
    {
        lock (Gate)
        {
            _map.Clear();
            try
            {
                if (string.IsNullOrEmpty(_path) || !File.Exists(_path)) return;
                foreach (var raw in File.ReadAllLines(_path))
                {
                    string line = (raw ?? "").Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    int kw;
                    if (!int.TryParse(line.Substring(0, eq).Trim(), out kw) || kw < 0) continue;
                    string[] seg = line.Substring(eq + 1).Split('|');
                    var e = new Entry { Keyword = kw };
                    if (seg.Length > 0) e.EnumName = seg[0].Trim();
                    if (seg.Length > 1) e.DisplayName = seg[1].Trim();
                    if (seg.Length > 2) int.TryParse(seg[2].Trim(), out e.Vanila);
                    if (seg.Length > 3)
                    {
                        foreach (var o in seg[3].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string name = o.Trim();
                            if (name.Length > 0 && !e.Owners.Contains(name)) e.Owners.Add(name);
                        }
                    }
                    if (e.EnumName.Length == 0) e.EnumName = BoostDot.KeywordName(kw);
                    _map[kw] = e;
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[MirrorBoost] BOSS buff 记录载入失败: " + ex.Message);
            }
        }
    }

    private static void Save()
    {
        try
        {
            if (string.IsNullOrEmpty(_path)) return;
            var sb = new StringBuilder();
            sb.AppendLine("# MirrorBoost 战斗内识别到的 BOSS buff：关键字=枚举名|显示名|原版上限|出现的BOSS（自动生成）");
            lock (Gate)
            {
                var keys = new List<int>(_map.Keys);
                keys.Sort();
                foreach (var k in keys)
                {
                    var e = _map[k];
                    sb.Append(k).Append('=')
                      .Append(e.EnumName).Append('|')
                      .Append(e.DisplayName).Append('|')
                      .Append(e.Vanila).Append('|')
                      .Append(string.Join(",", e.Owners))
                      .AppendLine();
                }
            }
            File.WriteAllText(_path, sb.ToString(), Encoding.UTF8);
        }
        catch { }
    }

    /// <summary>配置台手动清空后置位：本场战斗内不再采集，免得清完下一轮又原地长回来；进新战斗自动解除</summary>
    private static bool _suppressRefresh;

    /// <summary>
    /// 进入新一场战斗时清空：列表只反映「当前这场战斗」的 BOSS。
    /// 上一场那些已经不在场的 BOSS 留下的 buff 会在这里被丢掉，避免列表越堆越乱找不到。
    /// </summary>
    internal static void ResetForNewBattle()
    {
        ClearAllCore();
        lock (Gate) { _suppressRefresh = false; }
    }

    /// <summary>配置台「清空列表」：清空采集列表，并让本场战斗内不再自动采集</summary>
    public static void ClearAll()
    {
        ClearAllCore();
        lock (Gate) { _suppressRefresh = true; }
    }

    private static void ClearAllCore()
    {
        lock (Gate) { _map.Clear(); _battleBosses.Clear(); }
        Save();
    }

    /// <summary>战斗中采集：遍历敌方单位里判定为 BOSS 的，取其身上全部 buff</summary>
    internal static void Refresh(BattleObjectManager manager)
    {
        if (manager == null) return;
        bool changed = false;
        lock (Gate) { if (_suppressRefresh) return; }   // 本场已手动清空，不再回采
        try
        {
            // 阵营枚举值未在本机程序集里确认，两侧都扫一遍，只认 IsBoss 的单位
            for (int f = 0; f <= 1; f++)
            {
            var list = manager.GetAliveList(false, (UNIT_FACTION)f);
            if (list == null) continue;
            for (int i = 0; i < list.Count; i++)
            {
                BattleUnitModel unit = list[i];
                if (unit == null) continue;
                if (!BoostDot.IsBoss(unit)) continue;
                string owner = BoostUtil.NameOf(unit);
                if (string.IsNullOrEmpty(owner)) owner = BoostUtil.UnitIdOf(unit).ToString();
                lock (Gate)
                {
                    if (owner.Length > 0 && _battleBosses.Add(owner)) changed = true;
                }

                var buffs = unit.GetBuffAll();
                if (buffs == null) continue;
                for (int j = 0; j < buffs.Count; j++)
                {
                    var info = buffs[j];
                    if (info == null) continue;
                    int kw;
                    try { kw = (int)info.GetKeyword(); }
                    catch { continue; }
                    if (kw < 0) continue;

                    // 顺手把这条 buff 的游戏图标导出来（配置台按关键字取图）
                    try { BuffIconExport.Ensure(kw, info.GetIconSprite()); }
                    catch { }

                    string ename = BoostDot.KeywordName(kw);
                    string dname = "";
                    int stack = 0;
                    int vanila = 0;
                    try { dname = info.GetName(); } catch { }
                    try { stack = info.GetStack(); } catch { }
                    try { vanila = info.GetVanilaMaxStack(); } catch { }

                    lock (Gate)
                    {
                        Entry e;
                        if (!_map.TryGetValue(kw, out e))
                        {
                            e = new Entry { Keyword = kw, EnumName = ename };
                            _map[kw] = e;
                            changed = true;
                        }
                        if (e.EnumName.Length == 0 && ename.Length > 0) { e.EnumName = ename; changed = true; }
                        if (dname.Length > 0 && !string.Equals(e.DisplayName, dname, StringComparison.Ordinal)) { e.DisplayName = dname; changed = true; }
                        if (e.Vanila != vanila) { e.Vanila = vanila; changed = true; }
                        if (e.Stack != stack) { e.Stack = stack; changed = true; }
                        if (owner.Length > 0 && !e.Owners.Contains(owner)) { e.Owners.Add(owner); changed = true; }
                    }
                }
            }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("boss.buff.err", ex.GetType().Name + ":" + ex.Message);
        }

        // 兜底：本场已经识别到 BOSS 时，把「本场没有的 BOSS」留下的条目清掉，别让旧数据堵着列表
        try
        {
            lock (Gate)
            {
                if (_battleBosses.Count > 0)
                {
                    var dead = new List<int>();
                    foreach (var kv in _map)
                    {
                        bool alive = false;
                        for (int i = 0; i < kv.Value.Owners.Count; i++)
                        {
                            if (_battleBosses.Contains(kv.Value.Owners[i])) { alive = true; break; }
                        }
                        if (!alive) dead.Add(kv.Key);
                    }
                    for (int i = 0; i < dead.Count; i++)
                    {
                        _map.Remove(dead[i]);
                        changed = true;
                    }
                }
            }
        }
        catch { }

        if (changed) Save();
    }

    /// <summary>配置台用：BOSS 已有 buff 的 JSON 列表</summary>
    public static string BuildJson()
    {
        lock (Gate)
        {
            var keys = new List<int>(_map.Keys);
            keys.Sort();
            var sb = new StringBuilder("[");
            for (int i = 0; i < keys.Count; i++)
            {
                var e = _map[keys[i]];
                if (i > 0) sb.Append(',');
                sb.Append("{\"kw\":").Append(e.Keyword)
                  .Append(",\"enum\":\"").Append(WebServer.JsonEscape(e.EnumName))
                  .Append("\",\"name\":\"").Append(WebServer.JsonEscape(e.DisplayName))
                  .Append("\",\"stack\":").Append(e.Stack)
                  .Append(",\"vanila\":").Append(e.Vanila)
                  .Append(",\"icon\":").Append(BuffIconExport.HasIcon(e.Keyword) ? 1 : 0)
                  .Append(",\"owners\":[");
                for (int j = 0; j < e.Owners.Count; j++)
                {
                    if (j > 0) sb.Append(',');
                    sb.Append('"').Append(WebServer.JsonEscape(e.Owners[j])).Append('"');
                }
                sb.Append("]}");
            }
            sb.Append(']');
            return sb.ToString();
        }
    }
}

/* ---------------- 采集触发 ---------------- */

[HarmonyLib.HarmonyPatch(typeof(BattleObjectManager), "OnRoundStart_Model_Before",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_BossBuffScanRound
{
    private static void Postfix(BattleObjectManager __instance)
    {
        try { BossBuffScan.Refresh(__instance); }
        catch { }
    }
}

[HarmonyLib.HarmonyPatch(typeof(BattleObjectManager), "OnBattleStart_Model",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_BossBuffScanBattle
{
    private static void Postfix(BattleObjectManager __instance)
    {
        try
        {
            // 新战斗开头先作废上一场的记录，只留本场 BOSS
            BossBuffScan.ResetForNewBattle();
            PassiveScan.ResetSuppress();
            BossBuffScan.Refresh(__instance);
        }
        catch { }
    }
}
