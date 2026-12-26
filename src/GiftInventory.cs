using System;
using System.Collections.Generic;
using System.Text;
using Dungeon.UI.EgoGift;
using HarmonyLib;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace MirrorBoost;

/// <summary>
/// 镜牢饰品清单（Dungeon.UI.EgoGift.EgoGiftInventoryUI + EgoGiftInventorySlot）在连战侧的复用探测。
///   目标：确认这套原生 UI 能否在连战环境里被「直接调用」。
///   障碍：它是场景内的 MonoBehaviour，不是 Addressables 里可单独加载的 prefab
///         （catalog.bin 里 2699 个 prefab 全查过，只有 EgoGiftCombinePanelUI，没有饰品清单面板）。
///   因此本阶段先抓「它到底挂在哪、由谁创建、槽位 prefab 从哪来」，再决定连战侧加载方式。
/// 自动触发：EgoGiftInventoryUI.Init / UpdateUI、EgoGiftInventorySlot.Init 被调用时自动 dump 一次。
/// 手动触发：F10。
/// 全程只读，不创建对象、不改游戏状态。
/// </summary>
internal static class GiftInventory
{
    private const string Tag = "gift.inv";
    private static bool _busy;
    private static readonly HashSet<string> _autoDone = new HashSet<string>();

    /* 追加槽位用：每个面板实例各自记一份已追加的饰品 id，避免每次刷新重复叠加 */
    private static readonly Dictionary<int, HashSet<int>> _filledByUi = new Dictionary<int, HashSet<int>>();
    private static readonly Dictionary<int, List<GameObject>> _spawnedByUi = new Dictionary<int, List<GameObject>>();
    private static int _fillRound;

    internal static void Init()
    {
        try
        {
            Plugin.Logger?.LogInfo("[MirrorBoost] 饰品清单模块就绪（自动探测 + F10）");
        }
        catch { }
    }

    /// <summary>自动触发：同一个 key 只 dump 一次，避免日志爆炸。</summary>
    internal static void DumpAuto(string why, EgoGiftInventoryUI ui)
    {
        try
        {
            string key = why + "|" + (ui == null ? "null" : ui.GetInstanceID().ToString());
            if (_autoDone.Contains(key)) return;
            _autoDone.Add(key);
            Diag.Log(Tag, "==== 自动探测 [" + why + "] ====");
            DumpScene();
            if (ui != null) DumpOneUi(0, ui);
            DumpSlots();
            Diag.Log(Tag, "==== 自动探测结束 [" + why + "] ====");
        }
        catch (Exception ex)
        {
            Diag.Log(Tag + ".auto.err", why + " " + ex.GetType().Name + ":" + ex.Message);
        }
    }

    internal static void Dump()
    {
        if (_busy) return;
        _busy = true;
        try
        {
            Diag.Log(Tag, "==== 探测开始 ====");
            DumpScene();
            DumpSlots();
            DumpUis();
            Diag.Log(Tag, "==== 探测结束 ====");
        }
        catch (Exception ex)
        {
            Diag.Log(Tag + ".err", ex.GetType().Name + ":" + ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    /// <summary>
    /// 把配置台里勾选的饰品追加进原生清单面板。
    ///   复用点：_slotPrefab 是 EgoInventorySlotUI（scene=&lt;asset&gt;，真 prefab），可直接 Instantiate；
    ///   数据用 EgoGiftUIData 公开构造器现造；槽位 UpdateData 是公开方法。
    ///   所以不需要另搭 Canvas，直接在原版面板的 rect_egoContents 里塞原版槽位即可。
    /// </summary>
    internal static void FillConfigured(EgoGiftInventoryUI ui)
    {
        if (ui == null) return;

        List<KeyValuePair<int, int>> wants = null;
        try { wants = BoostConfig.GiftLevelSnapshot(); } catch (Exception ex) { Diag.Log(Tag + ".cfg", "读配置失败 " + ex.GetType().Name); return; }
        if (wants == null || wants.Count == 0) return;

        EgoGiftInventorySlot prefab = null;
        RectTransform content = null;
        try { prefab = ui._slotPrefab; } catch { }
        try { content = ui.rect_egoContents; } catch { }
        if (prefab == null || content == null)
        {
            Diag.Log(Tag + ".fill", "跳过：prefab=" + (prefab == null ? "null" : "ok") + " content=" + (content == null ? "null" : "ok"));
            return;
        }

        int uid = ui.GetInstanceID();
        HashSet<int> done;
        if (!_filledByUi.TryGetValue(uid, out done)) { done = new HashSet<int>(); _filledByUi[uid] = done; }
        List<GameObject> spawned;
        if (!_spawnedByUi.TryGetValue(uid, out spawned)) { spawned = new List<GameObject>(); _spawnedByUi[uid] = spawned; }

        int slotCount = -1;
        try { slotCount = ui._egoSlots == null ? -1 : ui._egoSlots.Count; } catch { }
        int maxItem = 0;
        try { maxItem = ui._maxItemCount; } catch { }

        int ok = 0, skip = 0, fail = 0, capped = 0;

        /* 先把上一轮挂上去的槽位强行复位：
           原版 UpdateUI 会遍历 _egoSlots 把所有槽位 SetActive(false) 再按数据激活，
           所以只要我们的槽位被它看见了就会被关掉。这里每轮都重新拉起来一次。 */
        int revived = 0;
        for (int i = spawned.Count - 1; i >= 0; i--)
        {
            GameObject g = spawned[i];
            if (g == null) { spawned.RemoveAt(i); continue; }
            try
            {
                if (g.transform.parent != content) g.transform.SetParent(content, false);
                if (!g.activeSelf) { g.SetActive(true); revived++; }
            }
            catch { }
        }

        for (int i = 0; i < wants.Count; i++)
        {
            int id = wants[i].Key;
            int lv = wants[i].Value;
            if (id <= 0) continue;
            if (done.Contains(id)) { skip++; continue; }

            /* 面板容量有限，满了就停手，别把格子挤出容器 */
            if (maxItem > 0 && slotCount >= 0 && slotCount >= maxItem) { capped++; continue; }

            EGOGiftStaticData sd = null;
            try { sd = BoostGiftDirect.ResolveStatic(id); } catch (Exception ex) { Diag.Log(Tag + ".fill", "#" + id + " 静态数据异常 " + ex.GetType().Name); }
            if (sd == null) { fail++; if (fail <= 3) Diag.Log(Tag + ".fill", "#" + id + " 静态数据取不到"); continue; }

            if (lv < 0) lv = 0;
            if (lv > BoostConfig.GiftLevelMax) lv = BoostConfig.GiftLevelMax;

            try
            {
                GameObject go = UnityEngine.Object.Instantiate(prefab.gameObject, content);
                go.name = "MB_Slot_" + id;
                go.SetActive(true);
                EgoGiftInventorySlot slot = go.GetComponent<EgoGiftInventorySlot>();
                if (slot == null)
                {
                    UnityEngine.Object.Destroy(go);
                    fail++;
                    continue;
                }

                var data = new EgoGiftUIData(sd, lv, 1, true, false, false);
                bool dataOk = true;
                try { slot.UpdateData(data); }
                catch (Exception ex2) { dataOk = false; Diag.Log(Tag + ".fill", "#" + id + " UpdateData 失败 " + ex2.GetType().Name + ":" + ex2.Message); }

                /* 关键：不把槽位塞进 _egoSlots。
                   放进去就会被原版的刷新/过滤逻辑接管，切 tab 或再刷一次就会把它 SetActive(false)。
                   我们自己拿着 spawned 列表管，原版看不见就不会动它。 */
                try { slot.SetEnableStackText(false); } catch { }

                spawned.Add(go);
                done.Add(id);
                if (dataOk) ok++; else fail++;
                if (slotCount >= 0) slotCount++;

                LogSlotState(id, slot, go);
            }
            catch (Exception ex)
            {
                fail++;
                if (fail <= 3) Diag.Log(Tag + ".fill", "#" + id + " 实例化异常 " + ex.GetType().Name + ":" + ex.Message);
            }
        }

        /* 格子归 LayoutGroup 排，塞进去后 toggle 一次自己人触发重建
           （没有 UGUI 程序集，调不了 LayoutRebuilder；注意只碰自己的槽位，别动原版那几个池槽位） */
        try
        {
            for (int i = 0; i < spawned.Count; i++)
            {
                GameObject g = spawned[i];
                if (g == null) continue;
                g.SetActive(false);
                g.SetActive(true);
            }
        }
        catch (Exception ex) { Diag.Log(Tag + ".fill", "重排触发失败 " + ex.GetType().Name); }

        _fillRound++;
        if (ok > 0 || fail > 0 || capped > 0 || revived > 0)
        {
            Diag.Log(Tag + ".fill", "第" + _fillRound + "次追加 ok=" + ok + " 拉起=" + revived + " 已在=" + skip + " 失败=" + fail
                + " 满格跳过=" + capped + " 配置数=" + wants.Count + " 面板槽位=" + slotCount + "/" + maxItem
                + " 我方槽位=" + spawned.Count);
        }
    }

    /// <summary>把追加出来的槽位实际视觉状态打出来，用于判断「有了但看不见」到底卡在哪一层。</summary>
    private static void LogSlotState(int id, EgoGiftInventorySlot slot, GameObject go)
    {
        try
        {
            var sb = new StringBuilder();
            sb.Append("#").Append(id);
            try { sb.Append(" active=").Append(go.activeSelf).Append('/').Append(go.activeInHierarchy); } catch { }
            try
            {
                RectTransform rt = go.GetComponent<RectTransform>();
                if (rt == null) sb.Append(" rt=null");
                else sb.Append(" size=").Append(rt.sizeDelta.x.ToString("0.#")).Append('x').Append(rt.sizeDelta.y.ToString("0.#"))
                        .Append(" pos=").Append(rt.anchoredPosition.x.ToString("0.#")).Append(',').Append(rt.anchoredPosition.y.ToString("0.#"))
                        .Append(" scale=").Append(rt.localScale.x.ToString("0.##"))
                        .Append(" layer=").Append(go.layer);
            }
            catch { }
            try { sb.Append(" icon=").Append(slot._egoGiftIcon == null ? "null" : "ok"); } catch { sb.Append(" icon=<err>"); }
            try { sb.Append(" child=").Append(go.transform.childCount); } catch { }
            Diag.Log(Tag + ".fill.slot", sb.ToString());
        }
        catch { }
    }

    private static void DumpScene()
    {
        try
        {
            Scene sc = SceneManager.GetActiveScene();
            Diag.Log(Tag, "activeScene=" + (sc.IsValid() ? sc.name : "<invalid>"));
        }
        catch (Exception ex)
        {
            Diag.Log(Tag + ".scene.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    private static void DumpSlots()
    {
        try
        {
            var arr = Resources.FindObjectsOfTypeAll<EgoGiftInventorySlot>();
            int n = arr == null ? -1 : arr.Length;
            Diag.Log(Tag, "EgoGiftInventorySlot 已加载对象数=" + n);
            if (arr == null) return;
            for (int i = 0; i < arr.Length && i < 6; i++)
            {
                EgoGiftInventorySlot s = arr[i];
                if (s == null) continue;
                var sb = new StringBuilder();
                sb.Append("slot[").Append(i).Append("] ").Append(Describe(s.gameObject));
                Diag.Log(Tag, sb.ToString());
            }
        }
        catch (Exception ex)
        {
            Diag.Log(Tag + ".slot.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    private static void DumpUis()
    {
        try
        {
            var arr = Resources.FindObjectsOfTypeAll<EgoGiftInventoryUI>();
            int n = arr == null ? -1 : arr.Length;
            Diag.Log(Tag, "EgoGiftInventoryUI 已加载对象数=" + n);
            if (arr == null) return;
            for (int i = 0; i < arr.Length && i < 8; i++)
            {
                if (arr[i] == null) continue;
                DumpOneUi(i, arr[i]);
            }
        }
        catch (Exception ex)
        {
            Diag.Log(Tag + ".ui.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    private static void DumpOneUi(int i, EgoGiftInventoryUI u)
    {
        try
        {
            var sb = new StringBuilder();
            sb.Append("ui[").Append(i).Append("] ").Append(Describe(u.gameObject));
            try { sb.Append(" maxItem=").Append(u._maxItemCount); } catch { }
            try { sb.Append(" useUI=").Append(u._useUI); } catch { }
            try { sb.Append(" egoSlots=").Append(u._egoSlots == null ? -1 : u._egoSlots.Count); } catch { }
            Diag.Log(Tag, sb.ToString());

            // 槽位 prefab：这是「直接复用原生 UI」的关键，必须拿到它的名字与出处
            try
            {
                EgoGiftInventorySlot sp = u._slotPrefab;
                if (sp == null) Diag.Log(Tag, "  _slotPrefab=null");
                else
                {
                    Diag.Log(Tag, "  _slotPrefab=" + Describe(sp.gameObject));
                    DumpAncestors("  _slotPrefab", sp.transform, 16);
                }
            }
            catch (Exception e1) { Diag.Log(Tag, "  _slotPrefab=<" + e1.GetType().Name + ":" + e1.Message + ">"); }

            // 内容容器：看它的父链，就能知道整个界面挂在哪个根上
            try
            {
                RectTransform content = u.rect_egoContents;
                if (content == null) Diag.Log(Tag, "  rect_egoContents=null");
                else
                {
                    Diag.Log(Tag, "  rect_egoContents name=" + content.name
                        + " scene=" + SafeScene(content.gameObject)
                        + " size=" + content.sizeDelta.x + "x" + content.sizeDelta.y
                        + " children=" + content.childCount);
                }
            }
            catch (Exception e2) { Diag.Log(Tag, "  rect_egoContents=<" + e2.GetType().Name + ">"); }

            DumpAncestors("", u.transform, 16);
        }
        catch (Exception ex)
        {
            Diag.Log(Tag + ".ui.err", "DumpOneUi " + ex.GetType().Name + ":" + ex.Message);
        }
    }

    /// <summary>打印整条父链，每级带场景名与关键组件，用于判断来源是 prefab 资源还是场景对象。</summary>
    private static void DumpAncestors(string label, Transform t, int max)
    {
        try
        {
            int depth = 0;
            Transform cur = t;
            while (cur != null && depth < max)
            {
                var sb = new StringBuilder();
                sb.Append(label).Append(" anc[").Append(depth).Append("] ").Append(cur.name)
                  .Append(" scene=").Append(SafeScene(cur.gameObject))
                  .Append(" active=").Append(cur.gameObject.activeSelf)
                  .Append(" comps=").Append(ComponentNames(cur.gameObject));
                Diag.Log(Tag, sb.ToString());
                cur = cur.parent;
                depth++;
            }
        }
        catch (Exception ex)
        {
            Diag.Log(Tag + ".anc.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    private static string ComponentNames(GameObject go)
    {
        try
        {
            var comps = go.GetComponents<Component>();
            if (comps == null) return "<null>";
            var sb = new StringBuilder();
            int n = 0;
            for (int i = 0; i < comps.Length && n < 10; i++)
            {
                var c = comps[i];
                if (c == null) continue;
                if (n > 0) sb.Append(',');
                try { sb.Append(c.GetType().Name); } catch { sb.Append('?'); }
                n++;
            }
            return sb.ToString();
        }
        catch { return "<err>"; }
    }

    private static string SafeScene(GameObject go)
    {
        try
        {
            if (go == null) return "<null>";
            string sc = go.scene.name;
            return string.IsNullOrEmpty(sc) ? "<asset>" : sc;
        }
        catch { return "<err>"; }
    }

    private static string Describe(GameObject go)
    {
        if (go == null) return "<null go>";
        var sb = new StringBuilder();
        try { sb.Append("name=").Append(go.name); } catch { }
        try { sb.Append(" scene=").Append(SafeScene(go)); } catch { }
        try { sb.Append(" active=").Append(go.activeSelf).Append('/').Append(go.activeInHierarchy); } catch { }
        try { sb.Append(" root=").Append(Path(go.transform)); } catch { }
        try { sb.Append(" id=").Append(go.GetInstanceID()); } catch { }
        return sb.ToString();
    }

    private static string Path(Transform t)
    {
        if (t == null) return "<null>";
        var sb = new StringBuilder(t.name);
        Transform p = t.parent;
        int guard = 0;
        while (p != null && guard < 12)
        {
            sb.Insert(0, p.name + "/");
            p = p.parent;
            guard++;
        }
        return sb.ToString();
    }
}

/// <summary>镜牢饰品清单 UI 初始化时自动探测一次（拿到宿主与槽位 prefab 出处）。
/// 注意：不再往原生面板里塞配置台饰品 —— 原版刷新逻辑会收走外部槽位，且排版位置不可控。
/// 镜牢外的清单展示改由 GiftNativePopup（原生 MainUI.EgoGiftListPopup 弹窗通道，F5 开关）负责，
/// 本补丁只做探测日志，不再抓槽位 prefab。</summary>
[HarmonyPatch(typeof(EgoGiftInventoryUI), "Init", new Type[0])]
internal static class Patch_GiftInvUiInit
{
    private static void Postfix(EgoGiftInventoryUI __instance)
    {
        try { GiftInventory.DumpAuto("EgoGiftInventoryUI.Init", __instance); } catch { }
    }
}

/// <summary>面板刷新后再探一次：不同 tab 下槽位数量会变，便于确认数据来源。</summary>
[HarmonyPatch(typeof(EgoGiftInventoryUI), "UpdateUI", new Type[0])]
internal static class Patch_GiftInvUiUpdate
{
    private static void Postfix(EgoGiftInventoryUI __instance)
    {
        try { GiftInventory.DumpAuto("EgoGiftInventoryUI.UpdateUI", __instance); } catch { }
    }
}