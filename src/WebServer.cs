using System;
using System.IO;
using System.Net;
using System.Text;
using System.Threading;

namespace MirrorBoost;

internal static class WebServer
{
    private const int BasePort = 18859;
    private const int MaxPortAttempts = 20;

    private static HttpListener _listener;
    private static int _port;
    private static string _modDir = "";
    private static volatile bool _running;

    public static string BaseUrl => _port > 0 ? $"http://127.0.0.1:{_port}/" : "";

    public static int Port => _port;

    public static bool IsRunning => _running && _listener != null && _listener.IsListening;

    /// <summary>用默认浏览器打开配置台（必要时先拉起服务）</summary>
    public static void OpenInBrowser()
    {
        try
        {
            if (!IsRunning) Start(_modDir);
            if (!IsRunning)
            {
                Plugin.Logger?.LogWarning("[MirrorBoost] 无法打开浏览器：本地服务未启动");
                return;
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = BaseUrl,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning("[MirrorBoost] 打开浏览器失败: " + ex.Message);
        }
    }

    public static void Start(string modDir)
    {
        _modDir = modDir ?? "";
        for (int i = 0; i < MaxPortAttempts; i++)
        {
            int port = BasePort + i;
            try
            {
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                listener.Start();
                _listener = listener;
                _port = port;
                _running = true;
                var thread = new Thread(Loop) { IsBackground = true, Name = "MirrorBoostWeb" };
                thread.Start();
                Plugin.Logger?.LogInfo($"[MirrorBoost] 配置台已启动 {BaseUrl}");
                return;
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning($"[MirrorBoost] 端口 {port} 占用: {ex.Message}");
            }
        }
        Plugin.Logger?.LogError("[MirrorBoost] 配置台启动失败：没有可用端口");
    }

    private static void Loop()
    {
        while (_running && _listener != null && _listener.IsListening)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = _listener.GetContext();
            }
            catch
            {
                break;
            }
            try
            {
                Handle(ctx);
            }
            catch (Exception ex)
            {
                try { WriteText(ctx.Response, 500, "text/plain", "error: " + ex.Message); } catch { }
            }
        }
    }

    private static void Handle(HttpListenerContext ctx)
    {
        string path = (ctx.Request.Url?.AbsolutePath ?? "/").ToLowerInvariant();
        string method = ctx.Request.HttpMethod ?? "GET";

        if (method == "POST" && path == "/api/set")
        {
            // 请求体就是一份 key=value 配置行，整份覆盖
            string body = ReadBody(ctx.Request);
            string reason;
            if (!BoostConfig.ApplyLines(body, out reason))
            {
                WriteJson(ctx.Response, "{\"ok\":false,\"error\":\"" + JsonEscape(reason ?? "配置写入被拒绝") + "\"}");
                return;
            }
            WriteJson(ctx.Response, BuildState());
            return;
        }

        if (method == "POST" && path == "/api/gauntlet/start")
        {
            // 配置台「开始连战」：body 为 {"stages":[980101,980103,...]}，顺序即波次顺序
            var gauntletBody = ReadBody(ctx.Request);
            int[] stages = ParseIntList(gauntletBody, "stages");
            if (stages == null || stages.Length == 0)
            {
                WriteJson(ctx.Response, "{\"ok\":false,\"error\":\"未选择连战节点\"}");
                return;
            }
            int[] counts = ParseIntList(gauntletBody, "counts");
            // 每波自选敌人："waveUnits":["980201x1x85x1,8001x2x85x1","","..."]，留空 = 用节点默认单位
            string[] waveUnits = ParseStringList(gauntletBody, "waveUnits");
            // 每波站位表："wavePos":[12345,0,...]，0 / 缺省 = 用节点原生站位
            int[] wavePos = ParseIntList(gauntletBody, "wavePos");
            GauntletRunner.Request(stages, counts, waveUnits, wavePos);
            WriteJson(ctx.Response, BuildState());
            return;
        }

        if (method == "POST" && path == "/api/bossclear")
        {
            // 配置台「清空列表」：清采集到的 BOSS buff；purge=1 时连这些条目的 BOSS 档上限一起清掉
            string purge = ctx.Request.QueryString["purge"] ?? "";
            BossBuffScan.ClearAll();
            if (purge == "1") BoostConfig.PurgeBossCustom();
            WriteJson(ctx.Response, BuildState());
            return;
        }

        if (method == "POST" && path == "/api/passiveclear")
        {
            // 配置台「我方被动 · 清空列表」：清采集到的被动；purge=1 时连挂上的被动和行内人格一起清掉
            string purge = ctx.Request.QueryString["purge"] ?? "";
            PassiveScan.ClearAll();
            /* 清空后一律把自动采集关掉（写进 passive.scan=0，重启游戏也不会自己长回来），要用时在配置台点「采集：开」 */
            BoostConfig.SetPassiveScan(false);
            if (purge == "1") BoostConfig.PurgePassive();
            WriteJson(ctx.Response, BuildState());
            return;
        }

        if (method == "POST" && path == "/api/buffvalue/set")
        {
            // 配置台「我方 buff 数值」：请求体是整份覆盖配置
            //   stack.关键字=层数      这类 buff 施加到我方时补到多少层
            //   val.关键字.序号=数值   这条 buff 第几项能力给多少数值
            string body = ReadBody(ctx.Request);
            /* 空体直接挡掉：宁可报错，也不要把已有配置整份抹成空 */
            if (string.IsNullOrWhiteSpace(body))
            {
                Plugin.Logger?.LogWarning("[MirrorBoost] buffvalue/set 收到空配置，已拒绝写入");
                WriteJson(ctx.Response, "{\"ok\":false,\"error\":\"收到空配置，已忽略（要清空请用清空按钮）\"}");
                return;
            }
            if (!BuffValueScan.ApplyCfgLines(body))
            {
                WriteJson(ctx.Response, "{\"ok\":false,\"error\":\"buff 数值配置解析失败，请查看日志\"}");
                return;
            }
            /* 保存即生效：数值当场压写，层数当场补到目标值 */
            BuffValueScan.ApplyNow();
            WriteJson(ctx.Response, BuildState());
            return;
        }

        if (method == "POST" && path == "/api/buffvalue/clear")
        {
            // 配置台「清空列表」：清 buff 数值采集；purge=1 时连覆盖配置一起清掉
            //   side=foe 只清敌方、side=mine 只清我方，不传则两侧一起清
            string purge = ctx.Request.QueryString["purge"] ?? "";
            string sd = ctx.Request.QueryString["side"] ?? "";
            int side = sd == "foe" ? BuffValueScan.SideFoe : (sd == "mine" ? BuffValueScan.SideMine : -1);
            if (purge == "1") BuffValueScan.ClearAllAndCfg(side);
            else BuffValueScan.ClearAll(side);
            WriteJson(ctx.Response, BuildState());
            return;
        }

        if (path == "/api/presets")
        {
            // 预设列表（名字 + 目录），前端顶部下拉用
            WriteJson(ctx.Response, BuildState());
            return;
        }

        if (method == "POST" && path == "/api/preset/save")
        {
            string name = PresetNameOf(ctx.Request);
            if (!BoostConfig.IsValidPresetName(name))
            {
                WriteJson(ctx.Response, Error("预设名不合法（不能为空、不超过 40 字、不能含 \\ / : * ? \" < > |）"));
                return;
            }
            if (!BoostConfig.SavePreset(name))
            {
                WriteJson(ctx.Response, Error("预设保存失败，请查看日志"));
                return;
            }
            WriteJson(ctx.Response, BuildState());
            return;
        }

        if (method == "POST" && path == "/api/preset/load")
        {
            string name = PresetNameOf(ctx.Request);
            if (!BoostConfig.LoadPreset(name))
            {
                WriteJson(ctx.Response, Error("预设载入失败：预设不存在或读取失败"));
                return;
            }
            WriteJson(ctx.Response, BuildState());
            return;
        }

        if (method == "POST" && path == "/api/preset/del")
        {
            string name = PresetNameOf(ctx.Request);
            if (!BoostConfig.DeletePreset(name))
            {
                WriteJson(ctx.Response, Error("预设删除失败：预设不存在或无法删除"));
                return;
            }
            WriteJson(ctx.Response, BuildState());
            return;
        }

        if (path == "/api/catalog")
        {
            // 配置台「被动 / Buff 指派」页：全量被动（游戏 Lang）+ 全部 buff 主关键字；?refresh=1 强制重建
            if (ctx.Request.QueryString["refresh"] == "1") Catalog.Rebuild();
            WriteJson(ctx.Response, Catalog.BuildJson());
            return;
        }

        if (path == "/api/enemy/units")
        {
            // 配置台「选 boss / 小怪」用的敌方单位目录，?refresh=1 强制重建
            if (ctx.Request.QueryString["refresh"] == "1") EnemyCatalog.Rebuild();
            WriteJson(ctx.Response, BuildEnemyUnits());
            return;
        }

        if (path == "/api/enemy/positions")
        {
            // 配置台「站位预览 / 站位适配」用的站位表，?refresh=1 强制重建
            if (ctx.Request.QueryString["refresh"] == "1") StageProbe.Rebuild();
            WriteJson(ctx.Response, BuildPositions());
            return;
        }

        if (path == "/api/state" || path == "/api/ping")
        {
            WriteJson(ctx.Response, BuildState());
            return;
        }

        if (path != null && path.StartsWith("/icons/", StringComparison.Ordinal))
        {
            WriteIcon(ctx, path.Substring("/icons/".Length), "icons");
            return;
        }

        if (path != null && path.StartsWith("/persona/", StringComparison.Ordinal))
        {
            WriteIcon(ctx, path.Substring("/persona/".Length), "persona");
            return;
        }

        if (path != null && path.StartsWith("/gift/", StringComparison.Ordinal))
        {
            WriteIcon(ctx, path.Substring("/gift/".Length), "gift");
            return;
        }

        if (path == "/" || path == "/index.html")
        {
            byte[] html = LoadIndex();
            if (html == null)
            {
                WriteText(ctx.Response, 404, "text/plain", "web/index.html 缺失");
                return;
            }
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            /* 配置台每次都要取最新的：浏览器缓存旧页面会导致「改了没反应 / 英文没汉化」的假象 */
            ctx.Response.Headers["Cache-Control"] = "no-store, no-cache, must-revalidate, max-age=0";
            ctx.Response.Headers["Pragma"] = "no-cache";
            ctx.Response.Headers["Expires"] = "0";
            ctx.Response.ContentLength64 = html.Length;
            using (var os = ctx.Response.OutputStream) os.Write(html, 0, html.Length);
            ctx.Response.Close();
            return;
        }

        WriteText(ctx.Response, 404, "text/plain", "not found");
    }

    private static string BuildState()
    {
        return "{\"ok\":true,\"version\":\"" + Plugin.PluginVersion +
               "\",\"lines\":\"" + JsonEscape(BoostConfig.DumpLines()) +
               "\",\"presets\":" + BuildPresets(BoostConfig.ListPresets()) +
               ",\"presetsDir\":\"" + JsonEscape(BoostConfig.PresetsDir) +
               "\",\"challenge\":" + (BoostConfig.ChallengeFlip ? 1 : 0) +
               ",\"hotkeyOff\":" + (BoostConfig.HotkeyOff ? 1 : 0) +
               ",\"hotkeyKey\":\"" + JsonEscape(HotkeyModule.KeyName) + "\"" +
               ",\"units\":" + BuildUnits(BoostConfig.SeenSnapshot()) +
               ",\"foeUnits\":" + BuildUnits(BoostConfig.FoeSeenSnapshot()) +
               ",\"bossSeen\":" + BuildUnits(BoostConfig.BossSeenSnapshot()) +
               ",\"bossBuffs\":" + BossBuffScan.BuildJson() +
               ",\"passives\":" + PassiveScan.BuildJson() +
               ",\"buffValues\":" + BuffValueScan.BuildJson() +
               ",\"liveUnits\":" + LiveScan.BuildJson() +
               ",\"buffValueCfg\":\"" + JsonEscape(BuffValueScan.DumpCfg()) + "\"" +
               ",\"gauntlet\":{\"status\":\"" + JsonEscape(GauntletRunner.StatusText) +
               "\",\"inLobby\":" + (GauntletRunner.InLobby ? 1 : 0) +
               ",\"busy\":" + (GauntletRunner.Busy ? 1 : 0) + "}" +
               ",\"giftNative\":" + BoostNativeGiftManager.StatusJson() +
               ",\"giftAbilityDiag\":" + BoostNativeGiftManager.GiftAbilityDiagJson() +
               ",\"port\":" + _port + "}";
    }

    /// <summary>从 {"stages":[980101,980102],"counts":[1,3]} 里取出指定名字的数组，保持顺序</summary>
    private static int[] ParseIntList(string body, string keyName)
    {
        try
        {
            if (string.IsNullOrEmpty(body)) return null;
            int key = body.IndexOf("\"" + keyName + "\"", StringComparison.Ordinal);
            if (key < 0) return null;
            int open = body.IndexOf('[', key);
            if (open < 0) return null;
            int close = body.IndexOf(']', open);
            if (close < 0) return null;

            string inner = body.Substring(open + 1, close - open - 1);
            var list = new System.Collections.Generic.List<int>();
            foreach (string part in inner.Split(','))
            {
                string t = part.Trim().Trim('"');
                if (t.Length == 0) continue;
                int v;
                if (int.TryParse(t, out v)) list.Add(v);
            }
            return list.ToArray();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>从 {"waveUnits":["980201x1,8001x2",""]} 里取出字符串数组，保持顺序与空位</summary>
    private static string[] ParseStringList(string body, string keyName)
    {
        try
        {
            if (string.IsNullOrEmpty(body)) return null;
            int key = body.IndexOf("\"" + keyName + "\"", StringComparison.Ordinal);
            if (key < 0) return null;
            int open = body.IndexOf('[', key);
            if (open < 0) return null;

            var list = new System.Collections.Generic.List<string>();
            var sb = new StringBuilder();
            bool inStr = false;
            for (int i = open + 1; i < body.Length; i++)
            {
                char c = body[i];
                if (inStr)
                {
                    if (c == '\\' && i + 1 < body.Length) { sb.Append(body[i + 1]); i++; continue; }
                    if (c == '"') { inStr = false; list.Add(sb.ToString()); sb.Length = 0; continue; }
                    sb.Append(c);
                    continue;
                }
                if (c == '"') { inStr = true; continue; }
                if (c == ']') break;
            }
            return list.ToArray();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>敌方单位目录：{"ok":true,"revision":N,"units":[{"id":..,"name":"..","boss":0/1,"startSlot":..,"maxSlot":..}]}</summary>
    private static string BuildEnemyUnits()
    {
        var list = EnemyCatalog.All();
        var sb = new StringBuilder("{\"ok\":true,\"revision\":");
        sb.Append(EnemyCatalog.Revision).Append(",\"units\":[");
        for (int i = 0; i < list.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"id\":").Append(list[i].Id)
              .Append(",\"name\":\"").Append(JsonEscape(list[i].Name))
              .Append("\",\"boss\":").Append(list[i].Boss ? 1 : 0)
              .Append(",\"startSlot\":").Append(list[i].StartSlot)
              .Append(",\"maxSlot\":").Append(list[i].MaxSlot)
              .Append('}');
        }
        sb.Append("]}");
        return sb.ToString();
    }

    /// <summary>站位表：{"ok":true,"revision":N,"positions":[{"id":..,"best":人数,"pts":[[x,y],..],"use":{"3":12}}]}</summary>
    private static string BuildPositions()
    {
        var list = StageProbe.All();
        var sb = new StringBuilder("{\"ok\":true,\"revision\":");
        sb.Append(StageProbe.Revision).Append(",\"positions\":[");
        for (int i = 0; i < list.Count; i++)
        {
            StageProbe.PosSet ps = list[i];
            if (i > 0) sb.Append(',');
            sb.Append("{\"id\":").Append(ps.Id)
              .Append(",\"best\":").Append(ps.BestPeople)
              .Append(",\"n\":").Append(ps.Xs.Count)
              .Append(",\"dy\":").Append(ps.FocusY.ToString("0.###"))
              .Append(",\"dz\":").Append(ps.FocusZ.ToString("0.###"))
              .Append(",\"pts\":[");
            for (int k = 0; k < ps.Xs.Count; k++)
            {
                if (k > 0) sb.Append(',');
                sb.Append('[').Append(ps.Xs[k].ToString("0.###")).Append(',').Append(ps.Ys[k].ToString("0.###")).Append(']');
            }
            sb.Append("],\"use\":{");
            bool first = true;
            foreach (System.Collections.Generic.KeyValuePair<int, int> kv in ps.PeopleUse)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append('"').Append(kv.Key).Append("\":").Append(kv.Value);
            }
            sb.Append("}}");
        }
        sb.Append("]}");
        return sb.ToString();
    }

    /// <summary>从 {"stages":[980101,980102]} 里取出节点 ID 列表，保持顺序</summary>
    private static int[] ParseStageList(string body)
    {
        try
        {
            if (string.IsNullOrEmpty(body)) return null;
            int key = body.IndexOf("\"stages\"", StringComparison.Ordinal);
            if (key < 0) return new int[0];
            int open = body.IndexOf('[', key);
            if (open < 0) return new int[0];
            int close = body.IndexOf(']', open);
            if (close < 0) return new int[0];

            string inner = body.Substring(open + 1, close - open - 1);
            var list = new System.Collections.Generic.List<int>();
            foreach (string part in inner.Split(','))
            {
                string t = part.Trim().Trim('"');
                if (t.Length == 0) continue;
                int v;
                if (int.TryParse(t, out v) && v > 0) list.Add(v);
            }
            return list.ToArray();
        }
        catch
        {
            return null;
        }
    }

    private static string Error(string msg)
    {
        return "{\"ok\":false,\"error\":\"" + JsonEscape(msg) + "\",\"presets\":"
               + BuildPresets(BoostConfig.ListPresets())
               + ",\"presetsDir\":\"" + JsonEscape(BoostConfig.PresetsDir) + "\"}";
    }

    /// <summary>预设名：优先 ?name=，其次请求体纯文本</summary>
    private static string PresetNameOf(HttpListenerRequest req)
    {
        try
        {
            string q = req.QueryString["name"];
            if (!string.IsNullOrEmpty(q)) return q.Trim();
            string body = ReadBody(req);
            return (body ?? "").Trim();
        }
        catch
        {
            return "";
        }
    }

    private static string BuildPresets(System.Collections.Generic.List<string> names)
    {
        var sb = new StringBuilder("[");
        for (int i = 0; i < names.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append('"').Append(JsonEscape(names[i])).Append('"');
        }
        sb.Append(']');
        return sb.ToString();
    }

    /// <summary>已见过的单位列表，供配置台勾选</summary>
    private static string BuildUnits(System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<int, string>> list)
    {
        var sb = new StringBuilder("[");
        for (int i = 0; i < list.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append("{\"id\":").Append(list[i].Key)
              .Append(",\"name\":\"").Append(JsonEscape(list[i].Value)).Append("\"}");
        }
        sb.Append(']');
        return sb.ToString();
    }

    internal static string JsonEscape(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length + 8);
        foreach (char c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    private static byte[] LoadIndex()
    {
        try
        {
            string file = Path.Combine(_modDir, "web", "index.html");
            if (!File.Exists(file)) return null;
            return File.ReadAllBytes(file);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>给配置台发图片（buff 图标 / 人格头像）。只认「数字.png」这种纯文件名，拒绝任何路径跳转。</summary>
    private static void WriteIcon(HttpListenerContext ctx, string name, string sub)
    {
        try
        {
            string pure = Path.GetFileName(name ?? "");
            bool safe = pure.Length > 4 && pure.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
            if (safe)
            {
                for (int i = 0; i < pure.Length - 4; i++)
                {
                    if (!char.IsDigit(pure[i])) { safe = false; break; }
                }
            }
            if (!safe)
            {
                WriteText(ctx.Response, 404, "text/plain", "not found");
                return;
            }

            string file = Path.Combine(_modDir, "web", sub, pure);
            if (!File.Exists(file))
            {
                WriteText(ctx.Response, 404, "text/plain", "not found");
                return;
            }

            byte[] data = File.ReadAllBytes(file);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "image/png";
            ctx.Response.Headers["Cache-Control"] = "max-age=604800";
            ctx.Response.ContentLength64 = data.Length;
            using (var os = ctx.Response.OutputStream) os.Write(data, 0, data.Length);
            ctx.Response.Close();
        }
        catch
        {
            try { ctx.Response.Abort(); } catch { }
        }
    }

    private static string ReadBody(HttpListenerRequest req)
    {
        try
        {
            using (var reader = new StreamReader(req.InputStream, Encoding.UTF8))
                return reader.ReadToEnd();
        }
        catch
        {
            return "";
        }
    }

    private static void WriteJson(HttpListenerResponse resp, string json)
        => WriteText(resp, 200, "application/json; charset=utf-8", json);

    private static void WriteText(HttpListenerResponse resp, int status, string contentType, string body)
    {
        try
        {
            byte[] bytes = Encoding.UTF8.GetBytes(body ?? "");
            resp.StatusCode = status;
            resp.ContentType = contentType;
            resp.Headers["Cache-Control"] = "no-store";
            resp.ContentLength64 = bytes.Length;
            using (var os = resp.OutputStream) os.Write(bytes, 0, bytes.Length);
            resp.Close();
        }
        catch { }
    }
}
