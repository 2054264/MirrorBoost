using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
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
        /// <summary>能力名（BuffAbility.ability）；游戏数据里很多条目为空</summary>
        public string Name = "";
        /// <summary>名字为空时的替代标识：_keyString → _mainKeyword → _abilityFullString</summary>
        public string Key = "";
        /// <summary>诊断用：_keyDesc 原文</summary>
        public string KeyDesc = "";
        /// <summary>Lang/BuffAbilities.json 里该 key 对应的中文效果模板（含 {0} 占位）</summary>
        public string Tpl = "";
        /// <summary>诊断用：_integerValue / _coinType</summary>
        public int IntVal;
        public int Coin;
        /// <summary>第一次见到的原版数值，之后不再被自己改动的值污染</summary>
        public float Orig;
        public bool HasOrig;
        /// <summary>本回合读到的当前数值</summary>
        public float Cur;
    }

    internal sealed class Entry
    {
        public int Kw;
        /// <summary>0 = 我方，1 = 敌方</summary>
        public int Side;
        public string EnumName = "";
        public string DisplayName = "";
        public int Stack;
        /// <summary>敌方专属：这条 buff 是敌人自己给自己上的（不是我方施加的），配置台默认不列</summary>
        public bool SelfCast;
        /// <summary>施加者名字，诊断用</summary>
        public string Giver = "";
        public readonly List<string> Owners = new List<string>();
        public readonly List<Ability> Abilities = new List<Ability>();
    }

    /// <summary>key = 关键字 * Slot + 能力序号</summary>
    private const int Slot = 1000;

    /// <summary>侧位跨度：采集表 / 配置表的 key 一律折成 关键字*2+侧位，同一条 buff 在两边互不覆盖</summary>
    private const int SideSpan = 2;
    /// <summary>0 = 我方</summary>
    internal const int SideMine = 0;
    /// <summary>1 = 敌方</summary>
    internal const int SideFoe = 1;
    internal static int KeyOf(int kw, int side) { return kw * SideSpan + (side == SideFoe ? 1 : 0); }
    internal static int KwOf(int key) { return key / SideSpan; }
    internal static int SideOfKey(int key) { return key % SideSpan; }
    /// <summary>配置文本里的前缀：我方不带前缀，敌方带 foe.</summary>
    private static string CfgPrefix(int side) { return side == SideFoe ? "foe." : ""; }

    private static readonly object Gate = new object();
    private static readonly Dictionary<int, Entry> _map = new Dictionary<int, Entry>();
    /// <summary>施加层数覆盖：关键字 -> 目标层数</summary>
    private static readonly Dictionary<int, int> _stackCfg = new Dictionary<int, int>();
    /// <summary>能力数值覆盖：关键字*Slot+序号 -> 数值</summary>
    private static readonly Dictionary<long, float> _valCfg = new Dictionary<long, float>();
    private static readonly HashSet<string> _battleOwners = new HashSet<string>();
    /// <summary>本场已手动清空：按侧分开停采，清我方不该连敌方一起停</summary>
    private static bool _suppressMine;
    private static bool _suppressFoe;
    private static string _seenPath = "";
    private static string _foeSeenPath = "";
    private static string _cfgPath = "";
    /// <summary>敌方自带 buff 名单（不是我方施加的），这些条目不进「敌方持有的我方 buff」</summary>
    private static string _foeSelfPath = "";
    private static readonly HashSet<int> _foeSelf = new HashSet<int>();
    /// <summary>本轮扫描的施加者统计：key -> [总实例数, 敌人自施实例数]</summary>
    private static readonly Dictionary<int, int[]> _selfStat = new Dictionary<int, int[]>();

    /// <summary>BuffAbilities.json：能力 key -> 中文效果模板（{0} 为数值占位）</summary>
    private static readonly Dictionary<string, string> _abilLoc = new Dictionary<string, string>(StringComparer.Ordinal);
    private static bool _abilLocTried;
    private static bool _abilLocLoading;
    /// <summary>Bufs.json：buff 枚举名 -> 官方完整说明（能力项标识翻不出中文时靠它讲清楚这条 buff 干什么）</summary>
    private static readonly Dictionary<string, string> _buffLoc = new Dictionary<string, string>(StringComparer.Ordinal);
    /// <summary>Bufs.json：buff 枚举名 -> 官方中文名（游戏内取不到名字时靠这个，别让配置台只剩增强标识）</summary>
    private static readonly Dictionary<string, string> _buffCn = new Dictionary<string, string>(StringComparer.Ordinal);

    internal static void Init(string modDir)
    {
        try
        {
            string dir = modDir ?? "";
            _seenPath = Path.Combine(dir, "buff_values_seen.txt");
            _foeSeenPath = Path.Combine(dir, "buff_values_foe_seen.txt");
            _cfgPath = Path.Combine(dir, "buff_values.txt");
            _foeSelfPath = Path.Combine(dir, "buff_foe_self.txt");
        }
        catch { _seenPath = ""; _foeSeenPath = ""; _cfgPath = ""; _foeSelfPath = ""; }
        LoadFoeSelf();
        LoadSeen(SideMine);
        LoadSeen(SideFoe);
        LoadCfg();
    }

    /* ---------------- 敌方自带 buff 名单 ---------------- */

    /// <summary>读 buff_foe_self.txt：每行 关键字=名字，这些是敌人自己上的 buff，配置台不列</summary>
    private static void LoadFoeSelf()
    {
        try
        {
            lock (Gate)
            {
                _foeSelf.Clear();
                /* 出厂预置：这几条是敌人自带的，不该当成「我方施加给敌人的」 */
                _foeSelf.Add(1003);   // BulletPropellant 虎标弹（拇指帮自己装弹）
            }
            if (string.IsNullOrEmpty(_foeSelfPath) || !File.Exists(_foeSelfPath)) return;
            foreach (var raw in File.ReadAllLines(_foeSelfPath, Encoding.UTF8))
            {
                string line = (raw ?? "").Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//")) continue;
                int eq = line.IndexOf('=');
                string ks = eq > 0 ? line.Substring(0, eq).Trim() : line;
                int kw;
                if (!int.TryParse(ks, out kw)) continue;
                lock (Gate) { _foeSelf.Add(kw); }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("buffvalue.foeself.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    /// <summary>把判定出的敌方自带 buff 落到名单文件，下一场也认</summary>
    private static void SaveFoeSelf()
    {
        try
        {
            if (string.IsNullOrEmpty(_foeSelfPath)) return;
            var sb = new StringBuilder();
            sb.AppendLine("# MirrorBoost 敌方自带 buff 名单（自动生成，可直接编辑）");
            sb.AppendLine("# 每行 关键字=枚举名|显示名");
            sb.AppendLine("# 这些是敌人自己给自己上的 buff，不是我方施加的，所以不进「敌方持有的我方 buff」");
            sb.AppendLine("# 想让它重新出现，把对应那行删掉即可");
            lock (Gate)
            {
                var ks = new List<int>(_foeSelf);
                ks.Sort();
                for (int i = 0; i < ks.Count; i++)
                {
                    int kw = ks[i];
                    Entry e;
                    string nm = "";
                    if (_map.TryGetValue(KeyOf(kw, SideFoe), out e))
                        nm = (e.EnumName ?? "") + "|" + (e.DisplayName ?? "");
                    sb.Append(kw).Append('=').Append(nm).AppendLine();
                }
            }
            File.WriteAllText(_foeSelfPath, sb.ToString(), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Diag.Log("buffvalue.foeself.save.err", ex.GetType().Name + ":" + ex.Message);
        }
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

    /// <summary>单位属于哪一侧：0 我方、1 敌方、-1 认不出（认不出就不碰，免得把友军当敌人改）</summary>
    internal static int SideOf(BattleUnitModel unit)
    {
        if (unit == null) return -1;
        if (IsMine(unit)) return SideMine;
        try
        {
            if (unit.GetOpponentFaction() == (UNIT_FACTION)0) return SideFoe;
        }
        catch { }
        try
        {
            if (unit.IsFactionAlsoNotAssistance((UNIT_FACTION)1)) return SideFoe;
        }
        catch { }
        return -1;
    }

    /// <summary>BuffModel 上可能存施加者的成员名（IL2CPP 侧没确认过，逐个试）</summary>
    private static readonly string[] GiverMembers = { "_giver", "giver", "_fromUnit", "_caster", "_applier" };

    /// <summary>取这条 buff 是谁上的；取不到返回 null，不影响原有行为</summary>
    private static BattleUnitModel GiverOf(BuffModel model)
    {
        if (model == null) return null;
        try
        {
            var t = model.GetType();
            for (int i = 0; i < GiverMembers.Length; i++)
            {
                string n = GiverMembers[i];
                object v = null;
                try
                {
                    var pi = t.GetProperty(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                    if (pi != null && pi.CanRead) v = pi.GetValue(model);
                }
                catch { }
                if (v == null)
                {
                    try
                    {
                        var fi = t.GetField(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                        if (fi != null) v = fi.GetValue(model);
                    }
                    catch { }
                }
                if (v == null) continue;
                var u = v as BattleUnitModel;
                if (u != null) return u;
                try
                {
                    var wrap = v as Il2CppSystem.Object;
                    if (wrap != null)
                    {
                        var cast = wrap.TryCast<BattleUnitModel>();
                        if (cast != null) return cast;
                    }
                }
                catch { }
            }
        }
        catch { }
        return null;
    }

    /* ---------------- 采集 ---------------- */

    /// <summary>进入新战斗：只留本场的记录</summary>
    internal static void ResetForNewBattle()
    {
        lock (Gate)
        {
            _map.Clear();
            _battleOwners.Clear();
            _forcedDone.Clear();
            _suppressMine = false;
            _suppressFoe = false;
        }
        SaveSeen(SideMine);
        SaveSeen(SideFoe);
    }

    /// <summary>配置台清空列表：清采集结果，本场不再回采。side = -1 表示两侧一起清</summary>
    internal static void ClearAll(int side = -1)
    {
        lock (Gate)
        {
            ClearSideCore(side);
            if (side < 0) { _suppressMine = true; _suppressFoe = true; }
            else if (side == SideFoe) _suppressFoe = true;
            else _suppressMine = true;
        }
        if (side < 0) { SaveSeen(SideMine); SaveSeen(SideFoe); }
        else SaveSeen(side);
    }

    private static void ClearSideCore(int side)
    {
        var dead = new List<int>();
        foreach (var k in _map.Keys)
        {
            if (side < 0 || SideOfKey(k) == side) dead.Add(k);
        }
        for (int i = 0; i < dead.Count; i++) _map.Remove(dead[i]);
        if (side < 0) _battleOwners.Clear();
    }

    /// <summary>清空列表并丢弃所有覆盖配置。side = -1 表示两侧一起清</summary>
    internal static void ClearAllAndCfg(int side = -1)
    {
        lock (Gate)
        {
            if (side < 0)
            {
                _stackCfg.Clear();
                _valCfg.Clear();
            }
            else
            {
                var sk = new List<int>();
                foreach (var k in _stackCfg.Keys) if (SideOfKey(k) == side) sk.Add(k);
                for (int i = 0; i < sk.Count; i++) _stackCfg.Remove(sk[i]);
                var vk = new List<long>();
                foreach (var k in _valCfg.Keys) if (SideOfKey((int)(k / Slot)) == side) vk.Add(k);
                for (int i = 0; i < vk.Count; i++) _valCfg.Remove(vk[i]);
            }
        }
        ClearAll(side);
        SaveCfg();
    }

    internal static void ResetSuppress()
    {
        lock (Gate) { _suppressMine = false; _suppressFoe = false; }
    }

    /// <summary>战斗中采集：我方与敌方单位身上每条 buff 的能力清单</summary>
    internal static void Refresh(BattleObjectManager manager)
    {
        if (manager == null) return;
        EnsureAbilLoc();
        lock (Gate) { _selfStat.Clear(); }
        /* 阵营枚举值没在本机程序集里完全确认过，两侧都扫一遍，再用 SideOf 反推谁是谁 */
        var picked = new List<BattleUnitModel>();
        var sides = new List<int>();
        try
        {
            for (int f = 0; f <= 1; f++)
            {
                var all = manager.GetAliveList(false, (UNIT_FACTION)f);
                if (all == null) continue;
                for (int q = 0; q < all.Count; q++)
                {
                    BattleUnitModel u = all[q];
                    if (u == null) continue;
                    int sd = SideOf(u);
                    if (sd < 0) continue;
                    bool skip;
                    lock (Gate) { skip = (sd == SideMine) ? _suppressMine : _suppressFoe; }
                    if (skip) continue;
                    picked.Add(u);
                    sides.Add(sd);
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("buffvalue.pick.err", ex.GetType().Name + ":" + ex.Message);
        }

        bool changedMine = false, changedFoe = false;
        try
        {
            var list = picked;
            for (int i = 0; i < list.Count; i++)
            {
                BattleUnitModel unit = list[i];
                if (unit == null) continue;
                int side = sides[i];
                bool changed = false;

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

                    /* 这条 buff 到底是谁上的：敌人自己给自己上的，不算「敌方持有的我方 buff」 */
                    string giverName = "";
                    bool selfCast = false;
                    if (side == SideFoe)
                    {
                        var gv = GiverOf(model);
                        if (gv != null)
                        {
                            try { giverName = BoostUtil.NameOf(gv); } catch { }
                            int gs = SideOf(gv);
                            if (gs == SideFoe) selfCast = true;
                        }
                        if (!selfCast) { lock (Gate) { selfCast = _foeSelf.Contains(kw); } }
                    }

                    BuffInfo info = null;
                    try { info = model.GetBuffInfo(0); } catch { }
                    string dname = "";
                    try { if (info != null) dname = info.GetName(); } catch { }
                    try { if (info != null) BuffIconExport.Ensure(kw, info.GetIconSprite()); } catch { }

                    Il2CppSystem.Collections.Generic.List<BuffAbility> abs = null;
                    try { abs = model.GetAbilities(); } catch { }

                    string ename = BoostDot.KeywordName(kw);
                    int ek = KeyOf(kw, side);
                    if (side == SideFoe)
                    {
                        lock (Gate)
                        {
                            int[] arr;
                            if (!_selfStat.TryGetValue(ek, out arr)) { arr = new int[2]; _selfStat[ek] = arr; }
                            arr[0]++;
                            if (selfCast) arr[1]++;
                        }
                    }
                    lock (Gate)
                    {
                        Entry e;
                        if (!_map.TryGetValue(ek, out e))
                        {
                            e = new Entry { Kw = kw, Side = side, EnumName = ename };
                            _map[ek] = e;
                            changed = true;
                        }
                        if (e.EnumName.Length == 0 && ename.Length > 0) { e.EnumName = ename; changed = true; }
                        if (side == SideFoe && !string.Equals(e.Giver, giverName, StringComparison.Ordinal))
                        {
                            e.Giver = giverName ?? "";
                            changed = true;
                        }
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
                                string akey = "";
                                string adesc = "";
                                string atpl = "";
                                float aval = 0f;
                                try { aname = ab._name; } catch { }
                                try { aval = ab._value; } catch { }
                                // 能力真实 key：BuffAbilityStaticData.ability / GetAbilityKey() 才是 BuffAbilities.json 的 id；
                                // 兜底再用 _keyString 与具体子类名（BuffAbility_XXX -> XXX）。
                                var keys = new List<string>(4);
                                try
                                {
                                    BuffAbilityStaticData sd = ab._activateKey;
                                    if (sd != null)
                                    {
                                        try { keys.Add(sd.GetAbilityKey()); } catch { }
                                        try { keys.Add(sd.ability); } catch { }
                                    }
                                }
                                catch { }
                                try { keys.Add(ab._keyString); } catch { }
                                try
                                {
                                    string tn = ab.GetType().Name;
                                    if (!string.IsNullOrEmpty(tn))
                                    {
                                        const string pfx = "BuffAbility_";
                                        keys.Add(tn.StartsWith(pfx, StringComparison.Ordinal) ? tn.Substring(pfx.Length) : tn);
                                    }
                                }
                                catch { }
                                string abilKey = "";
                                for (int ki = 0; ki < keys.Count; ki++)
                                {
                                    string kc = keys[ki];
                                    if (string.IsNullOrEmpty(kc)) continue;
                                    string ktpl = LocOf(kc);
                                    if (ktpl.Length > 0) { abilKey = kc; atpl = ktpl; break; }
                                    if (abilKey.Length == 0) abilKey = kc;
                                }
                                akey = abilKey ?? "";
                                if (string.IsNullOrEmpty(akey)) { try { akey = ab._abilityFullString; } catch { } }
                                if (string.IsNullOrEmpty(akey)) { try { akey = ab._keyDesc; } catch { } }
                                try { adesc = ab._keyDesc; } catch { }
                                int iv = 0, cv = 0;
                                try { iv = ab._integerValue; } catch { }
                                try { cv = (int)ab._coinType; } catch { }
                                if (!string.Equals(slot.Name, aname, StringComparison.Ordinal))
                                {
                                    slot.Name = aname ?? "";
                                    changed = true;
                                }
                                if (!string.Equals(slot.Key, akey, StringComparison.Ordinal))
                                {
                                    slot.Key = akey ?? "";
                                    changed = true;
                                }
                                if (!string.Equals(slot.KeyDesc, adesc, StringComparison.Ordinal))
                                {
                                    slot.KeyDesc = adesc ?? "";
                                    changed = true;
                                }
                                if (!string.Equals(slot.Tpl, atpl, StringComparison.Ordinal))
                                {
                                    slot.Tpl = atpl ?? "";
                                    changed = true;
                                }
                                if (slot.IntVal != iv || slot.Coin != cv)
                                {
                                    slot.IntVal = iv; slot.Coin = cv;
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
                if (side == SideMine) changedMine |= changed; else changedFoe |= changed;
            }
        }
        catch (Exception ex)
        {
            Diag.Log("buffvalue.scan.err", ex.GetType().Name + ":" + ex.Message);
        }

        /* 汇总本轮施加者判定：整轮全是敌人自己上的，标成敌方自带并从敌方分区剔除 */
        bool newSelf = false;
        lock (Gate)
        {
            foreach (var kv in _selfStat)
            {
                Entry e;
                if (!_map.TryGetValue(kv.Key, out e)) continue;
                bool allSelf = kv.Value[0] > 0 && kv.Value[1] >= kv.Value[0];
                e.SelfCast = allSelf;
                if (allSelf && !_foeSelf.Contains(e.Kw)) { _foeSelf.Add(e.Kw); newSelf = true; }
            }
            _selfStat.Clear();
        }
        if (newSelf) SaveFoeSelf();

        if (changedMine) SaveSeen(SideMine);
        if (changedFoe) SaveSeen(SideFoe);
    }

    /* ---------------- 改写 ---------------- */

    /// <summary>施加层数覆盖：我方按 stack.关键字、敌方按 foe.stack.关键字，返回真正要加进去的层数</summary>
    internal static int RewriteStack(BattleUnitModel receiver, int kw, int stack)
    {
        if (receiver == null) return stack;
        int side = SideOf(receiver);
        if (side < 0) return stack;
        int target;
        lock (Gate) { if (!_stackCfg.TryGetValue(KeyOf(kw, side), out target)) return stack; }
        if (target < 0) return stack;
        try
        {
            BuffDetail detail = receiver._buffDetail;
            int cur = 0;
            if (detail != null) cur = detail.GetActivatedBuffStack((BUFF_UNIQUE_KEYWORD)kw, false);
            int add = target - cur;
            if (add < 0) add = 0;
            Diag.Log("buffvalue.stack", (side == SideFoe ? "[敌]" : "[我]") + BoostUtil.NameOf(receiver) + " kw=" + kw + " (" + BoostDot.KeywordName(kw) + ")" + " cur=" + cur + " target=" + target + " add=" + add + " orig=" + stack);
            return add;
        }
        catch
        {
            return stack;
        }
    }

    /// <summary>把单位身上 buff 的能力数值按配置压一遍（我方看 val.、敌方看 foe.val.）</summary>
    internal static void Apply(BattleUnitModel unit)
    {
        if (unit == null) return;
        int side = SideOf(unit);
        if (side < 0) return;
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
                        if (!_valCfg.TryGetValue((long)KeyOf(kw, side) * Slot + a, out v)) continue;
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
            for (int f = 0; f <= 1; f++)
            {
                var list = manager.GetAliveList(false, (UNIT_FACTION)f);
                if (list == null) continue;
                for (int i = 0; i < list.Count; i++) Apply(list[i]);
            }
        }
        catch (Exception ex)
        {
            Diag.Log("buffvalue.applyall.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    /* ---------------- 保存后立刻生效 ---------------- */

    /// <summary>记下当前战斗的 manager，配置台保存后要拿它做即时应用</summary>
    private static BattleObjectManager _lastMgr;

    // 本场战斗里已被强制压过层数的 (side,kw)，避免每回合把 buff 层数反复锁死
    private static readonly HashSet<int> _forcedDone = new HashSet<int>();
    internal static void NoteManager(BattleObjectManager m)
    {
        if (m != null) _lastMgr = m;
    }

    /// <summary>配置台保存后调用：数值立刻压写、层数立刻补到目标值（不用等下一次施加）</summary>
    internal static void ApplyNow()
    {
        var m = _lastMgr;
        if (m == null) return;
        try { ApplyAll(m); } catch { }
        try { ForceStacks(m, false); } catch (Exception ex) { Diag.Log("buffvalue.forcestack.err", ex.GetType().Name + ":" + ex.Message); }
    }

    /// <summary>进入战斗后把层数压到位，一场战斗里每条只强制一次，之后正常叠加</summary>
    internal static void ForceStacksOnce(BattleObjectManager m)
    {
        try { ForceStacks(m, true); } catch (Exception ex) { Diag.Log("buffvalue.forcestack.err", ex.GetType().Name + ":" + ex.Message); }
    }

    /// <summary>把身上已有的 buff 层数直接改成配置值（保存后当场可见）</summary>
    private static void ForceStacks(BattleObjectManager manager, bool onceOnly)
    {
        if (manager == null) return;
        for (int f = 0; f <= 1; f++)
        {
            Il2CppSystem.Collections.Generic.List<BattleUnitModel> list = null;
            try { list = manager.GetAliveList(false, (UNIT_FACTION)f); } catch { }
            if (list == null) continue;
            for (int i = 0; i < list.Count; i++)
            {
                BattleUnitModel u = list[i];
                if (u == null) continue;
                int side = SideOf(u);
                if (side < 0) continue;
                BuffDetail detail = null;
                try { detail = u._buffDetail; } catch { }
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
                    int target;
                    lock (Gate) { if (!_stackCfg.TryGetValue(KeyOf(kw, side), out target)) continue; }
                    if (target < 0) continue;
                    if (onceOnly)
                    {
                        lock (Gate) { if (!_forcedDone.Add(side * 100000 + kw)) continue; }
                    }
                    int cur = 0;
                    try { cur = detail.GetActivatedBuffStack((BUFF_UNIQUE_KEYWORD)kw, false); } catch { }
                    if (cur == target) continue;
                    try { SetStackOf(detail, kw, target); }
                    catch (Exception ex) { Diag.Log("buffvalue.setstack.err", "kw=" + kw + " cur=" + cur + " target=" + target + " " + ex.GetType().Name + ":" + ex.Message); }
                }
            }
        }
    }

    /// <summary>SetActivatedBuffStack 的签名在 IL2CPP 里没完全确认，按方法名 + 参数个数暴力试一遍</summary>
    private static void SetStackOf(BuffDetail detail, int kw, int target)
    {
        var methods = detail.GetType().GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        for (int i = 0; i < methods.Length; i++)
        {
            var mi = methods[i];
            if (mi == null || mi.Name != "SetActivatedBuffStack") continue;
            var ps = mi.GetParameters();
            try
            {
                object[] args;
                if (ps.Length == 3) args = new object[] { (BUFF_UNIQUE_KEYWORD)kw, target, false };
                else if (ps.Length == 2) args = new object[] { (BUFF_UNIQUE_KEYWORD)kw, target };
                else continue;
                mi.Invoke(detail, args);
                Diag.Log("buffvalue.setstack.ok", "kw=" + kw + " target=" + target + " args=" + ps.Length);
                return;
            }
            catch { }
        }
        Diag.Log("buffvalue.setstack.miss", "kw=" + kw + " target=" + target + " 未找到可用的 SetActivatedBuffStack");
    }

    /* ---------------- 配置 ---------------- */

    /// <summary>解析配置文本：stack.关键字 / foe.stack.关键字 / val.关键字.序号 / foe.val.关键字.序号</summary>
    private static bool ParseCfgText(string all, Dictionary<int, int> ns, Dictionary<long, float> nv)
    {
        try
        {
            if (!string.IsNullOrEmpty(all))
            {
                foreach (var raw in all.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
                {
                    string line = (raw ?? "").Trim();
                    if (line.Length == 0 || line.StartsWith("#") || line.StartsWith("//")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim();
                    string val = line.Substring(eq + 1).Trim();
                    string[] seg = key.Split('.');
                    int side = SideMine;
                    int off = 0;
                    if (seg.Length > 0 && seg[0].Equals("foe", StringComparison.OrdinalIgnoreCase)) { side = SideFoe; off = 1; }
                    int n = seg.Length - off;
                    if (n == 2 && seg[off].Equals("stack", StringComparison.OrdinalIgnoreCase))
                    {
                        int kw, st;
                        if (!int.TryParse(seg[off + 1], out kw) || kw < 0) continue;
                        if (!int.TryParse(val, out st)) continue;
                        ns[KeyOf(kw, side)] = st;
                    }
                    else if (n == 3 && seg[off].Equals("val", StringComparison.OrdinalIgnoreCase))
                    {
                        int kw, idx;
                        float f;
                        if (!int.TryParse(seg[off + 1], out kw) || kw < 0) continue;
                        if (!int.TryParse(seg[off + 2], out idx) || idx < 0) continue;
                        if (!float.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out f)) continue;
                        nv[(long)KeyOf(kw, side) * Slot + idx] = f;
                    }
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log("buffvalue.cfg.err", ex.GetType().Name + ":" + ex.Message);
            return false;
        }
    }

    /// <summary>配置文本整份覆盖：每行 stack.关键字=层数 / val.关键字.序号=数值，敌方加 foe. 前缀</summary>
    internal static bool ApplyCfgLines(string text)
    {
        var ns = new Dictionary<int, int>();
        var nv = new Dictionary<long, float>();
        if (!ParseCfgText(text ?? "", ns, nv)) return false;
        /* 收到什么就记什么，方便对着日志看保存链路断在哪一环 */
        Diag.Log("buffvalue.cfg.apply", "bytes=" + ((text ?? "").Length) + " stack=" + ns.Count + " val=" + nv.Count);
        lock (Gate)
        {
            /* 防抹平：磁盘上原本有覆盖配置，这次提交却一条都没有 → 拒绝，
               否则前端一次误保存就把所有 buff 数值打回默认 */
            if (ns.Count == 0 && nv.Count == 0 && (_stackCfg.Count + _valCfg.Count) > 0)
            {
                Diag.Log("buffvalue.cfg.reject", "提交为空，原配置 stack=" + _stackCfg.Count + " val=" + _valCfg.Count);
                return false;
            }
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
            if (!ParseCfgText(all, ns, nv)) return;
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
            sb.AppendLine("# MirrorBoost buff 数值覆盖（自动生成，可直接编辑）");
            sb.AppendLine("# stack.关键字=层数            这条 buff 施加到我方时补到多少层");
            sb.AppendLine("# val.关键字.序号=数值         这条 buff 第几项能力给多少数值");
            sb.AppendLine("# foe.stack.关键字=层数        敌方单位收这条 buff 时补到多少层");
            sb.AppendLine("# foe.val.关键字.序号=数值     敌方单位身上这条 buff 第几项能力给多少数值");
            lock (Gate)
            {
                var ks = new List<int>(_stackCfg.Keys);
                ks.Sort();
                foreach (var k in ks)
                {
                    sb.Append(CfgPrefix(SideOfKey(k))).Append("stack.").Append(KwOf(k)).Append('=').Append(_stackCfg[k]).AppendLine();
                }
                var vs = new List<long>(_valCfg.Keys);
                vs.Sort();
                foreach (var k in vs)
                {
                    int key = (int)(k / Slot);
                    sb.Append(CfgPrefix(SideOfKey(key))).Append("val.").Append(KwOf(key)).Append('.').Append(k % Slot).Append('=')
                      .Append(_valCfg[k].ToString("0.####", CultureInfo.InvariantCulture)).AppendLine();
                }
            }
            try
            {
                if (File.Exists(_cfgPath))
                {
                    string bak = _cfgPath + ".bak-autosave-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                    File.Copy(_cfgPath, bak, true);
                    var dir = Path.GetDirectoryName(_cfgPath);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        var olds = new List<string>(Directory.GetFiles(dir, Path.GetFileName(_cfgPath) + ".bak-autosave-*"));
                        olds.Sort(StringComparer.Ordinal);
                        for (int i = 0; i < olds.Count - 10; i++) { try { File.Delete(olds[i]); } catch { } }
                    }
                }
            }
            catch { }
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
            foreach (var k in ks)
            {
                sb.Append(CfgPrefix(SideOfKey(k))).Append("stack.").Append(KwOf(k)).Append('=').Append(_stackCfg[k]).Append('\n');
            }
            var vs = new List<long>(_valCfg.Keys);
            vs.Sort();
            foreach (var k in vs)
            {
                int key = (int)(k / Slot);
                sb.Append(CfgPrefix(SideOfKey(key))).Append("val.").Append(KwOf(key)).Append('.').Append(k % Slot).Append('=')
                  .Append(_valCfg[k].ToString("0.####", CultureInfo.InvariantCulture)).Append('\n');
            }
        }
        return sb.ToString();
    }

    /* ---------------- 能力本地化（BuffAbilities.json） ---------------- */

    /// <summary>
    /// 游戏自带 Lang/<语言>/BuffAbilities.json：id 即 BuffAbilityStaticData 的能力 key，
    /// desc 是「攻击等级{0}」这类中文模板。有了它，能力项才显示得出人话而不是「效果 1」。
    /// </summary>
    internal static void EnsureAbilLoc()
    {
        if (_abilLocTried || _abilLocLoading) return;
        _abilLocLoading = true;
        try
        {
            _abilLocTried = true;
            string langRoot = "";
            try
            {
                string dataDir = UnityEngine.Application.dataPath;
                if (!string.IsNullOrEmpty(dataDir)) langRoot = Path.Combine(dataDir, "Lang");
            }
            catch { }
            if (string.IsNullOrEmpty(langRoot) || !Directory.Exists(langRoot)) return;

            string lang = "";
            try
            {
                string cfg = Path.Combine(langRoot, "config.json");
                if (File.Exists(cfg))
                {
                    string txt = File.ReadAllText(cfg, Encoding.UTF8);
                    int i = txt.IndexOf("\"lang\"", StringComparison.Ordinal);
                    if (i >= 0)
                    {
                        int c = txt.IndexOf(':', i);
                        int q1 = c >= 0 ? txt.IndexOf('"', c + 1) : -1;
                        int q2 = q1 >= 0 ? txt.IndexOf('"', q1 + 1) : -1;
                        if (q1 >= 0 && q2 > q1) lang = txt.Substring(q1 + 1, q2 - q1 - 1).Trim();
                    }
                }
            }
            catch { }
            if (lang.Length == 0) lang = "LLC_zh-CN";

            string file = Path.Combine(Path.Combine(langRoot, lang), "BuffAbilities.json");
            if (!File.Exists(file)) return;
            ParseAbilityLoc(File.ReadAllText(file, Encoding.UTF8));
            /* 同目录 Bufs*.json：buff 自身官方说明，能力项标识翻不出中文时补位 */
            try
            {
                string langDir = Path.Combine(langRoot, lang);
                if (Directory.Exists(langDir))
                {
                    foreach (var bf in Directory.GetFiles(langDir, "Bufs*.json"))
                    {
                        try { ParseBuffLoc(File.ReadAllText(bf, Encoding.UTF8)); } catch { }
                    }
                }
            }
            catch { }
            Diag.Log("buffvalue.loc.ok", "count=" + _abilLoc.Count + " buffdesc=" + _buffLoc.Count + " lang=" + lang);
        }
        catch (Exception ex)
        {
            Diag.Log("buffvalue.loc.err", ex.GetType().Name + ":" + ex.Message);
        }
        finally { _abilLocLoading = false; }
    }

    /// <summary>够用的 JSON 扫描：按出现顺序取 "id" 与其后紧邻的 "desc" 字符串值</summary>
    private static void ParseAbilityLoc(string json)
    {
        if (string.IsNullOrEmpty(json)) return;
        string curId = null;
        int i = 0;
        while (i < json.Length)
        {
            int q = json.IndexOf('"', i);
            if (q < 0) break;
            var kb = new StringBuilder();
            int p = q + 1;
            while (p < json.Length && json[p] != '"')
            {
                if (json[p] == '\\' && p + 1 < json.Length) { p++; }
                kb.Append(json[p]);
                p++;
            }
            string key = kb.ToString();
            int colon = json.IndexOf(':', p);
            if (colon < 0) break;
            int vq = -1;
            for (int k = colon + 1; k < json.Length; k++)
            {
                if (char.IsWhiteSpace(json[k])) continue;
                if (json[k] == '"') { vq = k; }
                break;
            }
            if (vq < 0) { i = p + 1; continue; }

            var vb = new StringBuilder();
            int r = vq + 1;
            while (r < json.Length && json[r] != '"')
            {
                if (json[r] == '\\' && r + 1 < json.Length)
                {
                    char n = json[r + 1];
                    if (n == 'n') vb.Append('\n');
                    else if (n == 't') vb.Append('\t');
                    else if (n == 'r') { }
                    else vb.Append(n);
                    r += 2;
                    continue;
                }
                vb.Append(json[r]);
                r++;
            }
            string val = vb.ToString();
            i = r + 1;

            if (key == "id") curId = val;
            else if (key == "desc" && curId != null && !_abilLoc.ContainsKey(curId)) _abilLoc[curId] = val;
        }
    }

    private static string LocOf(string key)
    {
        if (string.IsNullOrEmpty(key)) return "";
        string t;
        return _abilLoc.TryGetValue(key, out t) ? t : "";
    }

    /// <summary>
    /// Bufs.json：id（buff 枚举名）、name、desc。desc 是官方完整说明（含各项能力的层数阈值），
    /// 能力项标识本身看不出功能时，就靠它在配置台里把这条 buff 讲明白。
    /// </summary>
    private static void ParseBuffLoc(string json)
    {
        if (string.IsNullOrEmpty(json)) return;
        string curId = null;
        int i = 0;
        while (i < json.Length)
        {
            int q = json.IndexOf('"', i);
            if (q < 0) break;
            var kb = new StringBuilder();
            int p = q + 1;
            while (p < json.Length && json[p] != '"')
            {
                if (json[p] == '\\' && p + 1 < json.Length) p++;
                kb.Append(json[p]);
                p++;
            }
            string key = kb.ToString();
            int colon = json.IndexOf(':', p);
            if (colon < 0) break;
            int vq = -1;
            for (int k = colon + 1; k < json.Length; k++)
            {
                if (char.IsWhiteSpace(json[k])) continue;
                if (json[k] == '"') vq = k;
                break;
            }
            if (vq < 0) { i = p + 1; continue; }

            var vb = new StringBuilder();
            int r = vq + 1;
            while (r < json.Length && json[r] != '"')
            {
                if (json[r] == '\\' && r + 1 < json.Length)
                {
                    char n = json[r + 1];
                    if (n == 'n') vb.Append('\n');
                    else if (n == 't') vb.Append('\t');
                    else if (n == 'r') { }
                    else vb.Append(n);
                    r += 2;
                    continue;
                }
                vb.Append(json[r]);
                r++;
            }
            string val = vb.ToString();
            i = r + 1;

            if (key == "id") curId = val;
            else if (key == "name" && curId != null && val.Length > 0 && !_buffCn.ContainsKey(curId)) _buffCn[curId] = val;
            else if (key == "desc" && curId != null && val.Length > 0 && !_buffLoc.ContainsKey(curId)) _buffLoc[curId] = val;
        }
    }

    private static string BuffDescOf(string enumName)
    {
        if (string.IsNullOrEmpty(enumName)) return "";
        string t;
        if (_buffLoc.TryGetValue(enumName, out t)) return t;
        return "";
    }

    /// <summary>Bufs.json 里的官方中文名；没收录（新版本新 buff）就返回空</summary>
    private static string BuffCnOf(string enumName)
    {
        if (string.IsNullOrEmpty(enumName)) return "";
        string t;
        if (_buffCn.TryGetValue(enumName, out t)) return t ?? "";
        return "";
    }

    /* ---------------- 采集表持久化 ---------------- */

    private static void LoadSeen(int side)
    {
        string path = side == SideFoe ? _foeSeenPath : _seenPath;
        if (side == SideFoe) { lock (Gate) { ClearSideCore(SideFoe); } }
        else { lock (Gate) { ClearSideCore(SideMine); } }
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            string all = File.ReadAllText(path, Encoding.UTF8);
            foreach (var raw in all.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
            {
                string line = (raw ?? "").Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                int kw;
                if (!int.TryParse(line.Substring(0, eq).Trim(), out kw) || kw < 0) continue;
                string[] seg = line.Substring(eq + 1).Split('|');
                var e = new Entry { Kw = kw, Side = side };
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
                        if (f.Length > 2) ab.Key = f[2].Trim();
                        if (f.Length > 3) ab.KeyDesc = f[3].Trim();
                        if (f.Length > 4) ab.Tpl = f[4].Trim();
                        e.Abilities.Add(ab);
                    }
                }
                if (e.EnumName.Length == 0) e.EnumName = BoostDot.KeywordName(kw);
                lock (Gate) { _map[KeyOf(kw, side)] = e; }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("buffvalue.seenload.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    /// <summary>采集文件里的字段都靠 | ~ , 分隔，值里出现这些字符就换成形近字，避免解析错位</summary>
    private static string Safe(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Replace("\r", " ").Replace("\n", " ").Replace('|', '│').Replace('~', '∼').Replace(',', '，').Trim();
    }

    private static void SaveSeen(int side)
    {
        try
        {
            string path = side == SideFoe ? _foeSeenPath : _seenPath;
            if (string.IsNullOrEmpty(path)) return;
            var sb = new StringBuilder();
            sb.AppendLine(side == SideFoe
                ? "# MirrorBoost 敌方 buff 数值采集（自动生成）：关键字=枚举名|显示名|当前层数|持有者(@分隔)|能力(名称~原版值~标识~描述~效果模板，逗号分隔)"
                : "# MirrorBoost 我方 buff 数值采集（自动生成）：关键字=枚举名|显示名|当前层数|持有者(@分隔)|能力(名称~原版值~标识~描述~效果模板，逗号分隔)");
            lock (Gate)
            {
                var keys = new List<int>(_map.Keys);
                keys.Sort();
                foreach (var k in keys)
                {
                    var e = _map[k];
                    if (e.Side != side) continue;
                    sb.Append(e.Kw).Append('=')
                      .Append(e.EnumName).Append('|')
                      .Append(e.DisplayName).Append('|')
                      .Append(e.Stack).Append('|')
                      .Append(string.Join("@", e.Owners)).Append('|');
                    for (int i = 0; i < e.Abilities.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        var ab = e.Abilities[i];
                        sb.Append(Safe(ab.Name)).Append('~')
                          .Append(ab.Orig.ToString("0.####", CultureInfo.InvariantCulture)).Append('~')
                          .Append(Safe(ab.Key)).Append('~')
                          .Append(Safe(ab.KeyDesc)).Append('~')
                          .Append(Safe(ab.Tpl));
                    }
                    sb.AppendLine();
                }
            }
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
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
                bool hasStack = _stackCfg.TryGetValue(KeyOf(e.Kw, e.Side), out stackCfg);
                string cn = BuffCnOf(e.EnumName);
                sb.Append("{\"kw\":").Append(e.Kw)
                  .Append(",\"side\":").Append(e.Side)
                  .Append(",\"enum\":\"").Append(WebServer.JsonEscape(e.EnumName))
                  .Append("\",\"name\":\"").Append(WebServer.JsonEscape(e.DisplayName))
                  .Append("\",\"cn\":\"").Append(WebServer.JsonEscape(cn))
                  .Append("\",\"desc\":\"").Append(WebServer.JsonEscape(BuffDescOf(e.EnumName)))
                  .Append("\",\"stack\":").Append(e.Stack)
                  .Append(",\"icon\":").Append(BuffIconExport.HasIcon(e.Kw) ? 1 : 0)
                  .Append(",\"self\":").Append(e.SelfCast ? 1 : 0)
                  .Append(",\"giver\":\"").Append(WebServer.JsonEscape(e.Giver))
                  .Append("\",\"stackCfg\":").Append(hasStack ? stackCfg.ToString(CultureInfo.InvariantCulture) : "null")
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
                    bool hasCfg = _valCfg.TryGetValue((long)KeyOf(e.Kw, e.Side) * Slot + a, out cfgV);
                    sb.Append("{\"i\":").Append(a)
                      .Append(",\"n\":\"").Append(WebServer.JsonEscape(ab.Name))
                      .Append("\",\"k\":\"").Append(WebServer.JsonEscape(ab.Key))
                      .Append("\",\"d\":\"").Append(WebServer.JsonEscape(ab.KeyDesc))
                      .Append("\",\"tpl\":\"").Append(WebServer.JsonEscape(ab.Tpl))
                      .Append("\",\"iv\":").Append(ab.IntVal)
                      .Append(",\"ct\":").Append(ab.Coin)
                      .Append(",\"orig\":").Append((ab.HasOrig ? ab.Orig : 0f).ToString("0.####", CultureInfo.InvariantCulture))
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
    private static void Prefix(BattleUnitModel __instance, BUFF_UNIQUE_KEYWORD newKeyword, ref int stack)
    {
        try { stack = BuffValueScan.RewriteStack(__instance, (int)newKeyword, stack); }
        catch { }
    }
}

[HarmonyLib.HarmonyPatch(typeof(BattleUnitModel), "AddBuff_Giver")]
internal static class Patch_BuffValueStackGiver
{
    private static void Prefix(BattleUnitModel __instance, BUFF_UNIQUE_KEYWORD newKeyword, ref int stack)
    {
        try { stack = BuffValueScan.RewriteStack(__instance, (int)newKeyword, stack); }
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
            BuffValueScan.NoteManager(__instance);
            BuffValueScan.Refresh(__instance);
            BuffValueScan.ApplyAll(__instance);
            BuffValueScan.ForceStacksOnce(__instance);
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
            BuffValueScan.NoteManager(__instance);
            BuffValueScan.ResetForNewBattle();
            BuffValueScan.Refresh(__instance);
            BuffValueScan.ApplyAll(__instance);
            BuffValueScan.ForceStacksOnce(__instance);
        }
        catch { }
    }
}
