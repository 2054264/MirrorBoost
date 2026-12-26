using System;
using System.Collections.Generic;

namespace MirrorBoost;

/// <summary>
/// 触发队列消费泵 —— 补上 il2cpp 侧缺失的那一环。
///
/// 背景：DungeonAbility 的「造成伤害」不是就地生效，而是走
/// AddTriggeredData_HpDamage_DungeonAbility(value, targetInstanceID, ...)
/// 把一条 AbilityTriggeredData 塞进自己的能力触发队列
/// （AbilityBase._abilityTriggeredDataList），真正执行由「单位身上的
/// BuffModel / PassiveModel」在相位末调 GetTriggeredData(timing) 取走。
///
/// 我们的饰品挂在自建 EgoGiftManager 上，不在任何单位的 buff / 被动列表里，
/// 所以队列从头到尾没人取：数值算好了、躺在 Ability 对象里、随战斗结束销毁。
/// 表现就是「层数加了、层数清了、天上没人掉下来」——
/// 9314「请遵从管制」的管制员登场伤害、93142「鞣制罪犯」的发射伤害都是这么丢的。
///
/// 这里在相位派发之后主动把队列取出来执行，再清空，恢复原版效果。
/// </summary>
internal static class BoostTriggerPump
{
    private const string Tag = "gift.trigger";

    /// <summary>同一去重键只打一次日志，避免每场战斗刷屏</summary>
    private static readonly HashSet<string> _logged = new HashSet<string>(StringComparer.Ordinal);

    private static int _pumps;
    private static int _dmgHits;
    private static long _dmgTotal;
    private static int _buffGives;

    /// <summary>泵一个相位：把自建 manager 上所有饰品能力的触发队列取出来执行</summary>
    internal static void Pump(BattleObjectManager bom, BATTLE_EVENT_TIMING timing)
    {
        if (bom == null) return;

        EgoGiftManager mgr = BoostNativeGiftManager.AllyManagerForPump;
        if (mgr == null) return;

        Il2CppSystem.Collections.Generic.List<AcquiredEgoGift> gifts = null;
        try { gifts = mgr.GetAllActivatedEGOGifts(); }
        catch (Exception ex) { LogOnce("gifts", "取已激活饰品异常 " + ex.GetType().Name + ":" + ex.Message); }

        if (gifts == null || gifts.Count == 0)
        {
            try { gifts = mgr._egoGiftList; } catch { }
        }
        if (gifts == null || gifts.Count == 0) return;

        Dictionary<int, BattleUnitModel> index = BuildUnitIndex(bom);

        int giftCount = gifts.Count;
        for (int i = 0; i < giftCount; i++)
        {
            AcquiredEgoGift gift = null;
            try { gift = gifts[i]; } catch { continue; }
            if (gift == null) continue;

            Il2CppSystem.Collections.Generic.List<EGOGiftAbility> abils = null;
            try { abils = gift.GetEgoGiftAbilityList(); } catch { }
            if (abils == null || abils.Count == 0) continue;

            int abilCount = abils.Count;
            for (int k = 0; k < abilCount; k++)
            {
                EGOGiftAbility abil = null;
                try { abil = abils[k]; } catch { continue; }
                if (abil == null) continue;
                try { PumpAbility(gift, abil, index, timing); }
                catch (Exception ex) { LogOnce("abil", "泵能力异常 " + ex.GetType().Name + ":" + ex.Message); }
            }
        }

        _pumps++;
    }

    /// <summary>泵单个能力：取队列 → 逐条执行 → 清空</summary>
    private static void PumpAbility(AcquiredEgoGift gift, EGOGiftAbility abil,
        Dictionary<int, BattleUnitModel> index, BATTLE_EVENT_TIMING timing)
    {
        Il2CppSystem.Collections.Generic.List<AbilityTriggeredData> list = null;
        try { list = abil.GetTriggeredData(timing); } catch { return; }
        if (list == null || list.Count == 0) return;

        int count = list.Count;
        for (int i = 0; i < count; i++)
        {
            AbilityTriggeredData td = null;
            try { td = list[i]; } catch { continue; }
            if (td == null) continue;

            ABILITY_TRIGGERED_VALUE_TYPE type;
            try { type = td.Type; } catch { continue; }

            int targetId = 0;
            try { targetId = td.TargetInstanceID; } catch { }
            int value = 0;
            try { value = td.Value; } catch { }

            if (type == ABILITY_TRIGGERED_VALUE_TYPE.HP_DAMAGE)
            {
                ApplyHpDamage(gift, index, timing, targetId, value);
            }
            else if (type == ABILITY_TRIGGERED_VALUE_TYPE.GIVE_BUFF)
            {
                /* 93143 的「对最高伤害敌人施加 1 层 RestrictDeniedExtreme」就是这类。
                   之前这里被当成「原版会直接操作 buff」放过了，实际上它同样只入队、
                   由单位身上的 BuffModel 取走执行 —— 我们自建 manager 的能力没有单位
                   帮他取，于是层数永远上不去，93144 的「层数之和 ≥3 管制员登场」
                   就永远不满足。这里是层数的唯一来源，必须补上。 */
                ApplyGiveBuff(gift, index, timing, td, targetId);
            }
            else
            {
                /* 解 buff / 削韧等类型暂不接管，只记录，避免重复生效 */
                LogOnce("type:" + (int)type,
                    $"未接管触发类型 {(int)type} 饰品={GiftKey(gift)} 目标={targetId} 值={value}");
            }
        }

        /* 队列已经消费完，清掉，防止下次相位重复执行 */
        try { abil.ClearTriggeredDataList(timing); } catch { }
    }

    /// <summary>把一条 HP 伤害触发数据真正打出去</summary>
    private static void ApplyHpDamage(AcquiredEgoGift gift,
        Dictionary<int, BattleUnitModel> index, BATTLE_EVENT_TIMING timing, int targetId, int value)
    {
        if (value <= 0) return;

        BattleUnitModel unit;
        if (!index.TryGetValue(targetId, out unit) || unit == null)
        {
            LogOnce("noTarget:" + targetId,
                $"伤害目标不在场 饰品={GiftKey(gift)} 目标={targetId} 值={value} 场景单位数={index.Count}");
            return;
        }

        int real;
        try
        {
            /* 饰品伤害无攻击动作、无硬币，两个参数传 null 是 API 设计允许的（名字就叫 orNull），
               来源标 EGO_GIFT，关键词 None，让结算走饰品口径而不是战斗口径 */
            real = unit.ChangeTakeDamage((BattleActionModel)null, (CoinModel)null, value,
                DAMAGE_SOURCE_TYPE.EGO_GIFT, BUFF_UNIQUE_KEYWORD.None, timing, 0);
        }
        catch (Exception ex)
        {
            LogOnce("dmg:" + GiftKey(gift),
                $"施加伤害异常 饰品={GiftKey(gift)} " + ex.GetType().Name + ":" + ex.Message);
            return;
        }

        _dmgHits++;
        _dmgTotal += real;
        Diag.Log(Tag, $"饰品 {GiftKey(gift)} 触发伤害 目标={targetId} 面板={value} 实际={real} 累计={_dmgHits}次/{_dmgTotal}点");
    }

    /// <summary>把一条「施加 buff」触发数据真正打出去（枷锁 93143 的层数、93144 的易伤都走这里）</summary>
    private static void ApplyGiveBuff(AcquiredEgoGift gift, Dictionary<int, BattleUnitModel> index,
        BATTLE_EVENT_TIMING timing, AbilityTriggeredData td, int targetId)
    {
        BuffTypo typo = null;
        try { typo = td._buffTypo; } catch { }
        if (typo == null)
        {
            try { td.GetBuffData(out typo); } catch { }
        }
        if (typo == null)
        {
            LogOnce("gb:typo:" + targetId, $"施加数据无 buff 定义 饰品={GiftKey(gift)} 目标={targetId}");
            return;
        }

        BUFF_UNIQUE_KEYWORD kw = BUFF_UNIQUE_KEYWORD.None;
        int stack = 0;
        int turn = 0;
        try { kw = typo._KEYWORD; } catch { }
        try { stack = typo._STACK; } catch { }
        try { turn = typo._TURN; } catch { }

        if (kw == BUFF_UNIQUE_KEYWORD.None)
        {
            LogOnce("gb:kw:" + targetId, $"施加数据 keyword 为空 饰品={GiftKey(gift)} 目标={targetId}");
            return;
        }
        if (stack <= 0) stack = 1;
        if (stack > 99) stack = 99;
        if (turn < 0) turn = 0;

        BattleUnitModel unit;
        if (!index.TryGetValue(targetId, out unit) || unit == null)
        {
            LogOnce("gb:noTarget:" + targetId,
                $"施加目标不在场 饰品={GiftKey(gift)} 目标={targetId} kw={(int)kw} 层={stack} 场景单位数={index.Count}");
            return;
        }

        int before = 0;
        try { before = unit.GetActivatedBuffStack(kw, false); } catch { }

        int a = 0, b = 0, c = 0, d = 0;
        bool ok;
        try
        {
            /* 饰品施加无施加者单位，走 NonGiver 口径，来源标 SYSTEM_ABILITY、相位沿用当前 timing */
            ok = unit.AddBuff_NonGiver(kw, stack, turn, 0,
                ABILITY_SOURCE_TYPE.SYSTEM_ABILITY, timing, (BattleActionModel)null, out a, out b, out c, out d);
        }
        catch (Exception ex)
        {
            LogOnce("gb:ex:" + GiftKey(gift),
                $"施加 buff 异常 饰品={GiftKey(gift)} kw={(int)kw} " + ex.GetType().Name + ":" + ex.Message);
            return;
        }

        int after = before;
        try { after = unit.GetActivatedBuffStack(kw, false); } catch { }

        _buffGives++;
        Diag.Log(Tag,
            $"饰品 {GiftKey(gift)} 施加 buff 目标={targetId} kw={(int)kw} 层={before}->{after} 请求={stack} 成功={ok} 累计={_buffGives}");
    }

    /// <summary>按 InstanceID 建在场单位索引（触发数据里只有 instanceID，要映射回单位对象）</summary>
    private static Dictionary<int, BattleUnitModel> BuildUnitIndex(BattleObjectManager bom)
    {
        Dictionary<int, BattleUnitModel> map = new Dictionary<int, BattleUnitModel>();
        Collect(bom, UNIT_FACTION.PLAYER, map);
        Collect(bom, UNIT_FACTION.ENEMY, map);
        return map;
    }

    private static void Collect(BattleObjectManager bom, UNIT_FACTION faction, Dictionary<int, BattleUnitModel> map)
    {
        Il2CppSystem.Collections.Generic.List<BattleUnitModel> list = null;

        /* 先要「含已消失」的，战斗结束这一刻部分单位已经从存活列表里摘掉了 */
        try { list = bom.GetAliveUnitIncludeDisappeared(true, faction); } catch { }

        if (list == null || list.Count == 0)
        {
            try { list = bom.GetAliveUnitIncludeDisappearedOrFakeDead(true, faction); } catch { }
        }
        if (list == null || list.Count == 0)
        {
            try { list = bom.GetAliveList(true, faction); } catch { }
        }
        if (list == null) return;

        int count = list.Count;
        for (int i = 0; i < count; i++)
        {
            BattleUnitModel unit = null;
            try { unit = list[i]; } catch { continue; }
            if (unit == null) continue;

            int id = 0;
            try { id = unit.InstanceID; } catch { continue; }
            if (id != 0) map[id] = unit;
        }
    }

    private static string GiftKey(AcquiredEgoGift gift)
    {
        if (gift == null) return "null";
        try
        {
            int id = gift.EgoGiftID;
            if (id != 0) return "#" + id;
        }
        catch { }
        try { return "p" + gift.Pointer.ToInt64().ToString("X"); }
        catch { return "?"; }
    }

    private static void LogOnce(string key, string message)
    {
        lock (_logged)
        {
            if (_logged.Count > 500) return;
            if (!_logged.Add(key)) return;
        }
        Diag.Log(Tag, message);
    }

    /// <summary>战斗结束清场时同步清空去重表</summary>
    internal static void ClearBattle()
    {
        lock (_logged) { _logged.Clear(); }
    }
}