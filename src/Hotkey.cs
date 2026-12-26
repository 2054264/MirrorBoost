using System;
using BepInEx.Configuration;
using UnityEngine;

namespace MirrorBoost;

/// <summary>
/// 全局热键总开关：
///   默认 F8，可在 BepInEx\config\ 下本插件的 cfg 文件里 [Hotkey] ToggleKey 改（填 KeyCode 名，如 F8/F9/Insert/Home）。
///   按一下切换所有强化的总开关——关闭时所有补丁直接放行、不改任何数值；
///   状态写入 boost_settings.txt 的 hotkey.off=1，重启后保持；HUD 与日志都会提示当前状态。
/// </summary>
internal static class HotkeyModule
{
    internal static ConfigEntry<string> KeyEntry;
    internal static string KeyName = "F8";
    internal static KeyCode Key = KeyCode.F8;

    internal static void Init(Plugin plugin)
    {
        try
        {
            if (plugin != null && plugin.Config != null)
            {
                KeyEntry = plugin.Config.Bind("Hotkey", "ToggleKey", "F8",
                    "总开关热键，填 Unity KeyCode 名称（F8 / F9 / F10 / Insert / Home / BackQuote …）");
                string raw = (KeyEntry.Value ?? "").Trim();
                if (raw.Length > 0) KeyName = raw;
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning($"[MirrorBoost] 热键配置项注册失败，使用默认 F8: {ex.Message}");
        }

        Key = ParseKey(KeyName);

        try
        {
            var comp = plugin.AddComponent<HotkeyBehaviour>();
            if (comp == null)
                Plugin.Logger?.LogWarning("[MirrorBoost] 热键组件创建失败，热键不可用");
            else
                Plugin.Logger?.LogInfo($"[MirrorBoost] 热键总开关就绪：{KeyName}（当前 {(BoostConfig.Enabled ? "启用" : "关闭")}）");
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning($"[MirrorBoost] 热键组件挂载失败，热键不可用: {ex.Message}");
        }
    }

    private static KeyCode ParseKey(string name)
    {
        try
        {
            if (!string.IsNullOrEmpty(name))
            {
                object v = Enum.Parse(typeof(KeyCode), name.Trim(), true);
                if (v is KeyCode k) return k;
            }
        }
        catch
        {
            Plugin.Logger?.LogWarning($"[MirrorBoost] 无法识别的热键名「{name}」，回退 F8");
        }
        return KeyCode.F8;
    }
}

/// <summary>每帧轮询热键（保证「一按立刻切换」，不受战斗回合事件影响），并在屏幕上方绘制状态提示。</summary>
public sealed class HotkeyBehaviour : MonoBehaviour
{
    private const float ToastSeconds = 3f;

    private bool _wasDown;
    private bool _wasDown5;
    private bool _wasDown10;
    private bool _inputBroken;
    private string _toastText = "";
    private float _toastUntil;

    private void Update()
    {
        // 饰品清单走原生 EgoGiftListPopup 通道：战斗里点原生饰品按钮打开，F5 是备用开关（不常驻、不遮挡）
        try { GiftNativePopup.Tick(); } catch { }

        if (_inputBroken) return;
        try
        {
            bool down = Input.GetKey(HotkeyModule.Key);
            if (down && !_wasDown)
            {
                bool enabled = BoostConfig.ToggleHotkey();
                _toastText = enabled
                    ? "MirrorBoost 强化：已启用"
                    : "MirrorBoost 强化：已关闭（全部放行）";
                _toastUntil = Time.unscaledTime + ToastSeconds;
                Plugin.Logger?.LogWarning($"[MirrorBoost] 热键 {HotkeyModule.KeyName} 切换总开关 -> "
                    + (enabled ? "启用" : "关闭（hotkey.off=1 已写入配置）"));
            }
            _wasDown = down;

            bool down5 = Input.GetKey(KeyCode.F5);
            if (down5 && !_wasDown5) GiftNativePopup.ToggleManual();
            _wasDown5 = down5;

            bool down10 = Input.GetKey(KeyCode.F10);
            if (down10 && !_wasDown10) GiftInventory.Dump();
            _wasDown10 = down10;
        }
        catch (Exception ex)
        {
            _inputBroken = true;
            Plugin.Logger?.LogWarning($"[MirrorBoost] 热键轮询失败（游戏可能未使用旧版 Input），热键不可用: {ex.Message}");
        }
    }

    private void OnGUI()
    {
        try
        {
            if (_toastText.Length == 0) return;
            if (Time.unscaledTime > _toastUntil) return;

            var style = new GUIStyle();
            style.fontSize = 20;
            style.fontStyle = FontStyle.Bold;
            style.alignment = TextAnchor.MiddleCenter;
            style.normal.textColor = Color.white;
            style.padding = new RectOffset(12, 12, 8, 8);

            var rect = new Rect(Screen.width * 0.5f - 250f, 52f, 500f, 52f);
            var old = GUI.color;
            GUI.color = new Color(0.05f, 0.09f, 0.16f, 0.86f);
            GUI.DrawTexture(rect, Texture2D.whiteTexture);
            GUI.color = old;
            GUI.Label(rect, _toastText, style);
        }
        catch { }
    }
}
