using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;

namespace MirrorBoost;

/// <summary>
/// 把游戏内的 E.G.O 饰品图标导成 PNG，放在 web/gift/&lt;饰品ID&gt;.png，配置台「给饰品」区直接按 id 取图。
/// 三个来源依次兜底：
///   1) 饰品静态数据 EGOGiftStaticData.GetIconSprite()（图集已加载时直接拿）；
///   2) 游戏自己的图标缓存 UIEgoGiftSpriteDataManager.GetEgoGiftIcon(id)（进过饰品界面后就有）；
///   3) 游戏显示饰品图标时（EgoGiftIconUI.SetData）顺手抓一张，见 Patch_GiftIconCapture。
/// 只读游戏资源 + 写自己 mod 目录下的 PNG，不动任何存档与游戏文件。
/// </summary>
internal static class GiftIconExport
{
    private static string _dir = "";
    private static readonly object Gate = new object();
    private static readonly HashSet<int> _done = new HashSet<int>();
    private static readonly Dictionary<int, int> _retry = new Dictionary<int, int>();

    /* 全量扫描状态：静态数据表拿到后一次性建表，剩下只补漏 */
    private static bool _scan;
    private static List<EGOGiftStaticData> _queue;
    private static int _cursor;
    private static int _pass;
    private static readonly List<int> _ids = new List<int>();

    /* 闲时补漏：整轮扫完还没导出来的，隔一段时间再试（玩家进过饰品界面后就能补上） */
    private static int _idleFrame;
    private static int _idleCursor;

    /// <summary>每帧最多导出几张，避免一次卡住战斗帧</summary>
    private const int PerFrame = 4;
    /// <summary>静态数据可能懒加载，一轮扫空后最多再来几轮</summary>
    private const int MaxPass = 3;
    /// <summary>闲时补漏的间隔帧数与每轮补漏条数</summary>
    private const int IdleEvery = 180;
    private const int IdleBatch = 6;

    public static void Init(string modDir)
    {
        try
        {
            _dir = Path.Combine(modDir ?? "", "web", "gift");
            Directory.CreateDirectory(_dir);
            lock (Gate)
            {
                _done.Clear();
                foreach (string f in Directory.GetFiles(_dir, "*.png"))
                {
                    int id;
                    if (int.TryParse(Path.GetFileNameWithoutExtension(f), out id) && id > 0) _done.Add(id);
                }
            }
            Plugin.Logger?.LogInfo("[MirrorBoost] 饰品图标目录：" + _dir + "（已有 " + Count + " 张）");
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning("[MirrorBoost] 饰品图标目录初始化失败: " + ex.Message);
        }
    }

    public static int Count
    {
        get { lock (Gate) { return _done.Count; } }
    }

    public static bool HasIcon(int id)
    {
        lock (Gate) { return _done.Contains(id); }
    }

    /// <summary>请求把饰品静态数据表里的图标全部导一遍（StaticDataManager 就绪后自动开始）</summary>
    public static void RequestAll()
    {
        _scan = true;
        _queue = null;
        _cursor = 0;
        _pass = 0;
        _idleFrame = 0;
        _idleCursor = 0;
        lock (Gate) { _retry.Clear(); }
    }

    /// <summary>单件立即抓一次（游戏刚显示过这件饰品的图标时调用，命中率最高）</summary>
    public static void Ensure(int id)
    {
        if (id <= 0 || HasIcon(id)) return;
        EGOGiftStaticData data = null;
        try
        {
            StaticDataManager sdm = Singleton<StaticDataManager>.Instance;
            if (sdm != null)
            {
                try { data = sdm.GetEgoGift(id); } catch { }
                if (data == null) { try { data = sdm.GetMirrorEgoGift(id); } catch { } }
            }
        }
        catch { }

        Sprite sp = Find(id, data);
        if (sp != null) Dump(id, sp);
    }

    /// <summary>主线程每帧调一次：分批把饰品图标导出来，扫完转闲时补漏</summary>
    public static void Tick()
    {
        try
        {
            if (_scan) ScanStep();
            else IdleStep();
        }
        catch (Exception ex)
        {
            _scan = false;
            _queue = null;
            Diag.Log("gifticon.tick.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    /* ---------------- 全量扫描 ---------------- */

    private static void ScanStep()
    {
        if (_queue == null)
        {
            StaticDataManager sdm = Singleton<StaticDataManager>.Instance;
            if (sdm == null) return;

            var q = new List<EGOGiftStaticData>();
            var seen = new HashSet<int>();

            /* 镜牢饰品表 */
            try
            {
                var ml = sdm.MirrorDungeonEgoGiftList;
                if (ml != null)
                {
                    var list = ml.GetList();
                    if (list != null)
                    {
                        for (int i = 0; i < list.Count; i++)
                        {
                            EGOGiftStaticData e = null;
                            try { e = list[i]; } catch { }
                            if (e == null) continue;
                            int id = -1;
                            try { id = e.ID; } catch { }
                            if (id <= 0 || !seen.Add(id)) continue;
                            q.Add(e);
                        }
                    }
                }
            }
            catch (Exception ex) { Diag.Log("gifticon.mirror", ex.GetType().Name + ":" + ex.Message); }

            /* 故事迷宫（普通）饰品表 */
            try
            {
                var sl = sdm._storydungeon_egoGiftList;
                if (sl != null)
                {
                    var list = sl.GetList();
                    if (list != null)
                    {
                        for (int i = 0; i < list.Count; i++)
                        {
                            EGOGiftStaticData e = null;
                            try { e = list[i]; } catch { }
                            if (e == null) continue;
                            int id = -1;
                            try { id = e.ID; } catch { }
                            if (id <= 0 || !seen.Add(id)) continue;
                            q.Add(e);
                        }
                    }
                }
            }
            catch (Exception ex) { Diag.Log("gifticon.story", ex.GetType().Name + ":" + ex.Message); }

            if (q.Count == 0) return; /* 静态数据还没起来，下一帧再试 */

            _queue = q;
            _cursor = 0;
            _pass++;
            lock (Gate)
            {
                _ids.Clear();
                for (int i = 0; i < q.Count; i++)
                {
                    int id = -1;
                    try { id = q[i] != null ? q[i].ID : -1; } catch { }
                    if (id > 0) _ids.Add(id);
                }
            }
            Plugin.Logger?.LogInfo("[MirrorBoost] 饰品图标导出第 " + _pass + " 轮：待处理 " + q.Count + " 件");
        }

        int n = 0;
        while (_cursor < _queue.Count && n < PerFrame)
        {
            EGOGiftStaticData g = _queue[_cursor++];
            n++;
            if (g == null) continue;

            int id = -1;
            try { id = g.ID; } catch { }
            if (id <= 0) continue;

            lock (Gate)
            {
                if (_done.Contains(id)) continue;
                int misses;
                if (_retry.TryGetValue(id, out misses) && misses >= MaxPass) continue;
            }

            Sprite sp = Find(id, g);
            if (sp != null)
            {
                Dump(id, sp);
            }
            else
            {
                lock (Gate)
                {
                    int misses;
                    _retry.TryGetValue(id, out misses);
                    _retry[id] = misses + 1;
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
                _scan = false;
                _idleFrame = 0;
                _idleCursor = 0;
                Plugin.Logger?.LogInfo("[MirrorBoost] 饰品图标全量扫描结束：已导出 " + Count + " 张，余下转闲时补漏");
            }
        }
    }

    /* ---------------- 闲时补漏 ---------------- */

    private static void IdleStep()
    {
        _idleFrame++;
        if (_idleFrame < IdleEvery) return;
        _idleFrame = 0;

        List<int> ids;
        lock (Gate) { ids = _ids; }
        if (ids == null || ids.Count == 0) return;

        int n = 0;
        int guard = 0;
        while (n < IdleBatch && guard < ids.Count)
        {
            guard++;
            if (_idleCursor >= ids.Count) _idleCursor = 0;
            int id = ids[_idleCursor++];

            bool skip;
            lock (Gate) { skip = _done.Contains(id); }
            if (skip) continue;

            n++;
            EGOGiftStaticData data = null;
            try
            {
                StaticDataManager sdm = Singleton<StaticDataManager>.Instance;
                if (sdm != null)
                {
                    try { data = sdm.GetEgoGift(id); } catch { }
                    if (data == null) { try { data = sdm.GetMirrorEgoGift(id); } catch { } }
                }
            }
            catch { }

            Sprite sp = Find(id, data);
            if (sp != null) Dump(id, sp);
        }
    }

    /* ---------------- 取图 ---------------- */

    /// <summary>先问静态数据，再问游戏自己的图标缓存</summary>
    private static Sprite Find(int id, EGOGiftStaticData data)
    {
        if (data != null)
        {
            try
            {
                Sprite s = data.GetIconSprite();
                if (s != null) return s;
            }
            catch { }
        }
        try
        {
            UIEgoGiftSpriteDataManager mgr = Singleton<UIEgoGiftSpriteDataManager>.Instance;
            if (mgr != null)
            {
                try
                {
                    Sprite s = mgr.GetEgoGiftIcon(id);
                    if (s != null) return s;
                }
                catch { }
                try
                {
                    Sprite s = mgr.GetEgoGiftIcon(id, 1);
                    if (s != null) return s;
                }
                catch { }
            }
        }
        catch { }
        return null;
    }

    /// <summary>sprite 转 PNG 落盘。图集纹理通常不可读，走 RenderTexture 抓像素。</summary>
    private static bool Dump(int id, Sprite sp)
    {
        if (sp == null || id <= 0) return false;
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
            lock (Gate) { _done.Add(id); _retry.Remove(id); }
            return true;
        }
        catch (Exception ex)
        {
            Diag.Log("gifticon.dump", id + ":" + ex.GetType().Name + ":" + ex.Message);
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

/// <summary>
/// 游戏显示饰品图标时顺手抓一张：这一刻地址资源一定已经加载，是拿到 sprite 最稳的时机。
/// 只读、只写自己 mod 目录的 PNG，不改游戏行为。
/// </summary>
[HarmonyPatch(typeof(EgoGiftIconUI), "SetData", new Type[] { typeof(EGOGiftStaticData), typeof(EgoGiftIconUISettings) })]
internal static class Patch_GiftIconCapture
{
    private static void Postfix(EGOGiftStaticData staticData)
    {
        try
        {
            int id = -1;
            try { id = staticData != null ? staticData.ID : -1; } catch { }
            if (id > 0) GiftIconExport.Ensure(id);
        }
        catch { }
    }
}
