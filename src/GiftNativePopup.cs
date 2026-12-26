using System;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes;
using MainUI;
using UnityEngine;
using UnityEngine.Events;
using Il2CppGiftList = Il2CppSystem.Collections.Generic.List<DungeonMapEgoGift>;
using Il2CppTabList = Il2CppSystem.Collections.Generic.List<MainUI.EgoGiftListPopup.TAB_TYPE>;
using TabType = MainUI.EgoGiftListPopup.TAB_TYPE;

namespace MirrorBoost;

/// <summary>
/// 「原版点开式」饰品清单：接管战斗里原生那颗饰品按钮，玩家自己点才弹原版 EgoGiftListPopup。
///
/// 行为约定（这一版就是用户要的形态）：
///   1) 不常驻、不缩放、不挪位置、不做点击穿透——弹窗完全按原版尺寸 / 位置 / 入场动画显示；
///   2) 只有玩家点了原生饰品按钮（或 F5 备用热键）才打开，再点一次 / 点关闭按钮就关掉；
///   3) 关掉后不再自动重挂，绝不会在战斗里挡住视野；
///   4) 数据仍是本插件注入的那一份 List&lt;DungeonMapEgoGift&gt;，弹窗显示的档位=实战生效的档位。
///
/// 实现要点：
///   1) 弹窗实例来自战斗场景管理器 MirrorDungeonIconManagerInBattleScene.GetEgoGiftListPopup()
///      （链路 BattleUIRoot → BattleBasicUIController → EvilStockController._mirrorDungeonButton），
///      这个弹窗不在 UIManager 的 Resources 表里，走 UIManager 只会拿到 null；
///   2) 按钮点击用 WireButtonOnce 的方式换掉 UIButton._onClick（照搬 MirrorVersus 的做法）；
///   3) 原版 SetActiveMirrorDungeonEgoGiftButton 会按镜牢进度决定按钮存不存在，非镜牢战斗里按钮是隐藏的，
///      所以 Prefix 成「有饰品就让它一直可见 + 显示数量」，否则玩家根本点不到这颗按钮；
///   4) 内容接管靠 Prefix 拦 GetFilteredEgoGiftListByTabType，只在弹窗是我们打开的那一个时生效，
///      原版自己打开饰品列表的行为完全不受影响。
/// </summary>
internal static class GiftNativePopup
{
    private const string Tag = "gift.popup";

    /// <summary>原版页签枚举里的 1；内容由本模块接管，用哪个值都行，固定一个保持稳定。</summary>
    internal const TabType SingleTab = (TabType)1;

    private const string PopupTitle = "E.G.O 饰品";

    /* ── 弹窗状态 ─────────────────────────────────────────── */
    private static IntPtr _popupPtr = IntPtr.Zero;
    private static EgoGiftListPopup _popupRef;
    private static IntPtr _tabMgrPtr = IntPtr.Zero;
    private static Il2CppGiftList _items;
    private static bool _open;

    /* ── 按钮接管状态 ─────────────────────────────────────── */
    private static UIButton _button;
    private static IntPtr _buttonPtr = IntPtr.Zero;
    private static UnityClickEvent _origClick;
    private static UnityClickEvent _ourClick;
    private static UnityAction _ourAction;   /* 必须留引用，否则委托被 GC 后点击会崩 */

    private static int _frame;
    private static Il2CppGiftList _cache;
    private static float _cacheAt;
    private static bool _wiredLogged;
    private static bool _nativeLogged;
    private static bool _emptyLogged;

    internal static Il2CppGiftList Items
    {
        get { return _items ?? new Il2CppGiftList(); }
    }

    internal static bool IsOpen
    {
        get { return _open && IsAlive(); }
    }

    internal static int ItemCount
    {
        get
        {
            try { return BuildList().Count; }
            catch { return 0; }
        }
    }

    internal static bool HasAnyGifts
    {
        get { return ItemCount > 0; }
    }

    /// <summary>这个弹窗实例是不是我们自己开的那一个（补丁靠它决定要不要接管）。</summary>
    internal static bool IsOurs(EgoGiftListPopup popup)
    {
        if (popup == null || _popupPtr == IntPtr.Zero) return false;
        try
        {
            return popup.Pointer == _popupPtr;
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsOurTabManager(EgoGiftListPopupTabUIManager mgr)
    {
        if (mgr == null || _tabMgrPtr == IntPtr.Zero) return false;
        try
        {
            return mgr.Pointer == _tabMgrPtr;
        }
        catch
        {
            return false;
        }
    }

    internal static void OnClosed()
    {
        _popupPtr = IntPtr.Zero;
        _tabMgrPtr = IntPtr.Zero;
        _popupRef = null;
        _open = false;
    }

    private static bool IsAlive()
    {
        EgoGiftListPopup p = _popupRef;
        if (p == null) return false;
        try { return p.Pointer == _popupPtr; }
        catch { return false; }
    }

    /// <summary>每帧调一次：只维护「原生按钮被接管」这一件事，绝不自动开弹窗。</summary>
    internal static void Tick()
    {
        try
        {
            _frame++;
            if ((_frame % 30) != 0) return;

            if (_open && !IsAlive()) OnClosed();   /* 场景切换把弹窗带走了，静默复位 */
            EnsureWired();
        }
        catch (Exception ex)
        {
            Diag.Log(Tag + ".tick.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    /// <summary>F5 备用入口：没有按钮可点的场合（按钮被原版彻底干掉）也能手动开关。</summary>
    internal static void ToggleManual()
    {
        try
        {
            if (IsOpen)
            {
                CloseCurrent();
                return;
            }

            MirrorDungeonIconManagerInBattleScene mgr = FindBattleIconManager();
            if (mgr == null)
            {
                Diag.Log(Tag + ".nobattle", "当前不在战斗场景，饰品清单只在战斗内可用");
                Plugin.Logger?.LogInfo("[MirrorBoost] 饰品清单只在战斗内可打开");
                return;
            }

            Open(mgr);
        }
        catch (Exception ex)
        {
            Diag.Log(Tag + ".manual.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    private static void CloseCurrent()
    {
        EgoGiftListPopup p = _popupRef;
        OnClosed();
        if (p == null) return;
        try { p.Close(); } catch { }
    }

    private static void OnButtonClicked()
    {
        try
        {
            if (IsOpen)
            {
                CloseCurrent();
                return;
            }

            Open(FindBattleIconManager());
        }
        catch (Exception ex)
        {
            Diag.Log(Tag + ".click.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    /// <summary>确认原生饰品按钮的点击归我们管；按钮换代（换关卡重建 UI）时自动重接。</summary>
    internal static void EnsureWired()
    {
        try
        {
            MirrorDungeonIconManagerInBattleScene mgr = FindBattleIconManager();
            if (mgr == null)
            {
                ResetButton();
                return;
            }

            UIButton btn = null;
            try { btn = mgr.btn_egoGiftPopup; } catch { }
            if (btn == null)
            {
                ResetButton();
                return;
            }

            IntPtr ptr = IntPtr.Zero;
            try { ptr = btn.Pointer; } catch { }
            if (ptr == IntPtr.Zero) return;
            if (ptr == _buttonPtr) return;

            UnityClickEvent orig = null;
            try { orig = btn._onClick; } catch { }

            UnityClickEvent ev = new UnityClickEvent();
            System.Action managed = () => OnButtonClicked();
            UnityAction action = managed;   /* 走 UnityAction 的隐式转换 */
            ((UnityEvent)ev).AddListener(action);

            try { btn._onClick = ev; }
            catch (Exception ex)
            {
                Diag.Log(Tag + ".wire.err", ex.GetType().Name + ":" + ex.Message);
                return;
            }

            _button = btn;
            _buttonPtr = ptr;
            _origClick = orig;
            _ourClick = ev;
            _ourAction = action;

            if (!_wiredLogged)
            {
                _wiredLogged = true;
                Diag.Log(Tag + ".wired", "已接管原生饰品按钮点击（点开才显示，非常驻）");
                Plugin.Logger?.LogInfo("[MirrorBoost] 饰品清单改为原版点开式：战斗中点击饰品按钮查看");
            }
        }
        catch (Exception ex)
        {
            Diag.Log(Tag + ".ensure.err", ex.GetType().Name + ":" + ex.Message);
        }
    }

    private static void ResetButton()
    {
        if (_buttonPtr == IntPtr.Zero && _button == null) return;
        try
        {
            if (_button != null && _origClick != null) _button._onClick = _origClick;
        }
        catch { }

        _button = null;
        _buttonPtr = IntPtr.Zero;
        _origClick = null;
        _ourClick = null;
        _ourAction = null;
        _wiredLogged = false;
    }

    /// <summary>与实战注入共用同一份列表，保证弹窗里看到的档位就是实际生效的档位。</summary>
    internal static Il2CppGiftList BuildList(bool force = false)
    {
        if (!force && _cache != null && (Time.unscaledTime - _cacheAt) < 1f) return _cache;

        Il2CppGiftList list = null;
        try { list = BoostNativeGiftManager.SharedGiftList(); } catch { }
        if (list == null) list = new Il2CppGiftList();

        _cache = list;
        _cacheAt = Time.unscaledTime;
        return list;
    }

    /// <summary>用原版弹窗展示我们的饰品清单：不缩放、不挪位置、不动 raycast。</summary>
    internal static void Open(MirrorDungeonIconManagerInBattleScene mgr)
    {
        try
        {
            Il2CppGiftList list = BuildList(true);
            int count = 0;
            try { count = list.Count; } catch { }
            if (count == 0)
            {
                if (!_emptyLogged)
                {
                    _emptyLogged = true;
                    Diag.Log(Tag + ".empty", "当前没有可显示的饰品（配置为空），点开也不会有内容");
                }
                Plugin.Logger?.LogInfo("[MirrorBoost] 当前没有可显示的饰品（配置为空）");
                return;
            }
            _emptyLogged = false;

            EgoGiftListPopup popup = null;
            if (mgr != null)
            {
                try { popup = mgr.GetEgoGiftListPopup(); }
                catch (Exception ex) { Diag.Log(Tag + ".native.err", ex.GetType().Name + ":" + ex.Message); }
            }
            if (popup == null) popup = ResolveFallback();
            if (popup == null)
            {
                Diag.Log(Tag + ".nopopup", "未能取得原版 EgoGiftListPopup（可能不在战斗内）");
                return;
            }

            _items = list;
            _popupRef = popup;
            _popupPtr = popup.Pointer;
            _tabMgrPtr = popup._tabUIManager != null ? ((Il2CppObjectBase)popup._tabUIManager).Pointer : IntPtr.Zero;
            _open = true;

            Il2CppTabList tabs = new Il2CppTabList();
            tabs.Add(SingleTab);

            MirrorDungeonIconManagerInBattleScene owner = mgr;
            Il2CppSystem.Action onClose = (System.Action)(() =>
            {
                OnClosed();
                try { if (owner != null) owner.OnCloseEgoGiftPopup(); } catch { }
            });
            Il2CppSystem.Action<TabType> onTabSelected = (System.Action<TabType>)(tab => { });

            EgoGiftListPopup.Params parms = new EgoGiftListPopup.Params(
                (Il2CppSystem.Func<int, bool>)null,
                (Il2CppSystem.Func<int, bool>)null,
                onTabSelected,
                PopupTitle + " (" + count + ")");

            popup.SetDataOpen(list, onClose, tabs, true, parms);

            if (popup._tabUIManager != null)
                _tabMgrPtr = ((Il2CppObjectBase)popup._tabUIManager).Pointer;

            if (!_nativeLogged)
            {
                _nativeLogged = true;
                Diag.Log(Tag + ".native", "已用原版弹窗打开饰品清单 件数=" + count);
            }
            Diag.Log(Tag + ".open", "饰品清单已打开（原版形态） 件数=" + count);
        }
        catch (Exception ex)
        {
            OnClosed();
            Diag.Log(Tag + ".open.err", ex.GetType().Name + ":" + ex.Message);
            Plugin.Logger?.LogWarning("[MirrorBoost] 原生饰品清单打开失败: " + ex.Message);
        }
    }

    /// <summary>兜底取弹窗：先问镜牢管理器，再直接找场景里已经存在的弹窗实例。</summary>
    private static EgoGiftListPopup ResolveFallback()
    {
        try
        {
            MirrorDungeonIconManagerInBattleScene mgr = UnityEngine.Object.FindObjectOfType<MirrorDungeonIconManagerInBattleScene>();
            if (mgr != null)
            {
                EgoGiftListPopup p = mgr.GetEgoGiftListPopup();
                if (p != null) return p;
            }
        }
        catch { }

        try { return UnityEngine.Object.FindObjectOfType<EgoGiftListPopup>(); }
        catch { return null; }
    }

    /// <summary>取战斗场景里的镜牢图标管理器（原生弹窗的持有者）。</summary>
    internal static MirrorDungeonIconManagerInBattleScene FindBattleIconManager()
    {
        try
        {
            BattleUI.BattleUIRoot root = null;
            try { root = SingletonBehavior<BattleUI.BattleUIRoot>.Instance; } catch { }
            if (root != null)
            {
                BattleUI.UIRoot.BattleBasicUIController basic = null;
                try { basic = root.BattleBasicUIController; } catch { }
                if (basic != null)
                {
                    BattleUI.EvilStock.EvilStockController stock = null;
                    try { stock = basic.EvilStockController; } catch { }
                    if (stock != null)
                    {
                        MirrorDungeonIconManagerInBattleScene mgr = null;
                        try { mgr = stock._mirrorDungeonButton; } catch { }
                        if (mgr != null) return mgr;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Diag.Log(Tag + ".mgr.err", ex.GetType().Name + ":" + ex.Message);
        }

        try { return UnityEngine.Object.FindObjectOfType<MirrorDungeonIconManagerInBattleScene>(); }
        catch { return null; }
    }
}

/// <summary>拦截原版页签过滤：凡是本模块打开的弹窗，一律返回我们自己的列表。</summary>
[HarmonyPatch(typeof(EgoGiftListPopup), "GetFilteredEgoGiftListByTabType",
    new Type[] { typeof(Il2CppGiftList), typeof(TabType) })]
internal static class Patch_NativePopup_FilteredList
{
    private static bool Prefix(EgoGiftListPopup __instance, TabType tabType, ref Il2CppGiftList __result)
    {
        if (!GiftNativePopup.IsOurs(__instance)) return true;
        __result = GiftNativePopup.Items;
        return false;
    }
}

/// <summary>拦截原版页签名：镜牢外不该出现「候选 / 排除候选」这种字样。</summary>
[HarmonyPatch(typeof(EgoGiftListPopupTabUIManager), "GetTabName", new Type[] { typeof(TabType) })]
internal static class Patch_NativePopup_TabName
{
    private static bool Prefix(EgoGiftListPopupTabUIManager __instance, ref string __result)
    {
        if (!GiftNativePopup.IsOurTabManager(__instance)) return true;
        __result = "E.G.O 饰品";
        return false;
    }
}

/// <summary>弹窗关闭时清掉指针，避免下次误拦原版自己的饰品列表；不自动重开。</summary>
[HarmonyPatch(typeof(EgoGiftListPopup), "Close")]
internal static class Patch_NativePopup_Close
{
    private static void Postfix(EgoGiftListPopup __instance)
    {
        if (GiftNativePopup.IsOurs(__instance)) GiftNativePopup.OnClosed();
    }
}

/// <summary>
/// 原版按镜牢进度决定饰品按钮存不存在，非镜牢战斗里它会把按钮关掉。
/// 我们配了饰品就让它一直可见并显示数量，否则玩家没有可点的入口。
/// </summary>
[HarmonyPatch(typeof(MirrorDungeonIconManagerInBattleScene), "SetActiveMirrorDungeonEgoGiftButton",
    new Type[] { typeof(bool) })]
internal static class Patch_NativeGiftButton_SetActive
{
    private static bool Prefix(MirrorDungeonIconManagerInBattleScene __instance)
    {
        try
        {
            if (!GiftNativePopup.HasAnyGifts) return true;

            ((Component)__instance).gameObject.SetActive(true);

            UIButton btn = null;
            try { btn = __instance.btn_egoGiftPopup; } catch { }
            if (btn != null)
            {
                try { ((Component)btn).gameObject.SetActive(true); } catch { }
            }

            try { __instance.SetActivationCountText(GiftNativePopup.ItemCount); } catch { }
            try { __instance.SetPlayEgoGiftActivationFlickerAnimation(false); } catch { }
            try { __instance.SetEgoGiftActivationImageEnable(false); } catch { }

            GiftNativePopup.EnsureWired();
            return false;   /* 跳过原版：它会按镜牢进度把按钮关掉 / 改文本 */
        }
        catch
        {
            return false;
        }
    }
}
