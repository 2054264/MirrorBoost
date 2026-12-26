using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MirrorBoost;

/// <summary>
/// 配置台「被动 / Buff 指派」页用的全量目录：
///   被动 = 游戏自带 Lang/&lt;语言&gt;/Passives*.json 里的全部被动（id + 名字 + 描述），
///    buff = BUFF_UNIQUE_KEYWORD 枚举里的全部主关键字（关键字 + 枚举名，中文名由前端用已采集数据补）。
/// 只读游戏文件，不写任何东西；建好一次就缓存，?refresh=1 才重建。
/// </summary>
internal static class Catalog
{
    internal sealed class PassiveEntry
    {
        internal int Id;
        internal string Name = "";
        internal string Desc = "";
        internal string Src = "";
    }

    /// <summary>饰品（EgoGift）条目：配置台「给饰品」区用它列出可勾选的饰品</summary>
    internal sealed class GiftEntry
    {
        internal int Id;
        internal string Name = "";
        internal string Cat = "";
        /* 分类标签：按描述里的效果关键字打，逗号分隔，配置台侧栏用它分组（一个饰品可以有多个标签） */
        internal string Tags = "";
        /* 饰品档次：游戏 tag 里的 TIER_n（1~5），0 = 未知 */
        internal int Tier;
        /* 可升到的最高档：0 = 不能升级，1 = 只能到 ＋，2 = 能到 ＋＋ */
        internal int MaxUp;
        /* 描述原文，只用来算 Tags，不往 JSON 里输出 */
        internal string Text = "";
    }

    private static readonly object Gate = new object();
    private static List<PassiveEntry> _passives;
    private static List<KeyValuePair<int, string>> _buffs;
    /* 饰品目录：Lang/<语言>/EGOgift*.json 里的全部饰品（id + 名字） */
    private static List<GiftEntry> _gifts;
    /* buff 枚举名 -> Lang/Bufs*.json 官方中文名：配置台全靠它把 BulletPropellant 这类英文标识换成「虎标弹」 */
    private static Dictionary<string, string> _buffCn = new Dictionary<string, string>(StringComparer.Ordinal);
    private static int _revision;
    private static string _langNote = "";

    /* 单条描述截断长度：全量被动两千多条，描述太长会把整份 JSON 撑到几兆 */
    private const int DescLimit = 160;
    /* 被动总条数上限，防止某个语言包异常膨胀 */
    private const int PassiveLimit = 12000;

    internal static int Revision { get { lock (Gate) return _revision; } }

    internal static string Note { get { lock (Gate) return _langNote; } }

    internal static void Init(string modDir)
    {
        /* modDir 目前用不到，留着跟其它 Scan 类保持一样的初始化形状 */
        _ = modDir;
    }

    internal static void Reset()
    {
        lock (Gate)
        {
            _passives = null;
            _buffs = null;
            _gifts = null;
        }
    }

    private static void EnsureBuilt()
    {
        lock (Gate)
        {
            if (_passives != null && _buffs != null) return;
        }
        Rebuild();
    }

    /// <summary>重建目录（读文件 + 枚举关键字）</summary>
    internal static void Rebuild()
    {
        var passives = new List<PassiveEntry>();
        var map = new Dictionary<int, PassiveEntry>();
        var buffs = new List<KeyValuePair<int, string>>();
        var buffCn = new Dictionary<string, string>(StringComparer.Ordinal);
        var gifts = new List<GiftEntry>();
        string note = "";

        try
        {
            string langDir = LangDir();
            if (string.IsNullOrEmpty(langDir))
            {
                note = "没找到游戏的 Lang 目录，被动只能用战斗中采集到的那些";
            }
            else
            {
                var files = new List<string>();
                try
                {
                    files.AddRange(Directory.GetFiles(langDir, "Passive*.json"));
                }
                catch { }
                files.Sort(StringComparer.OrdinalIgnoreCase);

                for (int i = 0; i < files.Count && map.Count < PassiveLimit; i++)
                {
                    string f = files[i];
                    string src;
                    try { src = Path.GetFileNameWithoutExtension(f); }
                    catch { src = ""; }
                    try { ParsePassiveFile(f, src, map); }
                    catch (Exception ex) { Diag.Log("catalog.passive.err", src + ":" + ex.GetType().Name + ":" + ex.Message); }
                }

                note = "被动来自 " + Path.GetFileName(langDir) + "（" + files.Count + " 个文件）";

                /* buff 中文名：Bufs*.json 的 dataList（id = 关键字枚举名，name = 官方中文名） */
                var bfiles = new List<string>();
                try
                {
                    bfiles.AddRange(Directory.GetFiles(langDir, "Bufs*.json"));
                }
                catch { }
                bfiles.Sort(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < bfiles.Count; i++)
                {
                    try { ParseBuffNames(bfiles[i], buffCn); }
                    catch (Exception ex) { Diag.Log("catalog.buffname.err", Path.GetFileName(bfiles[i]) + ":" + ex.GetType().Name + ":" + ex.Message); }
                }

                /* 饰品目录：「给饰品」区要能按名字搜，所以把 Lang 下 EGOgift*.json 全扫一遍 */
                var gfiles = new List<string>();
                try
                {
                    gfiles.AddRange(Directory.GetFiles(langDir, "EGOgift*.json"));
                }
                catch { }
                gfiles.Sort(StringComparer.OrdinalIgnoreCase);
                var gmap = new Dictionary<int, GiftEntry>();
                for (int i = 0; i < gfiles.Count; i++)
                {
                    try { ParseGiftFile(gfiles[i], gmap); }
                    catch (Exception ex) { Diag.Log("catalog.gift.err", Path.GetFileName(gfiles[i]) + ":" + ex.GetType().Name + ":" + ex.Message); }
                }
                gifts.AddRange(gmap.Values);
                /* Lang 里同一件饰品的 ＋ / ＋＋ 档是独立 id（基础 id + 10000 / + 20000），
                   配置台不该把它们当成三件不同的饰品列出来：基础档才进列表，升档靠「升级档」按钮选 */
                var giftAllIds = new HashSet<int>(gmap.Keys);
                gifts.RemoveAll(g => g != null && g.Id >= 10000);
                gifts.Sort((a, b) => a.Id.CompareTo(b.Id));
                FillGiftMeta(gifts, giftAllIds);
            }
        }
        catch (Exception ex)
        {
            Diag.Log("catalog.err", ex.GetType().Name + ":" + ex.Message);
        }

        try
        {
            var seen = new HashSet<int>();
            foreach (var v in Enum.GetValues(typeof(BUFF_UNIQUE_KEYWORD)))
            {
                int kw;
                try { kw = Convert.ToInt32(v, CultureInfo.InvariantCulture); } catch { continue; }
                if (kw < 0 || !seen.Add(kw)) continue;
                buffs.Add(new KeyValuePair<int, string>(kw, v.ToString()));
            }
            buffs.Sort((a, b) => a.Key.CompareTo(b.Key));
        }
        catch (Exception ex)
        {
            Diag.Log("catalog.buff.err", ex.GetType().Name + ":" + ex.Message);
        }

        passives.AddRange(map.Values);
        passives.Sort((a, b) => a.Id.CompareTo(b.Id));

        lock (Gate)
        {
            _passives = passives;
            _buffs = buffs;
            _buffCn = buffCn;
            _gifts = gifts;
            _langNote = note;
            _revision++;
        }
        Plugin.Logger?.LogInfo($"[MirrorBoost] 被动/buff 目录 v{_revision}：被动 {passives.Count} 条，buff 关键字 {buffs.Count} 个，buff 中文名 {buffCn.Count} 条，饰品 {gifts.Count} 条");
    }

    /// <summary>按被动 ID 取描述正文（被动依赖补齐要用它解析 [关键字]）；查不到返回空串</summary>
    internal static string DescOf(int passiveId)
    {
        try
        {
            EnsureBuilt();
            List<PassiveEntry> ps;
            lock (Gate) ps = _passives;
            if (ps == null) return "";
            for (int i = 0; i < ps.Count; i++)
            {
                var e = ps[i];
                if (e != null && e.Id == passiveId) return e.Desc ?? "";
            }
        }
        catch { }
        return "";
    }

    /// <summary>配置台用：整份目录 JSON</summary>
    internal static string BuildJson()
    {
        EnsureBuilt();
        /* 被动归属：每条被动是哪些人格 / 哪些 BOSS / 哪些杂兵带的，配置台用来在条目下面标来源 */
        var ownerMap = PassiveOwner.Map();
        List<PassiveEntry> ps;
        List<KeyValuePair<int, string>> bs;
        Dictionary<string, string> cn;
        List<GiftEntry> gf;
        int rev;
        string note;
        lock (Gate)
        {
            ps = _passives;
            bs = _buffs;
            cn = _buffCn;
            gf = _gifts;
            rev = _revision;
            note = _langNote;
        }

        string ownerNote = PassiveOwner.Note;
        if (!string.IsNullOrEmpty(ownerNote)) note = (note ?? "") + "；" + ownerNote;

        var sb = new StringBuilder(1 << 18);
        sb.Append("{\"ok\":true,\"revision\":").Append(rev)
          .Append(",\"note\":\"").Append(WebServer.JsonEscape(note)).Append("\",");

        sb.Append("\"passives\":[");
        for (int i = 0; ps != null && i < ps.Count; i++)
        {
            var e = ps[i];
            if (i > 0) sb.Append(',');
            string per = PassiveOwner.NamesOf(ownerMap, e.Id, PassiveOwner.KindPersona);
            string foe = PassiveOwner.NamesOf(ownerMap, e.Id, PassiveOwner.KindEnemy);
            string abn = PassiveOwner.NamesOf(ownerMap, e.Id, PassiveOwner.KindBoss);
            sb.Append("{\"id\":").Append(e.Id)
              .Append(",\"name\":\"").Append(WebServer.JsonEscape(e.Name))
              .Append("\",\"desc\":\"").Append(WebServer.JsonEscape(Cut(e.Desc, DescLimit)))
              .Append("\",\"src\":\"").Append(WebServer.JsonEscape(e.Src))
              .Append("\",\"per\":\"").Append(WebServer.JsonEscape(per))
              .Append("\",\"foe\":\"").Append(WebServer.JsonEscape(foe))
              .Append("\",\"abn\":\"").Append(WebServer.JsonEscape(abn)).Append("\"}");
        }
        sb.Append("],\"buffs\":[");
        for (int i = 0; bs != null && i < bs.Count; i++)
        {
            if (i > 0) sb.Append(',');
            string en = bs[i].Value ?? "";
            string zh = "";
            if (cn != null && en.Length > 0 && cn.TryGetValue(en, out zh) && zh == null) zh = "";
            sb.Append("{\"kw\":").Append(bs[i].Key)
              .Append(",\"name\":\"").Append(WebServer.JsonEscape(en))
              .Append("\",\"cn\":\"").Append(WebServer.JsonEscape(zh ?? "")).Append("\"}");
        }
        sb.Append("],\"gifts\":[");
        for (int i = 0; gf != null && i < gf.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"id\":").Append(gf[i].Id)
              .Append(",\"name\":\"").Append(WebServer.JsonEscape(gf[i].Name ?? ""))
              .Append("\",\"tags\":\"").Append(WebServer.JsonEscape(gf[i].Tags ?? ""))
              .Append("\",\"cat\":\"").Append(WebServer.JsonEscape(gf[i].Cat ?? ""))
              .Append("\",\"tier\":").Append(gf[i].Tier)
              .Append(",\"up\":").Append(gf[i].MaxUp).Append('}');
        }
        sb.Append("]}");
        return sb.ToString();
    }

    private static string Cut(string s, int limit)
    {
        if (string.IsNullOrEmpty(s)) return "";
        string t = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return t.Length <= limit ? t : t.Substring(0, limit) + "…";
    }

    /* ---------------- Lang 定位 ---------------- */

    /// <summary>游戏 Lang 目录下当前语言那个子目录（读 config.json 的 lang，读不到就找带 Passives.json 的）</summary>
    private static string LangDir()
    {
        string root = "";
        try
        {
            string dataDir = UnityEngine.Application.dataPath;
            if (!string.IsNullOrEmpty(dataDir)) root = Path.Combine(dataDir, "Lang");
        }
        catch { }
        if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) return "";

        string lang = "";
        try
        {
            string cfg = Path.Combine(root, "config.json");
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

        if (lang.Length > 0)
        {
            string d = Path.Combine(root, lang);
            if (Directory.Exists(d)) return d;
        }

        try
        {
            foreach (string d in Directory.GetDirectories(root))
            {
                if (File.Exists(Path.Combine(d, "Passives.json"))) return d;
            }
        }
        catch { }
        return "";
    }

    /* ---------------- buff 中文名扫描 ---------------- */

    /// <summary>
    /// Bufs*.json：dataList 里每条是 {"id":"Enhancement","name":"强壮","desc":"..."}。
    /// id 就是 BUFF_UNIQUE_KEYWORD 的枚举名，name 是官方中文名，两者一一对应。
    /// </summary>
    private static void ParseBuffNames(string file, Dictionary<string, string> map)
    {
        string json;
        try { json = File.ReadAllText(file, Encoding.UTF8); }
        catch { return; }
        if (string.IsNullOrEmpty(json)) return;

        int n = json.Length;
        int i = 0;
        string curId = null;

        while (i < n)
        {
            int q = json.IndexOf('"', i);
            if (q < 0) break;

            var kb = new StringBuilder(24);
            int p = q + 1;
            while (p < n && json[p] != '"')
            {
                if (json[p] == '\\' && p + 1 < n) p++;
                kb.Append(json[p]);
                p++;
            }
            string key = kb.ToString();

            int colon = p < n ? json.IndexOf(':', p) : -1;
            if (colon < 0) break;
            int v = colon + 1;
            while (v < n && char.IsWhiteSpace(json[v])) v++;
            if (v >= n) break;
            if (json[v] != '"') { i = v + 1; continue; }

            string s = ReadString(json, v, out int end);
            i = end;

            if (key == "id") curId = s;
            else if (key == "name" && !string.IsNullOrEmpty(curId) && !string.IsNullOrEmpty(s))
            {
                if (!map.ContainsKey(curId)) map[curId] = s.Trim();
            }
        }
    }

    /* ---------------- 饰品 JSON 扫描 ---------------- */

    /// <summary>
    /// EGOgift*.json：dataList 里每条是 {"id":9001,"name":"…","desc":"…","simpleDesc":[…]}。
    /// 只要 id 和名字；EgoGiftCategory.json 是关键字分类表（id 是字符串），跳过。
    /// </summary>
    private static void ParseGiftFile(string file, Dictionary<int, GiftEntry> map)
    {
        string fname;
        try { fname = Path.GetFileNameWithoutExtension(file); }
        catch { return; }
        if (fname.IndexOf("Category", StringComparison.OrdinalIgnoreCase) >= 0) return;

        /* 分类名取文件名去掉 EGOgift_ 前缀，配置台里当分组标签用 */
        string cat = fname;
        int us = cat.IndexOf('_');
        if (us >= 0 && us + 1 < cat.Length) cat = cat.Substring(us + 1);

        string json;
        try { json = File.ReadAllText(file, Encoding.UTF8); }
        catch { return; }
        if (string.IsNullOrEmpty(json)) return;

        int n = json.Length;
        int i = 0;
        GiftEntry cur = null;

        while (i < n)
        {
            int q = json.IndexOf('"', i);
            if (q < 0) break;

            var kb = new StringBuilder(16);
            int p = q + 1;
            while (p < n && json[p] != '"')
            {
                if (json[p] == '\\' && p + 1 < n) p++;
                kb.Append(json[p]);
                p++;
            }
            string key = kb.ToString();

            int colon = p < n ? json.IndexOf(':', p) : -1;
            if (colon < 0) break;
            int v = colon + 1;
            while (v < n && char.IsWhiteSpace(json[v])) v++;
            if (v >= n) break;

            if (json[v] == '"')
            {
                string s = ReadString(json, v, out int end);
                i = end;
                if (cur != null && key == "name" && string.IsNullOrEmpty(cur.Name)) cur.Name = s.Trim();
                /* desc / simpleDesc 只攒起来算分类标签：饰品效果写在描述里，关键字命中就是它的机制 */
                else if (cur != null && (key == "desc" || key == "simpleDesc")) cur.Text = cur.Text.Length == 0 ? s : cur.Text + " " + s;
            }
            else
            {
                int e2 = v;
                while (e2 < n && (char.IsDigit(json[e2]) || json[e2] == '-' || json[e2] == '+' || json[e2] == '.')) e2++;
                string raw = e2 > v ? json.Substring(v, e2 - v) : "";
                i = e2 > v ? e2 : v + 1;

                if (key == "id")
                {
                    FlushGift(map, cur, cat);
                    cur = new GiftEntry();
                    cur.Cat = cat;
                    int idv;
                    cur.Id = int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out idv) ? idv : -1;
                }
            }
        }
        FlushGift(map, cur, cat);
    }

    /* ---------------- 饰品档次 / 可升级档 ---------------- */

    /// <summary>
    /// 给目录里的饰品补「档次（TIER_1~TIER_5）」和「可升级档（0 不能升 / 1 到＋ / 2 到＋＋）」。
    /// 主路径读游戏静态表；静态表拿不到时退回 Lang 里的档名链（9003 → 19003 → 29003）。
    /// </summary>
    private static void FillGiftMeta(List<GiftEntry> gifts, HashSet<int> langIds)
    {
        if (gifts == null || gifts.Count == 0) return;

        var tiers = new Dictionary<int, int>();
        var ups = new Dictionary<int, int>();

        try
        {
            var sdm = Singleton<StaticDataManager>.Instance;
            if (sdm != null)
            {
                /* 镜牢饰品表 */
                try
                {
                    var ml = sdm.MirrorDungeonEgoGiftList;
                    if (ml != null) FillGiftMetaFrom(ml.GetList(), tiers, ups);
                }
                catch { }
                /* 故事迷宫饰品表 */
                try
                {
                    var sl = sdm._storydungeon_egoGiftList;
                    if (sl != null) FillGiftMetaFrom(sl.GetList(), tiers, ups);
                }
                catch { }
            }
        }
        catch (Exception ex) { Diag.Log("catalog.gift.meta", ex.GetType().Name + ":" + ex.Message); }

        for (int i = 0; i < gifts.Count; i++)
        {
            var g = gifts[i];
            int tier, up;
            if (tiers.TryGetValue(g.Id, out tier)) g.Tier = tier;
            if (ups.TryGetValue(g.Id, out up)) g.MaxUp = up;
            else g.MaxUp = LangUpgradeDepth(langIds, g.Id);
        }

        /* 统计日志：确认静态表档次到底有没有读到（T0 = 没读到档次） */
        try
        {
            int t0 = 0, t1 = 0, t2 = 0, t3 = 0, t4 = 0, t5 = 0, canUp = 0;
            for (int i = 0; i < gifts.Count; i++)
            {
                switch (gifts[i].Tier)
                {
                    case 1: t1++; break;
                    case 2: t2++; break;
                    case 3: t3++; break;
                    case 4: t4++; break;
                    case 5: t5++; break;
                    default: t0++; break;
                }
                if (gifts[i].MaxUp > 0) canUp++;
            }
            Plugin.Logger?.LogInfo("[MirrorBoost] 饰品档次统计：共 " + gifts.Count + " 件，T0=" + t0
                + " T1=" + t1 + " T2=" + t2 + " T3=" + t3 + " T4=" + t4 + " T5=" + t5
                + "，可升级 " + canUp + " 件");
        }
        catch { }
    }

    private static void FillGiftMetaFrom(Il2CppSystem.Collections.Generic.List<EGOGiftStaticData> arr, Dictionary<int, int> tiers, Dictionary<int, int> ups)
    {
        if (arr == null) return;
        int n = arr.Count;
        for (int i = 0; i < n; i++)
        {
            EGOGiftStaticData e;
            try { e = arr[i]; }
            catch { continue; }
            AddGiftMeta(e, tiers, ups);
        }
    }

    private static void FillGiftMetaFrom(Il2CppSystem.Collections.Generic.List<EGOGiftStaticData_MirrorDungeon> arr, Dictionary<int, int> tiers, Dictionary<int, int> ups)
    {
        if (arr == null) return;
        int n = arr.Count;
        for (int i = 0; i < n; i++)
        {
            EGOGiftStaticData e;
            try { e = arr[i]; }
            catch { continue; }
            AddGiftMeta(e, tiers, ups);
        }
    }

    private static void AddGiftMeta(EGOGiftStaticData e, Dictionary<int, int> tiers, Dictionary<int, int> ups)
    {
        if (e == null) return;

        int id;
        try { id = e.ID; } catch { return; }
        if (id <= 0) return;

        int tier;
        if (!tiers.ContainsKey(id) && TryReadTier(e, out tier)) tiers[id] = tier;

        if (!ups.ContainsKey(id))
        {
            int len = 0;
            try { if (e.UpgradeDataList != null) len = e.UpgradeDataList.Count; } catch { }
            /* upgradeDataList 每一条就是一个档位：1 条=原样，2 条=＋，3 条=＋＋ */
            ups[id] = len - 1 < 0 ? 0 : (len - 1 > 2 ? 2 : len - 1);
        }
    }

    /// <summary>
    /// 读饰品档次：主路径读静态表里强类型的 Tag 集合（MIRRORDUNGEON_EGOGIFT_TAG.TIER_n），
    /// 静态表里 e.tag 字符串数组在原版是空的，只能当兜底。
    /// </summary>
    private static bool TryReadTier(EGOGiftStaticData e, out int tier)
    {
        tier = 0;
        try
        {
            var set = e.Tag;
            if (set != null)
            {
                if (set.Contains(MIRRORDUNGEON_EGOGIFT_TAG.TIER_1)) { tier = 1; return true; }
                if (set.Contains(MIRRORDUNGEON_EGOGIFT_TAG.TIER_2)) { tier = 2; return true; }
                if (set.Contains(MIRRORDUNGEON_EGOGIFT_TAG.TIER_3)) { tier = 3; return true; }
                if (set.Contains(MIRRORDUNGEON_EGOGIFT_TAG.TIER_4)) { tier = 4; return true; }
                if (set.Contains(MIRRORDUNGEON_EGOGIFT_TAG.TIER_5)) { tier = 5; return true; }
                if (set.Contains(MIRRORDUNGEON_EGOGIFT_TAG.EXTRA_TIER1)) { tier = 1; return true; }
                if (set.Contains(MIRRORDUNGEON_EGOGIFT_TAG.EXTRA_TIER2)) { tier = 2; return true; }
                if (set.Contains(MIRRORDUNGEON_EGOGIFT_TAG.EXTRA_TIER3)) { tier = 3; return true; }
                if (set.Contains(MIRRORDUNGEON_EGOGIFT_TAG.EXTRA_TIER4)) { tier = 4; return true; }
            }
        }
        catch { }
        try
        {
            var tags = e.tag;
            if (tags == null) return false;
            int n = tags.Length;
            for (int i = 0; i < n; i++)
            {
                string name;
                try { name = tags[i]; } catch { continue; }
                if (string.IsNullOrEmpty(name)) continue;
                if (name.IndexOf("TIER", StringComparison.OrdinalIgnoreCase) < 0) continue;
                for (int c = 0; c < name.Length; c++)
                {
                    if (name[c] >= '1' && name[c] <= '9')
                    {
                        tier = name[c] - '0';
                        return true;
                    }
                }
            }
        }
        catch { }
        return false;
    }

    /// <summary>Lang 兜底：id+10000 存在就是能到 ＋，+20000 也存在就是能到 ＋＋</summary>
    private static int LangUpgradeDepth(HashSet<int> ids, int id)
    {
        if (id <= 0 || ids == null) return 0;
        if (ids.Contains(id + 20000)) return 2;
        if (ids.Contains(id + 10000)) return 1;
        return 0;
    }

    /* 饰品分类标签：顺序即配置台侧栏的展示顺序，前四类按用户点名的次序排 */
    private static readonly string[] GiftTagOrder = { "震颤", "流血", "突刺", "烧伤", "破裂", "沉沦", "呼吸法", "充能", "斩击", "打击" };

    /// <summary>
    /// 各个标签的判定关键字。英文取游戏自带 EgoGiftCategory.json 的官方分类 ID
    /// （Combustion/Laceration/Vibration/Burst/Sinking/Breath/Charge/Slash/Penetrate/Hit），
    /// 描述里以 [PenetrateDamageUp] 这类词出现，英文按大小写敏感匹配，中文取官方译名。
    /// </summary>
    private static readonly string[][] GiftTagKeys =
    {
        new[] { "Vibration", "震颤" },
        new[] { "Laceration", "流血", "出血" },
        new[] { "Penetrate", "突刺", "穿刺" },
        new[] { "Combustion", "烧伤", "燃烧" },
        new[] { "Burst", "破裂" },
        new[] { "Sinking", "沉沦", "沉溺" },
        new[] { "Breath", "呼吸" },
        new[] { "Charge", "充能" },
        new[] { "Slash", "斩击" },
        new[] { "Hit", "打击" },
    };

    /// <summary>按饰品描述里的效果关键字打标签，逗号分隔；一个都没命中就归「泛用」</summary>
    private static string GiftTags(string text)
    {
        if (string.IsNullOrEmpty(text)) return "泛用";
        var sb = new StringBuilder(24);
        int n = Math.Min(GiftTagOrder.Length, GiftTagKeys.Length);
        for (int i = 0; i < n; i++)
        {
            var keys = GiftTagKeys[i];
            bool hit = false;
            for (int k = 0; k < keys.Length; k++)
            {
                /* 英文枚举名大小写敏感，避免 white/hit 这种小写词误判；中文没有大小写，走同一套比对 */
                if (text.IndexOf(keys[k], StringComparison.Ordinal) >= 0) { hit = true; break; }
            }
            if (!hit) continue;
            if (sb.Length > 0) sb.Append(',');
            sb.Append(GiftTagOrder[i]);
        }
        return sb.Length > 0 ? sb.ToString() : "泛用";
    }

    private static void FlushGift(Dictionary<int, GiftEntry> map, GiftEntry cur, string cat)
    {
        if (cur == null || cur.Id <= 0) return;
        if (map.ContainsKey(cur.Id)) return;
        if (string.IsNullOrEmpty(cur.Name)) cur.Name = "饰品 " + cur.Id;
        if (string.IsNullOrEmpty(cur.Cat)) cur.Cat = cat ?? "";
        cur.Tags = GiftTags(cur.Text);
        map[cur.Id] = cur;
    }

    /* ---------------- 被动 JSON 扫描 ---------------- */

    /// <summary>够用的扫描：按出现顺序把 "id" / "name" / "desc" 三个键拼成条目（id 是数字型也能吃）</summary>
    private static void ParsePassiveFile(string file, string src, Dictionary<int, PassiveEntry> map)
    {
        string json;
        try { json = File.ReadAllText(file, Encoding.UTF8); }
        catch { return; }
        if (string.IsNullOrEmpty(json)) return;

        int n = json.Length;
        int i = 0;
        PassiveEntry cur = null;

        while (i < n)
        {
            int q = json.IndexOf('"', i);
            if (q < 0) break;

            var kb = new StringBuilder(16);
            int p = q + 1;
            while (p < n && json[p] != '"')
            {
                if (json[p] == '\\' && p + 1 < n) p++;
                kb.Append(json[p]);
                p++;
            }
            string key = kb.ToString();

            int colon = p < n ? json.IndexOf(':', p) : -1;
            if (colon < 0) break;
            int v = colon + 1;
            while (v < n && char.IsWhiteSpace(json[v])) v++;
            if (v >= n) break;

            if (json[v] == '"')
            {
                string s = ReadString(json, v, out int end);
                i = end;
                if (cur == null) cur = new PassiveEntry();
                if (key == "id") { int idv; if (int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out idv)) cur.Id = idv; }
                else if (key == "name") cur.Name = s;
                else if (key == "desc") cur.Desc = s;
            }
            else
            {
                int e2 = v;
                while (e2 < n && (char.IsDigit(json[e2]) || json[e2] == '-' || json[e2] == '+' || json[e2] == '.')) e2++;
                string raw = e2 > v ? json.Substring(v, e2 - v) : "";
                i = e2 > v ? e2 : v + 1;

                if (key == "id")
                {
                    Flush(map, cur, src);
                    cur = new PassiveEntry();
                    int idv;
                    cur.Id = int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out idv) ? idv : -1;
                }
            }
        }
        Flush(map, cur, src);
    }

    private static void Flush(Dictionary<int, PassiveEntry> map, PassiveEntry cur, string src)
    {
        if (cur == null || cur.Id <= 0) return;
        if (map.ContainsKey(cur.Id)) return;
        if (string.IsNullOrEmpty(cur.Name)) cur.Name = "被动 " + cur.Id;
        cur.Src = src ?? "";
        map[cur.Id] = cur;
    }

    /// <summary>从 json[pos]=='"' 处读一个字符串值，end 返回收尾引号之后的位置</summary>
    private static string ReadString(string json, int pos, out int end)
    {
        var sb = new StringBuilder(64);
        int n = json.Length;
        int r = pos + 1;
        while (r < n && json[r] != '"')
        {
            if (json[r] == '\\' && r + 1 < n)
            {
                char c = json[r + 1];
                if (c == 'n') sb.Append('\n');
                else if (c == 't') sb.Append('\t');
                else if (c == 'r') { }
                else if (c == 'u' && r + 5 < n)
                {
                    int cp;
                    if (int.TryParse(json.Substring(r + 2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out cp))
                    {
                        sb.Append((char)cp);
                        r += 6;
                        continue;
                    }
                    sb.Append(c);
                }
                else sb.Append(c);
                r += 2;
                continue;
            }
            sb.Append(json[r]);
            r++;
        }
        end = r + 1;
        return sb.ToString();
    }
}
