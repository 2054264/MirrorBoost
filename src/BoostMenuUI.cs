using System;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace MirrorBoost;

/// <summary>在 Lethe 的 F9 菜单（Lobby）里塞一栏 MirrorBoost 快捷入口</summary>
internal static class BoostMenuUI
{
    private static bool _resolved;
    private static FieldInfo _inLobbyField;
    private static PropertyInfo _inLobbyProp;
    private static MethodInfo _guiEnsure;
    private static MethodInfo _guiSetGameInput;
    private static FieldInfo _guiSectionField;
    private static PropertyInfo _guiSectionProp;
    private static Type _storyMenuType;
    private static FieldInfo _storyMenuOpenField;
    private static MethodInfo _findStoryMenu;
    private static GUIStyle _rowLabel;
    private static bool _warned;

    internal static void EnsureResolved()
    {
        if (_resolved) return;
        _resolved = true;
        try
        {
            Type chapters = Plugin.FindTypeByFullName("Lethe.Patches.CustomChapters", "Merged", "Lethe");
            if (chapters != null)
            {
                _inLobbyField = AccessTools.Field(chapters, "InLobby");
                _inLobbyProp = AccessTools.Property(chapters, "InLobby");
            }

            Type gui = Plugin.FindTypeByFullName("Lethe.Utils.LetheGUI", "Merged", "Lethe");
            if (gui != null)
            {
                _guiEnsure = AccessTools.Method(gui, "Ensure", null, null);
                _guiSetGameInput = AccessTools.Method(gui, "SetGameInput", new Type[] { typeof(bool) }, null);
                _guiSectionField = AccessTools.Field(gui, "Section");
                _guiSectionProp = AccessTools.Property(gui, "Section");
            }

            _storyMenuType = Plugin.FindTypeByFullName("Lethe.Patches.StoryMenuBehavior", "Merged", "Lethe");
            if (_storyMenuType == null) return;
            _storyMenuOpenField = AccessTools.Field(_storyMenuType, "_open");
            foreach (MethodInfo m in typeof(UnityEngine.Object).GetMethods(BindingFlags.Static | BindingFlags.Public))
            {
                if (m.Name == "FindObjectOfType" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
                {
                    _findStoryMenu = m.MakeGenericMethod(_storyMenuType);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Warn("[MirrorBoost] Lethe 反射解析失败: " + ex.Message);
        }
    }

    private static void Warn(string msg)
    {
        if (_warned) return;
        _warned = true;
        Plugin.Logger?.LogWarning(msg);
    }

    private static bool IsInLobby()
    {
        EnsureResolved();
        try
        {
            if (_inLobbyField != null && _inLobbyField.GetValue(null) is bool b1) return b1;
            if (_inLobbyProp != null && _inLobbyProp.GetValue(null) is bool b2) return b2;
        }
        catch { }
        return false;
    }

    private static GUIStyle GetSectionStyle()
    {
        try { _guiEnsure?.Invoke(null, null); } catch { }
        try
        {
            object o1 = _guiSectionField?.GetValue(null);
            if (o1 is GUIStyle s1) return s1;
            object o2 = _guiSectionProp?.GetValue(null);
            if (o2 is GUIStyle s2) return s2;
        }
        catch { }
        return GUI.skin.label;
    }

    private static string Label(string csv)
    {
        if (string.IsNullOrEmpty(csv)) return "无";
        var sb = new System.Text.StringBuilder();
        foreach (string raw in csv.Split(','))
        {
            string k = raw.Trim().ToLowerInvariant();
            string name = k == BoostConfig.EffectCoin ? "硬币" : k == BoostConfig.EffectHp ? "血量" : k == BoostConfig.EffectPower ? "威力" : k;
            if (name.Length == 0) continue;
            if (sb.Length > 0) sb.Append('+');
            sb.Append(name);
        }
        return sb.Length == 0 ? "无" : sb.ToString();
    }

    internal static void DrawF9Section()
    {
        try
        {
            Probe.Mark("menu.f9 draw begin");
            if (!IsInLobby()) return;
            Probe.Mark("menu.f9 in lobby, drawing");
            GUIStyle section = GetSectionStyle();
            if (_rowLabel == null)
                _rowLabel = new GUIStyle(GUI.skin.label) { wordWrap = true, stretchWidth = true };

            GUILayout.Label("MirrorBoost · 强化配置台", section, Array.Empty<GUILayoutOption>());
            GUILayout.Label("我方：" + Label(BoostConfig.PlayerCsv()) +
                            "  |  敌方：" + Label(BoostConfig.EnemyCsv()) +
                            "  |  配置台端口：" + WebServer.Port,
                            _rowLabel, GUILayout.ExpandWidth(true));
            if (GUILayout.Button("打开强化配置台", GUILayout.ExpandWidth(true)))
            {
                CloseF9Panel();
                WebServer.OpenInBrowser();
            }
        }
        catch (Exception ex)
        {
            Warn("[MirrorBoost] 菜单绘制失败: " + ex.Message);
        }
    }

    private static void CloseF9Panel()
    {
        try
        {
            EnsureResolved();
            if (_findStoryMenu != null && _storyMenuOpenField != null)
            {
                object obj = _findStoryMenu.Invoke(null, null);
                if (obj != null) _storyMenuOpenField.SetValue(obj, false);
            }
            _guiSetGameInput?.Invoke(null, new object[] { true });
        }
        catch { }
    }
}

[HarmonyPatch]
internal static class Patch_CustomChapters_DrawMenuSection
{
    private static MethodBase ResolveTarget()
    {
        Type type = Plugin.FindTypeByFullName("Lethe.Patches.CustomChapters", "Merged", "Lethe");
        if (type == null) return null;
        return AccessTools.Method(type, "DrawMenuSection", null, null);
    }

    private static bool Prepare() => ResolveTarget() != null;

    private static MethodBase TargetMethod() => ResolveTarget();

    private static void Postfix() => BoostMenuUI.DrawF9Section();
}
