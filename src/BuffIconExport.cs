using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace MirrorBoost;

/// <summary>
/// 把游戏内的 buff 图标导成 PNG，放在 web/icons/关键字.png，配置台直接按关键字取图。
/// 两条来源：
///   1) 战斗内采集 BOSS buff 时，BuffInfo.GetIconSprite() 已经是加载好的 sprite —— 最可靠；
///   2) 插件起来后按帧扫一遍 StaticDataManager.BuffList，尽量把全部 buff 图标提前铺好。
/// 只读游戏资源 + 写自己 mod 目录下的 PNG，不动任何存档与游戏文件。
/// </summary>
internal static class BuffIconExport
{
    private static string _dir = "";
    private static readonly object Gate = new object();
    private static readonly HashSet<int> _done = new HashSet<int>();
    private static readonly Dictionary<int, int> _retry = new Dictionary<int, int>();

    private static bool _wantAll;
    private static Il2CppSystem.Collections.Generic.List<BuffStaticData> _queue;
    private static int _cursor;
    private static int _pass;

    /// <summary>每帧最多导出几张，避免一次卡住战斗帧</summary>
    private const int PerFrame = 6;
    /// <summary>全量扫描最多扫几轮（静态数据的 sprite 可能是懒加载，第一轮往往还是空的）</summary>
    private const int MaxPass = 4;

    public static void Init(string modDir)
    {
        try
        {
            _dir = Path.Combine(modDir ?? "", "web", "icons");
            Directory.CreateDirectory(_dir);
            lock (Gate)
            {
                _done.Clear();
                foreach (string f in Directory.GetFiles(_dir, "*.png"))
                {
                    int kw;
                    if (int.TryParse(Path.GetFileNameWithoutExtension(f), out kw) && kw >= 0) _done.Add(kw);
                }
            }
            Plugin.Logger?.LogInfo("[MirrorBoost] buff 图标目录：" + _dir + "（已有 " + Count + " 张）");
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning("[MirrorBoost] buff 图标目录初始化失败: " + ex.Message);
        }
    }

    public static int Count
    {
        get { lock (Gate) { return _done.Count; } }
    }

    public static bool HasIcon(int kw)
    {
        lock (Gate) { return _done.Contains(kw); }
    }

    /// <summary>请求后台把静态数据表里的 buff 图标全部导一遍（StaticDataManager 就绪后自动开始）</summary>
    public static void RequestAll()
    {
        _wantAll = true;
        _queue = null;
        _cursor = 0;
        _pass = 0;
        lock (Gate) { _retry.Clear(); }
    }

    /// <summary>战斗内采集时调用：手上已经有加载好的 sprite，直接落一张</summary>
    public static void Ensure(int kw, Sprite sprite)
    {
        if (kw < 0) return;
        lock (Gate) { if (_done.Contains(kw)) return; }
        try
        {
            Dump(kw, sprite);
        }
        catch (Exception ex)
        {
            Diag.Log("icon.ensure", kw + ":" + ex.GetType().Name + ":" + ex.Message);
        }
    }

    /// <summary>主线程每帧调一次：分批把静态数据表的图标导出来</summary>
    public static void Tick()
    {
        if (!_wantAll) return;
        try
        {
            if (_queue == null)
            {
                StaticDataManager sdm = Singleton<StaticDataManager>.Instance;
                if (sdm == null) return;
                var bl = sdm.BuffList;
                if (bl == null) return;
                _queue = bl.GetList();
                if (_queue == null) return;
                _cursor = 0;
                _pass++;
            }

            int n = 0;
            while (_cursor < _queue.Count && n < PerFrame)
            {
                BuffStaticData b = _queue[_cursor++];
                n++;
                if (b == null) continue;

                int kw = -1;
                try { kw = (int)b.GetKeyword(); } catch { }
                if (kw < 0) continue;

                lock (Gate)
                {
                    if (_done.Contains(kw)) continue;
                    int misses;
                    if (_retry.TryGetValue(kw, out misses) && misses >= MaxPass) continue;
                }

                Sprite sp = null;
                try { sp = b.GetBuffIconSprite(); } catch { }
                if (sp == null)
                {
                    try
                    {
                        string iconId = b.iconId;
                        if (!string.IsNullOrEmpty(iconId)) sp = Util.GetBuffSprite(iconId);
                    }
                    catch { }
                }

                if (sp != null)
                {
                    Dump(kw, sp);
                }
                else
                {
                    lock (Gate)
                    {
                        int misses;
                        _retry.TryGetValue(kw, out misses);
                        _retry[kw] = misses + 1;
                    }
                }
            }

            if (_cursor >= _queue.Count)
            {
                bool pending = false;
                lock (Gate)
                {
                    foreach (var kv in _retry) { if (kv.Value < MaxPass) { pending = true; break; } }
                }
                _queue = null;
                _cursor = 0;
                if (!pending || _pass >= MaxPass)
                {
                    _wantAll = false;
                    Plugin.Logger?.LogInfo("[MirrorBoost] buff 图标导出结束：已导出 " + Count + " 张（第 " + _pass + " 轮）");
                }
            }
        }
        catch (Exception ex)
        {
            _wantAll = false;
            _queue = null;
            Diag.Log("icon.tick.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    /// <summary>sprite 转 PNG 落盘。图集纹理通常不可读，走 RenderTexture 抓像素。</summary>
    private static bool Dump(int kw, Sprite sp)
    {
        if (sp == null || kw < 0) return false;
        Texture2D src = null;
        try { src = sp.texture; } catch { }
        if (src == null) return false;

        int sw = 0, sh = 0;
        try { sw = src.width; sh = src.height; } catch { }
        if (sw <= 0 || sh <= 0) return false;

        Rect tr;
        try { tr = sp.textureRect; }
        catch { tr = new Rect(0f, 0f, sw, sh); }

        int x = Mathf.RoundToInt(tr.x);
        int y = Mathf.RoundToInt(tr.y);
        int w = Mathf.Max(1, Mathf.RoundToInt(tr.width));
        int h = Mathf.Max(1, Mathf.RoundToInt(tr.height));
        if (x < 0) x = 0;
        if (y < 0) y = 0;
        if (x + w > sw) w = sw - x;
        if (y + h > sh) h = sh - y;
        if (w <= 0 || h <= 0) return false;

        Texture2D tex = null;
        RenderTexture rt = null;
        RenderTexture prev = RenderTexture.active;
        try
        {
            tex = new Texture2D(w, h, TextureFormat.RGBA32, false);
            bool ok = false;
            bool readable = false;
            try { readable = src.isReadable; } catch { }
            if (readable)
            {
                try
                {
                    var px = src.GetPixels(x, y, w, h);
                    tex.SetPixels(px);
                    ok = true;
                }
                catch { ok = false; }
            }
            if (!ok)
            {
                rt = RenderTexture.GetTemporary(sw, sh, 0, RenderTextureFormat.ARGB32);
                Graphics.Blit(src, rt);
                RenderTexture.active = rt;
                tex.ReadPixels(new Rect(x, y, w, h), 0, 0);
            }
            tex.Apply();

            byte[] png = ImageConversion.EncodeToPNG(tex);
            if (png == null || png.Length == 0) return false;
            File.WriteAllBytes(Path.Combine(_dir, kw + ".png"), png);
            lock (Gate) { _done.Add(kw); _retry.Remove(kw); }
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log("icon.dump", kw + ":" + ex.GetType().Name + ":" + ex.Message);
            return false;
        }
        finally
        {
            try { RenderTexture.active = prev; } catch { }
            if (rt != null) { try { RenderTexture.ReleaseTemporary(rt); } catch { } }
            if (tex != null) { try { UnityEngine.Object.Destroy(tex); } catch { } }
        }
    }
}
