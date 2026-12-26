using System;
using System.Collections.Generic;

namespace MirrorBoost;

/// <summary>
/// 能力补造：把原生 manager「按数据表造能力」时漏掉的 EGOGiftAbility 手工补进饰品的 acquire 列表。
///
/// 背景（9314「请遵从管制」）：
/// 静态数据 GetEgoGiftAbilityIDList(level) 明确给出 6 个能力 98270 / 9314 / 93141 / 93142 / 93143 / 93144，
/// 但原生 EgoGiftManager 实际只造出 98270 / 9314 / 93141 / 93143 —— 93142「鞣制罪犯」与
/// 93144「管制员登场」零记录。二者在 Assembly-CSharp.dll 里都是独立顶层类且存在，
/// 唯一合理的解释是私服数据表（能力名表 / 资源表）里缺这两条，原生造库时静默跳过。
///
/// 对策：不碰原生造库逻辑，只在该 AcquiredEgoGift 的 _abilityList 上把缺的能力实例补进去。
/// 补进去之后：
/// 1）原生派发（AcquiredEgoGift.OnStageStart / OnEndBattle …）遍历 _abilityList 时会自动带上它们；
/// 2）BoostTriggerPump 也遍历同一个 GetEgoGiftAbilityList()，所以触发队列的伤害 / buff 照样被泵掉。
/// 两个相位方法都不依赖 OnAddUnitModel，因此不需要再挂到任何单位身上。
/// </summary>
internal static class BoostGiftAbilityRepair
{
    private const string Tag = "gift.repair";

    /// <summary>需要手工补造的饰品：饰品 ID → 缺失的能力 ID 列表</summary>
    private static readonly Dictionary<int, int[]> Wanted = new Dictionary<int, int[]>
    {
        { 9314, new int[] { 93142, 93144 } },
    };

    private static readonly object Gate = new object();

    /// <summary>只报一次的日志去重（战斗结束清空）</summary>
    private static readonly HashSet<string> _logged = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// 补造出来的能力必须由 C# 侧持有强引用：_abilityList 里只存 il2cpp 指针，
    /// 托管包装对象一旦被 GC 回收，后续派发取到的就是野指针。
    /// </summary>
    private static readonly List<EGOGiftAbility> _keepAlive = new List<EGOGiftAbility>();

    private static int _made;

    /// <summary>补造总数（诊断用）</summary>
    internal static int MadeCount { get { return _made; } }

    /// <summary>
    /// 扫描 manager 已激活的饰品，把缺失的能力补上。幂等：已存在的能力不会重复造。
    /// </summary>
    internal static void Ensure(EgoGiftManager mgr, string timing)
    {
        if (mgr == null) return;

        Il2CppSystem.Collections.Generic.List<AcquiredEgoGift> gifts = null;
        string src = "none";
        try { gifts = mgr.GetAllActivatedEGOGifts(); src = "activated"; }
        catch (Exception ex) { LogOnce("gifts", "取已激活饰品异常 " + ex.GetType().Name + ":" + ex.Message); }
        if (gifts == null || gifts.Count == 0)
        {
            src = "raw";
            try { gifts = mgr._egoGiftList; } catch (Exception ex2) { LogOnce("rawgifts", "取 _egoGiftList 异常 " + ex2.GetType().Name + ":" + ex2.Message); }
        }
        if (gifts == null || gifts.Count == 0)
        {
            LogOnce("empty:" + timing, $"补造扫描 时机={timing} 无已激活饰品（来源={src}）");
            return;
        }
        LogOnce("scan:" + timing, $"补造扫描 时机={timing} 来源={src} 饰品数={gifts.Count} 目标键={string.Join(",", WantedKeys())}");

        int count = gifts.Count;
        for (int i = 0; i < count; i++)
        {
            AcquiredEgoGift gift = null;
            try { gift = gifts[i]; } catch { continue; }
            if (gift == null) continue;

            int gid = -1;
            try { gid = gift.EgoGiftID; } catch (Exception ex) { LogOnce("gid:" + i, "读饰品 ID 异常 " + ex.GetType().Name + ":" + ex.Message); }
            if (gid <= 0) { LogOnce("badid:" + i, "饰品位 " + i + " 饰品 ID 无效(" + gid + ")，跳过"); continue; }

            int[] wants;
            if (!Wanted.TryGetValue(gid, out wants) || wants == null || wants.Length == 0) continue;

            try { Fix(gift, gid, wants, timing); }
            catch (Exception ex) { LogOnce("fix:" + gid, $"# {gid} 补造异常 " + ex.GetType().Name + ":" + ex.Message); }
        }
    }

    /// <summary>Wanted 的键（诊断用）</summary>
    private static string[] WantedKeys()
    {
        string[] keys = new string[Wanted.Count];
        int i = 0;
        foreach (KeyValuePair<int, int[]> kv in Wanted) { keys[i++] = kv.Key.ToString(); }
        return keys;
    }

    /// <summary>对单个饰品补齐缺失能力</summary>
    private static void Fix(AcquiredEgoGift gift, int gid, int[] wants, string timing)
    {
        LogOnce("enter:" + gid, $"# {gid} 进入补造流程 时机={timing} 待补={wants.Length}");
        Il2CppSystem.Collections.Generic.List<EGOGiftAbility> list = null;
        try { list = gift.GetEgoGiftAbilityList(); } catch (Exception ex) { LogOnce("getlist:" + gid, $"# {gid} 取能力列表异常 " + ex.GetType().Name + ":" + ex.Message); }
        if (list == null) { try { list = gift._abilityList; } catch (Exception ex2) { LogOnce("getraw:" + gid, $"# {gid} 取 _abilityList 异常 " + ex2.GetType().Name + ":" + ex2.Message); } }
        if (list == null)
        {
            LogOnce("nolist:" + gid, $"# {gid} 饰品能力列表为空，无法补造");
            return;
        }

        /* 1) 现有能力：记下已存在的 ID，并抓一个现成能力当参数模板
              （属性类型 / 本地化 ID / 层数都跟同饰品的其它能力保持一致，避免显示与层数错位） */
        HashSet<int> have = new HashSet<int>();
        bool hasTemplate = false;
        ATTRIBUTE_TYPE attr = default(ATTRIBUTE_TYPE);
        int localizeID = 0;
        int stack = 0;

        int before = 0;
        try { before = list.Count; } catch { }
        for (int i = 0; i < before; i++)
        {
            EGOGiftAbility a = null;
            try { a = list[i]; } catch { continue; }
            if (a == null) continue;

            int aid = 0;
            try { aid = a.GetEgoGiftAbilityID(); } catch { }
            if (aid > 0) have.Add(aid);

            if (!hasTemplate)
            {
                try
                {
                    attr = a.GetAttributeType();
                    localizeID = a.GetLocalizeID();
                    stack = a.GetEgoGiftStack();
                    hasTemplate = true;
                }
                catch { }
            }
        }
        if (!hasTemplate)
        {
            try { stack = gift.Stack; } catch { }
        }

        /* 2) 逐个补造 */
        int added = 0;
        for (int w = 0; w < wants.Length; w++)
        {
            int want = wants[w];
            if (have.Contains(want)) continue;

            EGOGiftAbility made = null;
            try { made = Create(gid, want, attr, localizeID, stack); }
            catch (Exception ex)
            {
                LogOnce("new:" + gid + ":" + want,
                    $"# {gid} 造能力 {want} 失败 " + ex.GetType().Name + ":" + ex.Message);
                continue;
            }
            if (made == null) continue;

            bool ok = false;
            try
            {
                list.Add(made);
                ok = true;
            }
            catch (Exception ex)
            {
                LogOnce("add:" + gid + ":" + want,
                    $"# {gid} 能力 {want} 加入列表失败 " + ex.GetType().Name + ":" + ex.Message);
            }

            if (ok)
            {
                lock (Gate) { _keepAlive.Add(made); }
                _made++;
                added++;
            }
        }

        /* 3) 列表若不是原生内存里的同一个对象，Add 只会落在副本上 —— 读回指针再写一次 */
        if (added > 0)
        {
            int after = 0;
            try { after = gift.GetEgoGiftAbilityList().Count; } catch { }
            if (after <= before)
            {
                try
                {
                    gift._abilityList = list;
                    LogOnce("writeback:" + gid, $"# {gid} 能力列表为副本，已回写（补 {added} 个）");
                }
                catch (Exception ex)
                {
                    LogOnce("writebackfail:" + gid,
                        $"# {gid} 能力列表回写失败 " + ex.GetType().Name + ":" + ex.Message);
                }
            }
        }

        if (added > 0)
            Diag.Log(Tag, $"能力补造 #{gid} 时机={timing} 新增={added} 现有={Dump(list)}");
        else
            Diag.Log(Tag, $"能力补造 #{gid} 时机={timing} 新增=0 待补已在列表中 现有={Dump(list)}");
    }

    /// <summary>按能力 ID 造实例：只有 93142 / 93144 需要（数据表里没有的条目）</summary>
    private static EGOGiftAbility Create(int gid, int aid, ATTRIBUTE_TYPE attr, int localizeID, int stack)
    {
        string name = "EGOGiftAbility_" + aid;
        EGOGiftAbility made = null;

        switch (aid)
        {
            case 93142:
                made = new EGOGiftAbility_93142(name, gid, aid, attr, localizeID);
                break;
            case 93144:
                made = new EGOGiftAbility_93144(name, gid, aid, attr, localizeID);
                break;
            default:
                LogOnce("skip:" + gid + ":" + aid, $"# {gid} 能力 {aid} 没有补造规则，跳过");
                return null;
        }

        if (made == null) return null;
        try { made.SetEgoGiftStack(stack); } catch { }
        return made;
    }

    private static string Dump(Il2CppSystem.Collections.Generic.List<EGOGiftAbility> list)
    {
        if (list == null) return "null";
        System.Text.StringBuilder sb = new System.Text.StringBuilder("[");
        int n = 0;
        try { n = list.Count; } catch { n = 0; }
        for (int i = 0; i < n; i++)
        {
            int aid = 0;
            try { aid = list[i].GetEgoGiftAbilityID(); } catch { }
            if (i > 0) sb.Append(',');
            sb.Append(aid);
        }
        sb.Append(']');
        return sb.ToString();
    }

    private static void LogOnce(string key, string message)
    {
        lock (Gate)
        {
            if (_logged.Count > 300) return;
            if (!_logged.Add(key)) return;
        }
        Diag.Log(Tag, message);
    }

    /// <summary>战斗结束：只清日志去重与强引用（能力随 manager 一起释放，下一场会重新补）</summary>
    internal static void ClearBattle()
    {
        lock (Gate)
        {
            _logged.Clear();
            _keepAlive.Clear();
        }
    }
}