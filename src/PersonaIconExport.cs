using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace MirrorBoost;

/// <summary>
/// 把「人格头像」从游戏资源里导成 PNG，放在 web/persona/&lt;人格ID&gt;.png，
/// 配置台上场头像格直接按人格 ID 取图，取不到再退回文字。
/// 只读游戏资源 + 往自己 mod 目录写图，不碰存档与游戏文件。
/// </summary>
internal static class PersonaIconExport
{
    private static string _dir = "";
    private static string _srcDir = "";
    private static readonly object Gate = new object();
    private static readonly HashSet<int> _done = new HashSet<int>();
    private static readonly Dictionary<int, int> _tries = new Dictionary<int, int>();
    private static readonly Dictionary<int, UnitStaticData> _pending = new Dictionary<int, UnitStaticData>();
    private static readonly List<int> _order = new List<int>();

    /// <summary>每帧最多重试几个，别把战斗帧卡住</summary>
    private const int PerTick = 2;
    /// <summary>同一个 id 最多重试多少次（资源懒加载，前几帧拿不到很正常）</summary>
    private const int MaxTry = 600;

    public static void Init(string modDir)
    {
        try
        {
            _dir = Path.Combine(modDir ?? "", "web", "persona");
            Directory.CreateDirectory(_dir);
            lock (Gate)
            {
                _done.Clear();
                foreach (string f in Directory.GetFiles(_dir, "*.png"))
                {
                    int id;
                    if (int.TryParse(Path.GetFileNameWithoutExtension(f), out id) && id >= 0) _done.Add(id);
                }
            }
            Plugin.Logger?.LogInfo("[MirrorBoost] 人格头像目录：" + _dir + "（已有 " + Count + " 张）");

            _srcDir = FindArtSource(modDir);
            if (_srcDir.Length > 0)
            {
                Plugin.Logger?.LogInfo("[MirrorBoost] 复用本地人格图：" + _srcDir);
                var th = new System.Threading.Thread(Prefetch) { IsBackground = true };
                th.Start();
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning("[MirrorBoost] 人格头像目录初始化失败：" + ex.Message);
        }
    }

    /// <summary>找现成的人格图库：优先同级 mod 的 cache/art（MirrorVersus 已导出的 p_card_*），其次自己目录下的 persona_src</summary>
    private static string FindArtSource(string modDir)
    {
        var cand = new List<string>();
        try
        {
            if (!string.IsNullOrEmpty(modDir))
            {
                string parent = Path.GetDirectoryName(Path.GetFullPath(modDir).TrimEnd('\\', '/'));
                if (!string.IsNullOrEmpty(parent))
                    cand.Add(Path.Combine(parent, "MirrorVersus", "cache", "art"));
                cand.Add(Path.Combine(modDir, "persona_src"));
            }
        }
        catch { }
        foreach (string c in cand)
        {
            try { if (Directory.Exists(c)) return c; } catch { }
        }
        return "";
    }

    /// <summary>后台把图库里的人格卡图整体搬过来，配置台不必等战斗就能显示头像</summary>
    private static void Prefetch()
    {
        int n = 0, fail = 0;
        try
        {
            foreach (string pre in new[] { "p_card_", "p_info_" })
            {
                string[] files;
                try { files = Directory.GetFiles(_srcDir, pre + "*.png"); }
                catch { continue; }
                foreach (string f in files)
                {
                    int id;
                    if (!int.TryParse(Path.GetFileNameWithoutExtension(f).Substring(pre.Length), out id) || id < 0) continue;
                    lock (Gate) { if (_done.Contains(id)) continue; }
                    try
                    {
                        File.Copy(f, Path.Combine(_dir, id + ".png"), true);
                        lock (Gate) { _done.Add(id); _tries.Remove(id); }
                        n++;
                    }
                    catch { fail++; }
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("persona.prefetch", ex.GetType().Name + ":" + ex.Message);
        }
        try { Plugin.Logger?.LogInfo("[MirrorBoost] 人格头像预取完成：新增 " + n + " 张，失败 " + fail + "，共 " + Count); }
        catch { }
    }

    /// <summary>要某个 id 的图时先看本地图库，命中就复制过来，不用进战斗抓 sprite</summary>
    private static bool TryLocal(int id)
    {
        if (id < 0 || _srcDir.Length == 0) return false;
        foreach (string pre in new[] { "p_card_", "p_info_", "p_profile_" })
        {
            string f = Path.Combine(_srcDir, pre + id + ".png");
            try
            {
                if (!File.Exists(f)) continue;
                File.Copy(f, Path.Combine(_dir, id + ".png"), true);
                lock (Gate) { _done.Add(id); _tries.Remove(id); }
                return true;
            }
            catch (Exception ex)
            {
                Diag.Log("persona.local", id + ":" + ex.GetType().Name + ":" + ex.Message);
            }
        }
        return false;
    }

    public static int Count
    {
        get { lock (Gate) { return _done.Count; } }
    }

    public static bool Has(int id)
    {
        lock (Gate) { return _done.Contains(id); }
    }

    /// <summary>战斗内拿到单位人格数据时调用：能立刻取到就落盘，取不到排队等后续帧重试</summary>
    public static void Ensure(int id, UnitStaticData sd)
    {
        if (id < 0 || sd == null) return;
        lock (Gate) { if (_done.Contains(id)) return; }

        if (TryLocal(id)) return;

        Sprite sp = Grab(sd);
        if (sp != null)
        {
            Dump(id, sp);
            return;
        }

        lock (Gate)
        {
            int t;
            if (_tries.TryGetValue(id, out t) && t >= MaxTry) return;
            if (_pending.ContainsKey(id)) return;
            _pending[id] = sd;
            _order.Add(id);
        }
    }

    /// <summary>每帧泵一次（跑在主线程的 Update 里）</summary>
    public static void Tick()
    {
        List<int> batch = null;
        try
        {
            lock (Gate)
            {
                if (_order.Count == 0) return;
                int n = Math.Min(PerTick, _order.Count);
                batch = _order.GetRange(0, n);
                _order.RemoveRange(0, n);
            }

            foreach (int id in batch)
            {
                UnitStaticData sd;
                lock (Gate)
                {
                    if (_done.Contains(id)) { _pending.Remove(id); continue; }
                    if (!_pending.TryGetValue(id, out sd)) continue;
                }

                if (TryLocal(id))
                {
                    lock (Gate) { _pending.Remove(id); _tries.Remove(id); }
                    continue;
                }

                Sprite sp = Grab(sd);
                if (sp != null && Dump(id, sp))
                {
                    lock (Gate) { _pending.Remove(id); _tries.Remove(id); }
                    continue;
                }

                lock (Gate)
                {
                    int t;
                    _tries.TryGetValue(id, out t);
                    t++;
                    if (t >= MaxTry)
                    {
                        _tries[id] = t;
                        _pending.Remove(id);
                    }
                    else
                    {
                        _tries[id] = t;
                        if (!_order.Contains(id)) _order.Add(id);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log("persona.tick.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    /// <summary>从单位静态数据的实际类型里抠头像 sprite，多条来源依次降级</summary>
    private static Sprite Grab(UnitStaticData sd)
    {
        if (sd == null) return null;

        PersonalityStaticData psd = null;
        try { psd = sd.TryCast<PersonalityStaticData>(); } catch { }
        if (psd == null) return null;

        Sprite sp = null;
        try { sp = psd.GetThumbnailSprite(); } catch { }
        if (sp != null) return sp;

        try { sp = psd.GetPersonalityInfoSprite(0, false); } catch { }
        if (sp != null) return sp;

        try { sp = psd.GetPersonalityInfoSprite(false); } catch { }
        if (sp != null) return sp;

        try { sp = psd.GetPortraitSprite(); } catch { }
        return sp;
    }

    /// <summary>sprite 转 PNG 落盘。图集纹理通常不可读，走 RenderTexture 抓像素。</summary>
    private static bool Dump(int id, Sprite sp)
    {
        if (sp == null || id < 0 || _dir.Length == 0) return false;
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
            File.WriteAllBytes(Path.Combine(_dir, id + ".png"), png);
            lock (Gate) { _done.Add(id); _tries.Remove(id); }
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log("persona.dump", id + ":" + ex.GetType().Name + ":" + ex.Message);
            return false;
        }
        finally
        {
            try { if (rt != null) { RenderTexture.active = prev; RenderTexture.ReleaseTemporary(rt); } } catch { }
            try { if (tex != null) UnityEngine.Object.Destroy(tex); } catch { }
        }
    }
}
