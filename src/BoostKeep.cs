using System;
using System.Collections.Generic;

namespace MirrorBoost;

/// <summary>
/// 我方常驻 buff：每回合开始给我方存活单位把指定 buff 补到目标层数，并配合「层数不消耗」锁住不衰减。
/// 配置：keep.关键字=层数（关键字可为数字或枚举名），只作用于我方，受 persons 白名单约束；
///       keep.关键字.persons=1,2 可给单条 buff 单独指定人格，留空/缺省则沿用全局 persons 白名单。
/// </summary>
internal static class BoostKeep
{
    private const int MaxStack = 999;

    internal static void Apply(BattleObjectManager manager)
    {
        if (manager == null) return;
        // 热键总开关禁用时直接放行，不加任何 buff
        if (!BoostConfig.Enabled) return;
        Dictionary<int, int> keeps;
        try { keeps = BoostConfig.KeepSnapshot(); }
        catch { return; }
        if (keeps == null || keeps.Count == 0) return;

        int done = 0;
        try
        {
            var list = manager.GetAliveList(false, (UNIT_FACTION)0);
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                BattleUnitModel unit = list[i];
                if (unit == null) continue;
                // 全局人格白名单：作为未单独指定人格时的默认判定（按名字判定）
                bool globalPass = BoostUtil.PersonPass(unit, 0);

                foreach (var kv in keeps)
                {
                    int kw = kv.Key;
                    // 该条常驻单独指定了人格就只认那份名单，否则沿用全局 persons 白名单
                    string pname = BoostUtil.NameOf(unit);
                    if (!BoostConfig.KeepPersonAllowed(kw, pname, globalPass)) continue;
                    int want = kv.Value <= 0 ? 1 : kv.Value;
                    if (want > MaxStack) want = MaxStack;
                    try
                    {
                        int cur = 0;
                        int curTurn = 0;
                        try { cur = unit.GetActivatedBuffStack((BUFF_UNIQUE_KEYWORD)kw, false); } catch { cur = 0; }
                        try { curTurn = unit.GetActivatedBuffTurn((BUFF_UNIQUE_KEYWORD)kw, false); } catch { curTurn = 0; }

                        int addStack = want - cur;
                        if (addStack < 0) addStack = 0;
                        // 层数够了就把剩余回合数续上，避免带回合数的 buff 到点消失
                        int addTurn = curTurn < 1 ? 1 : 0;
                        if (addStack == 0 && addTurn == 0) continue;

                        int a = 0, b = 0, c = 0, d = 0;
                        unit.AddBuff_NonGiver((BUFF_UNIQUE_KEYWORD)kw, addStack, addTurn, 0,
                            ABILITY_SOURCE_TYPE.SYSTEM_ABILITY, BATTLE_EVENT_TIMING.ON_START_ROUND,
                            null, out a, out b, out c, out d);
                        done++;
                        if (done <= 8)
                            Diag.Log("keep.apply", $"uid={BoostUtil.UnitIdOf(unit)} kw={kw}({BoostDot.KeywordName(kw)}) {cur}->{want}");
                    }
                    catch (Exception ex)
                    {
                        Diag.Log("keep.err", $"kw={kw} {ex.GetType().Name}:{ex.Message}");
                    }
                }
            }
            if (done > 0)
                Plugin.Logger?.LogInfo($"[MirrorBoost] 常驻 buff 已补 回合={BoostRound.Round} 次数={done}");
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning("[MirrorBoost] 常驻 buff 施加失败: " + ex.Message);
        }
    }
}
