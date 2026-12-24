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

    private static readonly object Gate = new object();
    private static List<PassiveEntry> _passives;
    private static List<KeyValuePair<int, string>> _buffs;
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
            _langNote = note;
            _revision++;
        }
        Plugin.Logger?.LogInfo($"[MirrorBoost] 被动/buff 目录 v{_revision}：被动 {passives.Count} 条，buff 关键字 {buffs.Count} 个，buff 中文名 {buffCn.Count} 条");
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
        int rev;
        string note;
        lock (Gate)
        {
            ps = _passives;
            bs = _buffs;
            cn = _buffCn;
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
