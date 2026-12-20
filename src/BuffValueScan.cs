using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MirrorBoost;

/// <summary>
/// 「我方 buff 数值」：不改被动，直接作用在 buff 本身。
/// 两条通路：
///   1) 施加时给多少层：拦住 BattleUnitModel.AddBuff_NonGiver / AddBuff_Giver，只改我方收 buff 的那一侧。
///      配置 stack.关键字=层数（覆盖式：补到目标层数，已经够了就不再叠加）。
///   2) 这条 buff 的某项能力给多少数值：BuffModel.GetAbilities() 拿到 BuffAbility 列表，
///      逐个写 value。配置 val.关键字.能力序号=数值。
/// 每回合开始复核一次，层数刷新 / buff 重建后自动重新压上。
/// </summary>
internal static class BuffValueScan
{
    internal sealed class Ability
    {
        /// <summary>能力名（BuffAbility.ability）</summary>
        public string Name = "";
        /// <summary>第一次见到的原版数值，之后不再被自己改动的值污染</summary>
        public float Orig;
        public bool HasOrig;
        /// <summary>本回合读到的当前数值</summary>
        public float Cur;
    }

    internal sealed class Entry
    {
        public int Kw;
        public string EnumName = "";
        public string DisplayName = "";
        public int Stack;
        public readonly List<string> Owners = new List<string>();
        public readonly List<Ability> Abilities = new List<Ability>();
    }

    /// <summary>key = 关键字 * Slot + 能力序号</summary>
    private const int Slot = 1000;

    private static readonly object Gate = new object();
    private static readonly Dictionary<int, Entry> _map = new Dictionary<int, Entry>();
    /// <summary>施加层数覆盖：关键字 -> 目标层数</summary>
    private static readonly Dictionary<int, int> _stackCfg = new Dictionary<int, int>();
    /// <summary>能力数值覆盖：关键字*Slot+序号 -> 数值</summary>
    private static readonly Dictionary<long, float> _valCfg = new Dictionary<long, float>();
    private static readonly HashSet<string> _battleOwners = new HashSet<string>();
    private static bool _suppressRefresh;
    private static string _seenPath = "";
    private static string _cfgPath = "";

    internal static void Init(string modDir)
    {
        try
        {
            string dir = modDir ?? "";
            _seenPath = Path.Combine(dir, "buff_values_seen.txt");
            _cfgPath = Path.Combine(dir, "buff_values.txt");
        }
        catch { _seenPath = ""; _cfgPath = ""; }
        LoadSeen();
        LoadCfg();
    }

    /* ---------------- 我方判定 ---------------- */

    /// <summary>是否我方单位（敌方 faction 为 1，反推最稳）</summary>
    internal static bool IsMine(BattleUnitModel unit)
    {
        if (unit == null) return false;
        try
        {
            if (unit.GetOpponentFaction() == (UNIT_FACTION)1) return true;
        }
        catch { }
        try
        {
            if (unit.IsFactionAlsoNotAssistance((UNIT_FACTION)0)) return true;
        }
        catch { }
        return false;
    }

    /* ---------------- 采集 ---------------- */

    /// <summary>进入新战斗：只留本场的记录</summary>
    internal static void ResetForNewBattle()
    {
        lock (Gate)
        {
            _map.Clear();
            _battleOwners.Clear();
            _suppressRefresh = false;
        }
        SaveSeen();
    }

    /// <summary>配置台清空列表：清采集结果，本场不再回采</summary>
    internal static void ClearAll()
    {
        lock (Gate)
        {
            _map.Clear();
            _battleOwners.Clear();
            _suppressRefresh = true;
        }
        SaveSeen();
    }

    /// <summary>清空列表并丢弃所有覆盖配置</summary>
    internal static void ClearAllAndCfg()
    {
        lock (Gate)
        {
            _stackCfg.Clear();
            _valCfg.Clear();
        }
        ClearAll();
        SaveCfg();
    }

    internal static void ResetSuppress()
    {
        lock (Gate) { _suppressRefresh = false; }
    }

    /// <summary>战斗中采集我方单位身上每条 buff 的能力清单</summary>
    internal static void Refresh(BattleObjectManager manager)
    {
        if (manager == null) return;
        lock (Gate) { if (_suppressRefresh) return; }
        bool changed = false;
        try
        {
            var list = manager.GetAliveList(false, (UNIT_FACTION)0);
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                BattleUnitModel unit = list[i];
                if (unit == null) continue;
                if (!IsMine(unit)) continue;

                string owner = BoostUtil.NameOf(unit);
                if (string.IsNullOrEmpty(owner)) owner = BoostUtil.UnitIdOf(unit).ToString();
                lock (Gate)
                {
                    if (owner.Length > 0 && _battleOwners.Add(owner)) changed = true;
                }

                BuffDetail detail = null;
                try { detail = unit._buffDetail; } catch { }
                if (detail == null) continue;

                Il2CppSystem.Collections.Generic.List<BuffModel> models = null;
                try { models = detail.GetActivatedBuffModelAll(); } catch { }
                if (models == null) continue;

                for (int m = 0; m < models.Count; m++)
                {
                    BuffModel model = models[m];
                    if (model == null) continue;
                    int kw = -1;
                    try { kw = (int)model.GetMainKeyword(); } catch { continue; }
                    if (kw < 0) continue;

                    int stack = 0;
                    try { stack = model.GetCurrentStack(); } catch { }

                    BuffInfo info = null;
                    try { info = model.GetBuffInfo(0); } catch { }
                    string dname = "";
                    try { if (info != null) dname = info.GetName(); } catch { }
                    try { if (info != null) BuffIconExport.Ensure(kw, info.GetIconSprite()); } catch { }

                    Il2CppSystem.Collections.Generic.List<BuffAbility> abs = null;
                    try { abs = model.GetAbilities(); } catch { }

                    string ename = BoostDot.KeywordName(kw);
                    lock (Gate)
                    {
                        Entry e;
                        if (!_map.TryGetValue(kw, out e))
                        {
                            e = new Entry { Kw = kw, EnumName = ename };
                            _map[kw] = e;
                            changed = true;
                        }
                        if (e.EnumName.Length == 0 && ename.Length > 0) { e.EnumName = ename; changed = true; }
                        if (dname.Length > 0 && !string.Equals(e.DisplayName, dname, StringComparison.Ordinal)) { e.DisplayName = dname; changed = true; }
                        if (e.Stack != stack) { e.Stack = stack; changed = true; }
                        if (owner.Length > 0 && !e.Owners.Contains(owner)) { e.Owners.Add(owner); changed = true; }

                        if (abs != null)
                        {
                            // 能力按序号对齐；首次见到的值记为原版，往后只更新当前值
                            if (e.Abilities.Count != abs.Count)
                            {
                                while (e.Abilities.Count < abs.Count) e.Abilities.Add(new Ability());
                                while (e.Abilities.Count > abs.Count) e.Abilities.RemoveAt(e.Abilities.Count - 1);
                                changed = true;
                            }
                            for (int a = 0; a < abs.Count; a++)
                            {
                                BuffAbility ab = abs[a];
                                if (ab == null) continue;
                                var slot = e.Abilities[a];
                                string aname = "";
                                float aval = 0f;
                                try { aname = ab._name; } catch { }
                                try { aval = ab._value; } catch { }
                                if (!string.Equals(slot.Name, aname, StringComparison.Ordinal))
                                {
                                    slot.Name = aname ?? "";
                                    changed = true;
                                }
                                if (!slot.HasOrig)
                                {
                                    slot.Orig = aval;
                                    slot.HasOrig = true;
                                    changed = true;
                                }
                                if (Math.Abs(slot.Cur - aval) > 0.0001f)
                                {
                                    slot.Cur = aval;
                                    changed = true;
                                }
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("buffvalue.scan.err", ex.GetType().Name + ":" + ex.Message);
        }

        if (changed) SaveSeen();
    }

    /* ---------------- 改写 ---------------- */

    /// <summary>施加层数覆盖：只改我方收 buff 的那一侧，返回真正要加进去的层数</summary>
    internal static int RewriteStack(BattleUnitModel receiver, int kw, int stack)
    {
        if (receiver == null) return stack;
        if (!IsMine(receiver)) return stack;
        int target;
        lock (Gate) { if (!_stackCfg.TryGetValue(kw, out target)) return stack; }
        if (target < 0) return stack;
        try
        {
            BuffDetail detail = receiver._buffDetail;
            int cur = 0;
            if (detail != null) cur = detail.GetActivatedBuffStack((BUFF_UNIQUE_KEYWORD)kw, false);
            int add = target - cur;
            if (add < 0) add = 0;
            return add;
        }
        catch
        {
            return stack;
        }
    }

    /// <summary>把我方单位身上 buff 的能力数值按配置压一遍</summary>
    internal static void Apply(BattleUnitModel unit)
    {
        if (unit == null || !IsMine(unit)) return;
        try
        {
            BuffDetail detail = unit._buffDetail;
            if (detail == null) return;
            Il2CppSystem.Collections.Generic.List<BuffModel> models = detail.GetActivatedBuffModelAll();
            if (models == null) return;
            for (int m = 0; m < models.Count; m++)
            {
                BuffModel model = models[m];
                if (model == null) continue;
                int kw;
                try { kw = (int)model.GetMainKeyword(); } catch { continue; }
                if (kw < 0) continue;
                Il2CppSystem.Collections.Generic.List<BuffAbility> abs;
                try { abs = model.GetAbilities(); } catch { continue; }
                if (abs == null) continue;
                for (int a = 0; a < abs.Count; a++)
                {
                    BuffAbility ab = abs[a];
                    if (ab == null) continue;
                    float v;
                    lock (Gate)
                    {
                        if (!_valCfg.TryGetValue((long)kw * Slot + a, out v)) continue;
                    }
                    try { ab._value = v; } catch { }
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("buffvalue.apply.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    /// <summary>战斗中整场压一遍（RoundStart / BattleStart 用）</summary>
    internal static void ApplyAll(BattleObjectManager manager)
    {
        if (manager == null) return;
        try
        {
            var list = manager.GetAliveList(false, (UNIT_FACTION)0);
            if (list == null) return;
            for (int i = 0; i < list.Count; i++) Apply(list[i]);
        }
        catch (Exception ex)
        {
            Diag.Log("buffvalue.applyall.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    /* ---------------- 配置 ---------------- */

    /// <summary>配置文本整份覆盖：每行 stack.关键字=层数 或 val.关键字.序号=数值</summary>
    internal static bool ApplyCfgLines(string text)
    {
        var ns = new Dictionary<int, int>();
        var nv = new Dictionary<long, float>();
        try
        {
            if (!string.IsNullOrEmpty(text))
            {
                foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
                {
                    string line = (raw ?? "").Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    string[] seg = key.Split('.');
                    if (seg.Length == 2 && seg[0].Equals("stack", StringComparison.OrdinalIgnoreCase))
                    {
                        int kw, n;
                        if (!int.TryParse(seg[1], out kw) || kw < 0) continue;
                        if (!int.TryParse(val, out n)) continue;
                        ns[kw] = n;
                    }
                    else if (seg.Length == 3 && seg[0].Equals("val", StringComparison.OrdinalIgnoreCase))
                    {
                        int kw, idx;
                        float f;
                        if (!int.TryParse(seg[1], out kw) || kw < 0) continue;
                        if (!int.TryParse(seg[2], out idx) || idx < 0) continue;
                        if (!float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) continue;
                        nv[(long)kw * Slot + idx] = f;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("buffvalue.cfg.err", ex.GetType().Name + ":" + ex.Message);
            return false;
        }
        lock (Gate)
        {
            _stackCfg.Clear();
            foreach (var kv in ns) _stackCfg[kv.Key] = kv.Value;
            _valCfg.Clear();
            foreach (var kv in nv) _valCfg[kv.Key] = kv.Value;
        }
        SaveCfg();
        return true;
    }

    private static void LoadCfg()
    {
        try
        {
            if (string.IsNullOrEmpty(_cfgPath) || !File.Exists(_cfgPath)) return;
            string all = File.ReadAllText(_cfgPath, Encoding.UTF8);
            var ns = new Dictionary<int, int>();
            var nv = new Dictionary<long, float>();
            foreach (var raw in all.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string line = (raw ?? "").Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim();
                string val = line.Substring(eq + 1).Trim();
                string[] seg = key.Split('.');
                if (seg.Length == 2 && seg[0].Equals("stack", StringComparison.OrdinalIgnoreCase))
                {
                    int kw, n;
                    if (!int.TryParse(seg[1], out kw) || kw < 0) continue;
                    if (!int.TryParse(val, out n)) continue;
                    ns[kw] = n;
                }
                else if (seg.Length == 3 && seg[0].Equals("val", StringComparison.OrdinalIgnoreCase))
                {
                    int kw, idx;
                    float f;
                    if (!int.TryParse(seg[1], out kw) || kw < 0) continue;
                    if (!int.TryParse(seg[2], out idx) || idx < 0) continue;
                    if (!float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) continue;
                    nv[(long)kw * Slot + idx] = f;
                }
            }
            lock (Gate)
            {
                _stackCfg.Clear();
                foreach (var kv in ns) _stackCfg[kv.Key] = kv.Value;
                _valCfg.Clear();
                foreach (var kv in nv) _valCfg[kv.Key] = kv.Value;
            }
        }
        catch (Exception ex)
        {
            Diag.Log("buffvalue.cfgload.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    private static void SaveCfg()
    {
        try
        {
            if (string.IsNullOrEmpty(_cfgPath)) return;
            var sb = new StringBuilder();
            sb.AppendLine("# MirrorBoost 我方 buff 数值覆盖（自动生成，可直接编辑）");
            sb.AppendLine("# stack.关键字=层数       这类 buff 施加到我方时补到多少层");
            sb.AppendLine("# val.关键字.序号=数值    这条 buff 第几项能力给多少数值");
            lock (Gate)
            {
                var ks = new List<int>(_stackCfg.Keys);
                ks.Sort();
                foreach (var k in ks)
                {
                    sb.Append("stack.").Append(k).Append('=').Append(_stackCfg[k]).AppendLine();
                }
                var vs = new List<long>(_valCfg.Keys);
                vs.Sort();
                foreach (var k in vs)
                {
                    sb.Append("val.").Append(k / Slot).Append('.').Append(k % Slot).Append('=')
                      .Append(_valCfg[k].ToString("0.####", CultureInfo.InvariantCulture)).AppendLine();
                }
            }
            File.WriteAllText(_cfgPath, sb.ToString(), Encoding.UTF8);
        }
        catch { }
    }

    internal static string DumpCfg()
    {
        var sb = new StringBuilder();
        lock (Gate)
        {
            var ks = new List<int>(_stackCfg.Keys);
            ks.Sort();
            foreach (var k in ks) sb.Append("stack.").Append(k).Append('=').Append(_stackCfg[k]).Append('\n');
            var vs = new List<long>(_valCfg.Keys);
            vs.Sort();
            foreach (var k in vs)
            {
                sb.Append("val.").Append(k / Slot).Append('.').Append(k % Slot).Append('=')
                  .Append(_valCfg[k].ToString("0.####", CultureInfo.InvariantCulture)).Append('\n');
            }
        }
        return sb.ToString();
    }

    /* ---------------- 采集表持久化 ---------------- */

    private static void LoadSeen()
    {
        lock (Gate) { _map.Clear(); _battleOwners.Clear(); }
        try
        {
            if (string.IsNullOrEmpty(_seenPath) || !File.Exists(_seenPath)) return;
            string all = File.ReadAllText(_seenPath, Encoding.UTF8);
            foreach (var raw in all.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string line = (raw ?? "").Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                int kw;
                if (!int.TryParse(line.Substring(0, eq).Trim(), out kw) || kw < 0) continue;
                string[] seg = line.Substring(eq + 1).Split('|');
                var e = new Entry { Kw = kw };
                if (seg.Length > 0) e.EnumName = seg[0].Trim();
                if (seg.Length > 1) e.DisplayName = seg[1].Trim();
                if (seg.Length > 2) int.TryParse(seg[2].Trim(), out e.Stack);
                if (seg.Length > 3)
                {
                    foreach (var o in seg[3].Split(new[] { '@' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string nm = o.Trim();
                        if (nm.Length > 0 && !e.Owners.Contains(nm)) e.Owners.Add(nm);
                    }
                }
                if (seg.Length > 4 && seg[4].Trim().Length > 0)
                {
                    foreach (var a in seg[4].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        string[] f = a.Split('~');
                        var ab = new Ability();
                        if (f.Length > 0) ab.Name = f[0].Trim();
                        float orig;
                        if (f.Length > 1 && float.TryParse(f[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out orig))
                        {
                            ab.Orig = orig;
                            ab.HasOrig = true;
                            ab.Cur = orig;
                        }
                        e.Abilities.Add(ab);
                    }
                }
                if (e.EnumName.Length == 0) e.EnumName = BoostDot.KeywordName(kw);
                lock (Gate) { _map[kw] = e; }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("buffvalue.seenload.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    private static void SaveSeen()
    {
        try
        {
            if (string.IsNullOrEmpty(_seenPath)) return;
            var sb = new StringBuilder();
            sb.AppendLine("# MirrorBoost 我方 buff 数值采集（自动生成）：关键字=枚举名|显示名|当前层数|持有者(@分隔)|能力(名称~原版值，逗号分隔)");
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
                      .Append(e.Stack).Append('|')
                      .Append(string.Join("@", e.Owners)).Append('|');
                    for (int i = 0; i < e.Abilities.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        var ab = e.Abilities[i];
                        sb.Append(ab.Name).Append('~')
                          .Append(ab.Orig.ToString("0.####", CultureInfo.InvariantCulture));
                    }
                    sb.AppendLine();
                }
            }
            File.WriteAllText(_seenPath, sb.ToString(), Encoding.UTF8);
        }
        catch { }
    }

    /* ---------------- 给配置台的 JSON ---------------- */

    internal static string BuildJson()
    {
        lock (Gate)
        {
            var keys = new List<int>(_map.Keys);
            keys.Sort();
            var sb = new StringBuilder("[");
            bool first = true;
            for (int i = 0; i < keys.Count; i++)
            {
                var e = _map[keys[i]];
                if (!first) sb.Append(',');
                first = false;
                int stackCfg;
                bool hasStack = _stackCfg.TryGetValue(e.Kw, out stackCfg);
                sb.Append("{\"kw\":").Append(e.Kw)
                  .Append(",\"enum\":\"").Append(WebServer.JsonEscape(e.EnumName))
                  .Append("\",\"name\":\"").Append(WebServer.JsonEscape(e.DisplayName))
                  .Append("\",\"stack\":").Append(e.Stack)
                  .Append(",\"icon\":").Append(BuffIconExport.HasIcon(e.Kw) ? 1 : 0)
                  .Append(",\"stackCfg\":").Append(hasStack ? stackCfg.ToString(CultureInfo.InvariantCulture) : "null")
                  .Append(",\"owners\":[");
                for (int j = 0; j < e.Owners.Count; j++)
                {
                    if (j > 0) sb.Append(',');
                    sb.Append('"').Append(WebServer.JsonEscape(e.Owners[j])).Append('"');
                }
                sb.Append("],\"abil\":[");
                for (int a = 0; a < e.Abilities.Count; a++)
                {
                    var ab = e.Abilities[a];
                    if (a > 0) sb.Append(',');
                    float cfgV;
                    bool hasCfg = _valCfg.TryGetValue((long)e.Kw * Slot + a, out cfgV);
                    sb.Append("{\"i\":").Append(a)
                      .Append(",\"n\":\"").Append(WebServer.JsonEscape(ab.Name))
                      .Append("\",\"orig\":").Append((ab.HasOrig ? ab.Orig : 0f).ToString("0.####", CultureInfo.InvariantCulture))
                      .Append(",\"cur\":").Append(ab.Cur.ToString("0.####", CultureInfo.InvariantCulture))
                      .Append(",\"cfg\":").Append(hasCfg ? cfgV.ToString("0.####", CultureInfo.InvariantCulture) : "null")
                      .Append('}');
                }
                sb.Append("]}");
            }
            sb.Append(']');
            return sb.ToString();
        }
    }
}

/* ---------------- 拦截施加层数 ---------------- */

[HarmonyLib.HarmonyPatch(typeof(BattleUnitModel), "AddBuff_NonGiver")]
internal static class Patch_BuffValueStackNonGiver
{
    private static void Prefix(BattleUnitModel __instance, BUFF_UNIQUE_KEYWORD keyword, ref int stack)
    {
        try { stack = BuffValueScan.RewriteStack(__instance, (int)keyword, stack); }
        catch { }
    }
}

[HarmonyLib.HarmonyPatch(typeof(BattleUnitModel), "AddBuff_Giver")]
internal static class Patch_BuffValueStackGiver
{
    private static void Prefix(BattleUnitModel __instance, BUFF_UNIQUE_KEYWORD keyword, ref int stack)
    {
        try { stack = BuffValueScan.RewriteStack(__instance, (int)keyword, stack); }
        catch { }
    }
}

/* ---------------- 每回合复核 ---------------- */

[HarmonyLib.HarmonyPatch(typeof(BattleObjectManager), "OnRoundStart_Model_Before",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_BuffValueRound
{
    private static void Postfix(BattleObjectManager __instance)
    {
        try
        {
            BuffValueScan.Refresh(__instance);
            BuffValueScan.ApplyAll(__instance);
        }
        catch { }
    }
}

[HarmonyLib.HarmonyPatch(typeof(BattleObjectManager), "OnBattleStart_Model",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_BuffValueBattle
{
    private static void Postfix(BattleObjectManager __instance)
    {
        try
        {
            BuffValueScan.ResetForNewBattle();
            BuffValueScan.Refresh(__instance);
            BuffValueScan.ApplyAll(__instance);
        }
        catch { }
    }
}
