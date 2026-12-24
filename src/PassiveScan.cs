using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MirrorBoost;

/// <summary>
/// 「我方被动」采集：把我方单位身上已有的被动（被动 ID + 名称 + 描述 + 持有人格）记进 passives_seen.txt，
/// 配置台的「常驻与弱化」页直接列出这些被动让用户勾选，勾选写回 passive.&lt;ID&gt;=1。
/// </summary>
internal static class PassiveScan
{
    internal sealed class Entry
    {
        public int Id;
        public string Name = "";
        public string Desc = "";
        public readonly List<string> Owners = new List<string>();
    }

    private static readonly object Gate = new object();
    private static readonly Dictionary<int, Entry> _map = new Dictionary<int, Entry>();
    private static string _path = "";
    private static bool _suppress;   // 配置台点过「清空列表」后，本场战斗内不再回采

    public static void Init(string modDir)
    {
        try { _path = Path.Combine(modDir ?? "", "passives_seen.txt"); }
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
                    int id;
                    if (!int.TryParse(line.Substring(0, eq).Trim(), out id) || id < 0) continue;
                    string[] seg = line.Substring(eq + 1).Split('|');
                    var e = new Entry { Id = id };
                    if (seg.Length > 0) e.Name = seg[0].Trim();
                    if (seg.Length > 1) e.Desc = seg[1].Trim();
                    if (seg.Length > 2)
                    {
                        foreach (var o in seg[2].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            string n = o.Trim();
                            if (n.Length > 0 && !e.Owners.Contains(n)) e.Owners.Add(n);
                        }
                    }
                    _map[id] = e;
                }
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[MirrorBoost] 我方被动记录载入失败: " + ex.Message);
            }
        }
    }

    /* 名字/描述里带换行或竖线会把 txt 的行结构写坏（载入时被当成碎片丢掉），统一压平 */
    private static string Flat(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Replace('|', '│').Trim();
    }

    private static void Save()
    {
        try
        {
            if (string.IsNullOrEmpty(_path)) return;
            var sb = new StringBuilder();
            sb.AppendLine("# MirrorBoost 战斗内识别到的我方被动：被动ID=名称|描述|持有人格（自动生成）");
            lock (Gate)
            {
                var keys = new List<int>(_map.Keys);
                keys.Sort();
                foreach (var k in keys)
                {
                    var e = _map[k];
                    sb.Append(k).Append('=')
                      .Append(Flat(e.Name)).Append('|')
                      .Append(Flat(e.Desc)).Append('|')
                      .Append(Flat(string.Join(",", e.Owners)))
                      .AppendLine();
                }
            }
            File.WriteAllText(_path, sb.ToString(), Encoding.UTF8);
        }
        catch { }
    }

    /// <summary>配置台「清空列表」：清掉采集到的被动清单（配置里的 passive.* 由调用方决定是否清），本场战斗内不再回采</summary>
    public static void ClearAll()
    {
        lock (Gate) { _map.Clear(); _suppress = true; }
        Save();
    }

    /// <summary>进入新一场战斗时解除「清空后不回采」的抑制</summary>
    internal static void ResetSuppress()
    {
        lock (Gate) _suppress = false;
    }

    /// <summary>当前是否处于「清空后不回采」状态</summary>
    public static bool Suppressed
    {
        get { lock (Gate) return _suppress; }
    }

    /// <summary>战斗中采集：遍历我方（阵营 0）存活单位身上的被动</summary>
    internal static void Refresh(BattleObjectManager manager)
    {
        if (manager == null) return;
        // 配置台「清空列表」会连自动采集一起关掉：开关关了就一直不采，直到配置台重新打开
        if (!BoostConfig.PassiveScanEnabled) return;
        lock (Gate) { if (_suppress) return; }   // 本场已手动清空，不再回采
        bool changed = false;
        try
        {
            var list = manager.GetAliveList(false, (UNIT_FACTION)0);
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                BattleUnitModel unit = list[i];
                if (unit == null) continue;
                string owner = BoostUtil.NameOf(unit);
                if (string.IsNullOrEmpty(owner)) owner = BoostUtil.UnitIdOf(unit).ToString();

                var passives = unit.GetPassiveList();
                if (passives == null) continue;
                for (int j = 0; j < passives.Count; j++)
                {
                    var pm = passives[j];
                    if (pm == null) continue;
                    int id = -1;
                    string nm = "";
                    string desc = "";
                    try
                    {
                        var info = pm.ClassInfo;
                        if (info == null) continue;
                        id = info.id;
                        try { nm = info.GetName() ?? ""; } catch { }
                        try { desc = info.GetDesc() ?? ""; } catch { }
                    }
                    catch { continue; }
                    if (id < 0) continue;
                    if (nm.Length > 60) nm = nm.Substring(0, 60);
                    if (desc.Length > 200) desc = desc.Substring(0, 200);
                    desc = desc.Replace("\r", " ").Replace("\n", " ").Replace("|", "／");

                    lock (Gate)
                    {
                        Entry e;
                        if (!_map.TryGetValue(id, out e))
                        {
                            e = new Entry { Id = id };
                            _map[id] = e;
                            changed = true;
                        }
                        if (nm.Length > 0 && !string.Equals(e.Name, nm, StringComparison.Ordinal)) { e.Name = nm; changed = true; }
                        if (desc.Length > 0 && !string.Equals(e.Desc, desc, StringComparison.Ordinal)) { e.Desc = desc; changed = true; }
                        if (owner.Length > 0 && !e.Owners.Contains(owner)) { e.Owners.Add(owner); changed = true; }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("passive.scan.err", ex.GetType().Name + ":" + ex.Message);
        }
        if (changed) Save();
    }

    /// <summary>配置台用：我方被动清单 JSON</summary>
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
                sb.Append("{\"id\":").Append(e.Id)
                  .Append(",\"name\":\"").Append(WebServer.JsonEscape(e.Name))
                  .Append("\",\"desc\":\"").Append(WebServer.JsonEscape(e.Desc))
                  .Append("\",\"owners\":[");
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

/// <summary>
/// 给我方单位挂被动：每回合开始检查一遍，配置里有、单位身上没有就 AddPassive 挂上；
/// 已经挂着的跳过，所以不会重复叠加。受全局 persons 白名单与单条 passive.&lt;ID&gt;.persons 约束。
/// </summary>
internal static class BoostPassive
{
    internal static void Apply(BattleObjectManager manager)
    {
        if (manager == null) return;
        if (!BoostConfig.Enabled) return;
        int[] ids;
        try { ids = BoostConfig.PassiveSnapshot(); }
        catch { return; }
        if (ids == null || ids.Length == 0) return;

        int done = 0;
        try
        {
            var list = manager.GetAliveList(false, (UNIT_FACTION)0);
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                BattleUnitModel unit = list[i];
                if (unit == null) continue;
                bool globalPass = BoostUtil.PersonPass(unit, 0);
                string pname = BoostUtil.NameOf(unit);

                for (int k = 0; k < ids.Length; k++)
                {
                    int id = ids[k];
                    if (!BoostConfig.PassiveAllowed(id, pname, globalPass)) continue;
                    if (HasPassive(unit, id)) continue;
                    try
                    {
                        unit.AddPassive(id);
                        done++;
                        // 刚挂上的被动：立刻把它描述里依赖的关键字 buff 补到身上，别等下一回合
                        try { PassiveDeps.ForUnit(unit, id); } catch { }
                        if (done <= 8)
                            Diag.Log("passive.apply", $"uid={BoostUtil.UnitIdOf(unit)} passive={id} person={pname}");
                    }
                    catch (Exception ex)
                    {
                        Diag.Log("passive.err", $"uid={BoostUtil.UnitIdOf(unit)} passive={id} {ex.GetType().Name}:{ex.Message}");
                    }
                }
            }
            if (done > 0)
                Plugin.Logger?.LogInfo($"[MirrorBoost] 我方被动已挂 回合={BoostRound.Round} 次数={done}");
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning("[MirrorBoost] 我方被动挂载失败: " + ex.Message);
        }
    }

    /// <summary>单位身上是否已经有这条被动（按 PassiveStaticData.id 判重，包含未激活的被动）</summary>
    internal static bool HasPassive(BattleUnitModel unit, int id)
    {
        try
        {
            var passives = unit.GetPassiveList();
            if (passives == null) return false;
            for (int i = 0; i < passives.Count; i++)
            {
                var pm = passives[i];
                if (pm == null) continue;
                try
                {
                    var info = pm.ClassInfo;
                    if (info != null && info.id == id) return true;
                }
                catch { }
            }
        }
        catch { }
        return false;
    }
}

/* ---------------- 采集 + 挂载触发 ---------------- */

[HarmonyLib.HarmonyPatch(typeof(BattleObjectManager), "OnRoundStart_Model_Before",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_PassiveRound
{
    private static void Postfix(BattleObjectManager __instance)
    {
        try { PassiveScan.Refresh(__instance); } catch { }
        try { BoostPassive.Apply(__instance); } catch { }
        try { PassiveDeps.Apply(__instance); } catch { }
    }
}
