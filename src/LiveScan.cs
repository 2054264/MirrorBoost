using System;
using System.Collections.Generic;
using System.Text;

namespace MirrorBoost;

/// <summary>
/// 「按人头看 buff」的数据源：战斗内把当前我方在场单位（游戏最多上场 7 人）连同身上的
/// buff、被动一起快照下来，配置台按人头像展示，点谁看谁。
/// 与 BuffValueScan / PassiveScan 的区别：那两个是跨战斗累积的「扁平清单」，
/// 这里只保留本场当前这一刻的真实归属，死了的人自然消失。
/// </summary>
internal static class LiveScan
{
    internal sealed class LiveBuff
    {
        public int Kw;
        public string Name = "";
        public string Enum = "";
        public int Stack;
        public int AbilCount;
    }

    internal sealed class LivePassive
    {
        public int Id;
        public string Name = "";
        public string Desc = "";
    }

    internal sealed class LiveUnit
    {
        public int Id;
        public int Persona = -1;
        public string Name = "";
        public List<LiveBuff> Buffs = new List<LiveBuff>();
        public List<LivePassive> Passives = new List<LivePassive>();
    }

    private static readonly object Gate = new object();
    private static List<LiveUnit> _units = new List<LiveUnit>();
    private static int _revision;

    internal static int Revision
    {
        get { lock (Gate) { return _revision; } }
    }

    internal static void Clear()
    {
        lock (Gate)
        {
            _units = new List<LiveUnit>();
            _revision++;
        }
    }

    /// <summary>战斗中拉一次快照（挂 OnBattleStart / OnRoundStart）</summary>
    internal static void Refresh(BattleObjectManager manager)
    {
        if (manager == null) return;
        var next = new List<LiveUnit>();
        try
        {
            var list = manager.GetAliveList(false, (UNIT_FACTION)0);
            if (list == null) return;

            for (int i = 0; i < list.Count; i++)
            {
                BattleUnitModel unit = list[i];
                if (unit == null) continue;
                if (!BuffValueScan.IsMine(unit)) continue;

                var u = new LiveUnit();
                try { u.Id = BoostUtil.UnitIdOf(unit); } catch { u.Id = -1; }

                /* 人格头像：拿单位的人格静态数据，让导出器把头像落成 PNG 给配置台用 */
                try
                {
                    var ud = unit.UnitDataModel;
                    if (ud != null)
                    {
                        var sd = ud._classInfo;
                        if (sd != null)
                        {
                            u.Persona = sd.id;
                            PersonaIconExport.Ensure(u.Persona, sd);
                        }
                    }
                }
                catch { }

                try { u.Name = BoostUtil.NameOf(unit); } catch { u.Name = ""; }
                if (string.IsNullOrEmpty(u.Name)) u.Name = "单位 " + u.Id;

                /* buff：_buffDetail 里当前还在生效的那些 */
                BuffDetail detail = null;
                try { detail = unit._buffDetail; } catch { }
                if (detail != null)
                {
                    Il2CppSystem.Collections.Generic.List<BuffModel> models = null;
                    try { models = detail.GetActivatedBuffModelAll(); } catch { }
                    if (models != null)
                    {
                        for (int m = 0; m < models.Count; m++)
                        {
                            BuffModel model = models[m];
                            if (model == null) continue;
                            int kw = -1;
                            try { kw = (int)model.GetMainKeyword(); } catch { continue; }
                            if (kw < 0) continue;

                            var lb = new LiveBuff { Kw = kw };
                            try { lb.Stack = model.GetCurrentStack(); } catch { }
                            try
                            {
                                var info = model.GetBuffInfo(0);
                                if (info != null) lb.Name = info.GetName() ?? "";
                            }
                            catch { }
                            try
                            {
                                var abs = model.GetAbilities();
                                if (abs != null) lb.AbilCount = abs.Count;
                            }
                            catch { }
                            try { lb.Enum = BoostDot.KeywordName(kw); } catch { lb.Enum = ""; }
                            if (lb.Name.Length > 80) lb.Name = lb.Name.Substring(0, 80);
                            u.Buffs.Add(lb);
                        }
                    }
                }

                /* 被动：UnitModel 上挂着的被动列表 */
                try
                {
                    var passives = unit.GetPassiveList();
                    if (passives != null)
                    {
                        for (int p = 0; p < passives.Count; p++)
                        {
                            var pm = passives[p];
                            if (pm == null) continue;
                            var lp = new LivePassive();
                            try
                            {
                                var info = pm.ClassInfo;
                                if (info == null) continue;
                                lp.Id = info.id;
                                try { lp.Name = info.GetName() ?? ""; } catch { }
                                try { lp.Desc = info.GetDesc() ?? ""; } catch { }
                            }
                            catch { continue; }
                            if (lp.Name.Length > 60) lp.Name = lp.Name.Substring(0, 60);
                            if (lp.Desc.Length > 220) lp.Desc = lp.Desc.Substring(0, 220);
                            lp.Desc = lp.Desc.Replace("\r", " ").Replace("\n", " ").Replace("|", "/");
                            u.Passives.Add(lp);
                        }
                    }
                }
                catch { }

                next.Add(u);
            }
        }
        catch (Exception ex)
        {
            try { Diag.Log("live.scan.err", ex.GetType().Name + ":" + ex.Message); } catch { }
            return;
        }

        // 切场景 / 结算瞬间会短暂拿不到人，别拿空结果把已有快照抹掉
        if (next.Count == 0) return;

        lock (Gate)
        {
            _units = next;
            _revision++;
        }
    }

    internal static string BuildJson()
    {
        List<LiveUnit> snap;
        lock (Gate)
        {
            snap = _units;
            var sb = new StringBuilder();
            // 单位按站位顺序输出；同名同 id 的重复件（复制体）用槽位序号区分
            sb.Append('[');
            for (int i = 0; i < snap.Count; i++)
            {
                LiveUnit u = snap[i];
                if (i > 0) sb.Append(',');
                sb.Append("{\"slot\":").Append(i + 1)
                  .Append(",\"id\":").Append(u.Id)
                  .Append(",\"persona\":").Append(u.Persona)
                  .Append(",\"picon\":").Append(PersonaIconExport.Has(u.Persona) ? 1 : 0)
                  .Append(",\"name\":\"").Append(WebServer.JsonEscape(u.Name)).Append('"');

                sb.Append(",\"buffs\":[");
                for (int b = 0; b < u.Buffs.Count; b++)
                {
                    LiveBuff lb = u.Buffs[b];
                    if (b > 0) sb.Append(',');
                    sb.Append("{\"kw\":").Append(lb.Kw)
                      .Append(",\"name\":\"").Append(WebServer.JsonEscape(lb.Name)).Append('"')
                      .Append(",\"enum\":\"").Append(WebServer.JsonEscape(lb.Enum)).Append('"')
                      .Append(",\"stack\":").Append(lb.Stack)
                      .Append(",\"abil\":").Append(lb.AbilCount)
                      .Append('}');
                }
                sb.Append(']');

                sb.Append(",\"passives\":[");
                for (int p = 0; p < u.Passives.Count; p++)
                {
                    LivePassive lp = u.Passives[p];
                    if (p > 0) sb.Append(',');
                    sb.Append("{\"id\":").Append(lp.Id)
                      .Append(",\"name\":\"").Append(WebServer.JsonEscape(lp.Name)).Append('"')
                      .Append(",\"desc\":\"").Append(WebServer.JsonEscape(lp.Desc)).Append('"')
                      .Append('}');
                }
                sb.Append("]}");
            }
            sb.Append(']');
            return sb.ToString();
        }
    }
}

/* ---------------- 快照触发 ---------------- */

[HarmonyLib.HarmonyPatch(typeof(BattleObjectManager), "OnRoundStart_Model_Before",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_LiveRound
{
    private static void Postfix(BattleObjectManager __instance)
    {
        try { LiveScan.Refresh(__instance); } catch { }
    }
}

[HarmonyLib.HarmonyPatch(typeof(BattleObjectManager), "OnBattleStart_Model",
    new Type[] { typeof(BATTLE_EVENT_TIMING) })]
internal static class Patch_LiveBattleStart
{
    private static void Postfix(BattleObjectManager __instance)
    {
        try
        {
            LiveScan.Clear();
            LiveScan.Refresh(__instance);
        }
        catch { }
    }
}
