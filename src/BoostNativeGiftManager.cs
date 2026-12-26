using System;
using System.Collections.Generic;
using System.Text;

namespace MirrorBoost;

/// <summary>
/// 自建「原生」EgoGiftManager 通道（连战用）。
///
/// 之前那条路是自己 Activator 造 EGOGiftAbility 再 ApplyFakeDungeonAbility 硬挂，
/// 能力实例不是游戏自己的 manager 造的，内部状态与原生流程对不上，大量饰品静默失效。
/// 现在改成：把勾选的饰品做成 List&lt;DungeonMapEgoGift&gt;，直接交给游戏自己的 EgoGiftManager 托管
/// （new EgoGiftManager(list)），由它来造能力、维护已获得列表；
/// 单位入场走 OnAddUnitModel_Before / OnAddUnitModel，能力就落在单位的饰品能力表里；
/// 之后按原生生命周期（战斗开始 / 波次 / 关卡 / 回合）逐条派发 GetActivted 饰品自己的相位回调。
/// </summary>
internal static class BoostNativeGiftManager
{
    private const string Tag = "gift.native";

    /// <summary>原生侧只认 0/1/2 三档</summary>
    private const int MaxNativeLevel = 2;

    /// <summary>每件饰品只给 1 层</summary>
    private const int StackPerGift = 1;

    /// <summary>相位派发日志上限，避免每回合刷屏</summary>
    private const int DispatchLogLimit = 40;

    private static readonly object Gate = new object();

    private static EgoGiftManager _allyMgr;

    /// <summary>触发队列消费泵（BoostTriggerPump）要拿同一份 manager</summary>
    internal static EgoGiftManager AllyManagerForPump
    {
        get { return _allyMgr; }
    }

    /// <summary>把相位取值规则暴露给泵，两边必须用同一个 timing 才能取到队列</summary>
    internal static BATTLE_EVENT_TIMING NormalizeForPump(BATTLE_EVENT_TIMING timing, BATTLE_EVENT_TIMING fallback)
    {
        return Normalize(timing, fallback);
    }

    /// <summary>与 F5 原生弹窗共用的同一份 List&lt;DungeonMapEgoGift&gt;</summary>
    private static Il2CppSystem.Collections.Generic.List<DungeonMapEgoGift> _giftList;
    private static string _listSig = "";
    private static string _builtSig = "";

    /// <summary>
    /// 已接入过的单位：键 = InstanceID + 原生指针（全 64 位，不做 int 截断），每场战斗清空。
    /// 早先用 unchecked((int)Pointer) 兜底，指针被截断后会与其它单位撞键，换波/换人后新单位被误判成「已接入」。
    /// </summary>
    private static readonly Dictionary<string, AttachedUnit> _attachedUnits =
        new Dictionary<string, AttachedUnit>(StringComparer.Ordinal);

    /// <summary>去重表里保留的最小信息：只用于事后存活校验，避免长期持有 il2cpp 代理</summary>
    private sealed class AttachedUnit
    {
        internal BattleUnitModel Unit;
        internal long Ptr;
    }

    /// <summary>只报一次的诊断（key 自带相位 / 饰品标识 / 单位键）</summary>
    private static readonly HashSet<string> _failLogged = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>本场是否探测过「游戏自带 manager」；null = 还没探</summary>
    private static bool? _gameMgrPresent;

    private static bool _building;
    private static int _builds;
    private static int _attaches;
    private static int _dispatchLogs;

    /// <summary>上一次批量接入拿到的我方候选单位数（含待命 / 援护位）</summary>
    private static int _lastCandidates;

    /// <summary>累计剔除的去重表失效条目数</summary>
    private static int _pruned;

    /// <summary>「配置改了但本场不重建」只提示一次</summary>
    private static bool _deferLogged;

    /* ---------------- 能力挂载诊断（只读自证，不参与任何挂载逻辑） ---------------- */

    /// <summary>#9273 需要单独核对的能力实现类名</summary>
    private static readonly string[] Diag9273Classes = new string[]
    {
        "EGOGiftAbility_9273", "EGOGiftAbility_92731", "EGOGiftAbility_92732",
        "EGOGiftAbility_92733", "EGOGiftAbility_92734", "EGOGiftAbility_9273SojiRyoshuBase"
    };

    /// <summary>单件饰品的能力挂载诊断结果（按饰品 ID 归并，取最近一次观察到的快照）</summary>
    private sealed class GiftAbilDiag
    {
        internal int GiftId;
        internal int Count;
        internal int Seen;
        internal readonly List<string> Classes = new List<string>();
        internal string UnitName = "";
        internal string UnitKey = "";
        internal string Timing = "";
        internal string Hits = "";
    }

    private static readonly Dictionary<int, GiftAbilDiag> _giftAbilDiag =
        new Dictionary<int, GiftAbilDiag>();

    /// <summary>本场观察过能力清单的单位次数</summary>
    private static int _giftAbilDiagUnits;

    /// <summary>本场已打过诊断日志的饰品 ID（同一件饰品只打一条，避免每接一个单位刷一遍）</summary>
    private static readonly HashSet<int> _giftAbilLogged = new HashSet<int>();

    /// <summary>各相位最近一次生效 / 跳过计数</summary>
    private sealed class PhaseStat
    {
        internal int Calls;
        internal int Ok;
        internal int Skip;
    }

    private static readonly Dictionary<string, PhaseStat> _phaseStats =
        new Dictionary<string, PhaseStat>(StringComparer.Ordinal);

    internal static bool Built { get { return _allyMgr != null; } }
    internal static int BuildCount { get { return _builds; } }
    internal static int AttachCount { get { return _attaches; } }

    internal static int AttachedCount
    {
        get { lock (Gate) { return _attachedUnits.Count; } }
    }

    internal static int GiftCount
    {
        get
        {
            try { return _giftList != null ? _giftList.Count : 0; }
            catch { return 0; }
        }
    }

    /// <summary>一句话状态，给自检日志 / 配置台用</summary>
    internal static string Status()
    {
        var sb = new StringBuilder();
        sb.Append("原生manager=").Append(Built ? "已建" : "未建");
        sb.Append(" 饰品数=").Append(GiftCount);
        sb.Append(" 建库次数=").Append(_builds);
        sb.Append(" 接入单位=").Append(_attaches);
        sb.Append(" 去重表=").Append(AttachedCount);
        sb.Append(" 在场候选=").Append(_lastCandidates);
        sb.Append(" 剔除失效=").Append(_pruned);
        sb.Append(" 游戏自带manager=").Append(_gameMgrPresent == null ? "未探测" : (_gameMgrPresent == true ? "有" : "无"));
        sb.Append(" 配置待生效=").Append(_allyMgr != null && _builtSig != _listSig ? "是" : "否");
        sb.Append(" 相位[").Append(PhaseSummary()).Append(']');
        return sb.ToString();
    }

    /// <summary>结构化状态（WebServer /api/state 与 /api/giftnative 用）</summary>
    internal static string StatusJson()
    {
        var sb = new StringBuilder();
        sb.Append("{\"built\":").Append(Built ? 1 : 0);
        sb.Append(",\"builds\":").Append(_builds);
        sb.Append(",\"gifts\":").Append(GiftCount);
        sb.Append(",\"attached\":").Append(AttachedCount);
        sb.Append(",\"attachTotal\":").Append(_attaches);
        sb.Append(",\"candidates\":").Append(_lastCandidates);
        sb.Append(",\"pruned\":").Append(_pruned);
        sb.Append(",\"gameMgr\":").Append(_gameMgrPresent == null ? -1 : (_gameMgrPresent == true ? 1 : 0));
        sb.Append(",\"pendingConfig\":").Append(_allyMgr != null && _builtSig != _listSig ? 1 : 0);
        sb.Append(",\"listSig\":\"").Append(_listSig).Append('"');
        sb.Append(",\"phases\":{");
        string[] keys = PhaseKeys;
        bool first = true;
        for (int i = 0; i < keys.Length; i++)
        {
            PhaseStat st = StatOf(keys[i]);
            if (!first) sb.Append(',');
            first = false;
            sb.Append('"').Append(keys[i]).Append("\":{\"calls\":").Append(st.Calls)
              .Append(",\"ok\":").Append(st.Ok)
              .Append(",\"skip\":").Append(st.Skip).Append('}');
        }
        sb.Append("}}");
        return sb.ToString();
    }

    /* ---------------- 饰品列表（与 F5 弹窗共用） ---------------- */

    /// <summary>
    /// 按当前配置生成 / 复用 List&lt;DungeonMapEgoGift&gt;。
    /// 原生弹窗（GiftNativePopup）与本通道必须用同一份列表，否则「弹窗里看到的」和「实际生效的」会不一致。
    /// </summary>
    internal static Il2CppSystem.Collections.Generic.List<DungeonMapEgoGift> SharedGiftList()
    {
        lock (Gate)
        {
            List<KeyValuePair<int, int>> wants;
            try { wants = BoostConfig.GiftLevelSnapshot(); }
            catch (Exception ex)
            {
                Diag.Log(Tag, "读勾选异常 " + ex.GetType().Name + ":" + ex.Message);
                return _giftList;
            }
            if (wants == null || wants.Count == 0)
            {
                _giftList = null;
                _listSig = "";
                return null;
            }

            string sig = SignatureOf(wants);
            if (_giftList != null && sig == _listSig) return _giftList;

            var list = new Il2CppSystem.Collections.Generic.List<DungeonMapEgoGift>();
            var seen = new HashSet<int>();
            for (int i = 0; i < wants.Count; i++)
            {
                int id = wants[i].Key;
                int lv = wants[i].Value;
                if (id <= 0) continue;
                if (!seen.Add(id)) continue;
                if (lv < 0) lv = 0;
                if (lv > MaxNativeLevel) lv = MaxNativeLevel;
                try
                {
                    list.Add(new DungeonMapEgoGift(id, lv, StackPerGift));
                }
                catch (Exception ex)
                {
                    if (_failLogged.Add("gift:" + id))
                        Diag.Log(Tag, $"#{id} 造 DungeonMapEgoGift 失败 {ex.GetType().Name}:{ex.Message}");
                }
            }

            _giftList = list;
            _listSig = sig;
            Diag.Log(Tag, $"共用饰品列表已刷新 条数={list.Count} 签名={sig}");
            return list;
        }
    }

    private static string SignatureOf(List<KeyValuePair<int, int>> wants)
    {
        var keys = new List<string>(wants.Count);
        for (int i = 0; i < wants.Count; i++)
        {
            int id = wants[i].Key;
            if (id <= 0) continue;
            int lv = wants[i].Value;
            if (lv < 0) lv = 0;
            if (lv > MaxNativeLevel) lv = MaxNativeLevel;
            keys.Add(id + ":" + lv);
        }
        keys.Sort(StringComparer.Ordinal);
        var sb = new StringBuilder();
        for (int i = 0; i < keys.Count; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(keys[i]);
        }
        return sb.ToString();
    }

    /* ---------------- 管理器 ---------------- */

    /// <summary>
    /// 确保本场战斗的原生 manager 存在。
    ///
    /// 铁律：战斗中途绝不重建 manager。重建会让所有饰品重复造能力，表现就是 buff 叠层翻倍；
    /// 而且旧能力已经落在单位的 DungeonAbilityDetail 上，换 manager 并不会把旧能力摘掉。
    /// 所以配置签名变化时只刷新共用列表（F5 弹窗立即看到新内容），manager 延迟到下一场
    /// （ClearBattle 之后）再按新配置重建，中途只提示一次「下场生效」。
    /// </summary>
    internal static EgoGiftManager EnsureBuilt()
    {
        lock (Gate)
        {
            if (_building) return _allyMgr;

            /* 先刷新共用列表签名：F5 弹窗与本通道共用同一份列表，改配置要立刻反映到弹窗里 */
            var list = SharedGiftList();

            if (_allyMgr != null)
            {
                if (_builtSig != _listSig && !_deferLogged)
                {
                    _deferLogged = true;
                    Diag.Log(Tag, "配置已变更，本场沿用旧 manager，下场生效（中途重建会重复造能力、buff 叠层翻倍）");
                }
                return _allyMgr;
            }

            if (list == null || list.Count == 0) return null;

            if (_gameMgrPresent == null)
            {
                bool present = false;
                try { present = BoostGift.FindManager() != null; } catch { }
                _gameMgrPresent = present;
                if (present)
                    Diag.Log(Tag, "探测到游戏自带 EgoGiftManager（迷宫流程），本通道不自建，避免重复造能力");
            }
            if (_gameMgrPresent == true) return null;

            _building = true;
            try
            {
                EgoGiftManager mgr = null;
                try { mgr = new EgoGiftManager(list); }
                catch (Exception ex)
                {
                    if (_failLogged.Add("build"))
                        Diag.Log(Tag, "构造原生 EgoGiftManager 失败 " + ex.GetType().Name + ":" + ex.Message);
                }
                if (mgr == null) return null;

                _allyMgr = mgr;
                _builtSig = _listSig;
                _builds++;
                _deferLogged = false;
                lock (Gate)
                {
                    _attachedUnits.Clear();
                }
                Diag.Log(Tag, $"原生 EgoGiftManager 已建立（第 {_builds} 次）饰品={list.Count} 已获得={CountAcquired(mgr)}");
                return mgr;
            }
            finally
            {
                _building = false;
            }
        }
    }

    private static int CountAcquired(EgoGiftManager mgr)
    {
        if (mgr == null) return -1;
        try
        {
            var l = mgr.GetAcquiredEgoGiftList();
            return l != null ? l.Count : -1;
        }
        catch { return -1; }
    }

    /* ---------------- 单位接入 ---------------- */

    /// <summary>
    /// 把当前我方全部单位接到原生 manager 上（含替补待命单位与援护单位）。
    /// GetModelList 的第二个参数是 includeAssstance，只有传 true 才会带出援护/待命位；
    /// 另外再并一遍 GetAssistantList，保证换人上场后立刻带饰品。
    /// </summary>
    internal static int ApplyToAll(BattleObjectManager bom, string timing)
    {
        if (bom == null) return 0;
        if (EnsureBuilt() == null) return 0;

        var units = new List<BattleUnitModel>(8);
        var seen = new HashSet<string>(StringComparer.Ordinal);

        /* 优先级 1：我方单位（含援护/待命位） */
        try { Collect(bom.GetModelList(UNIT_FACTION.PLAYER, true), units, seen); }
        catch (Exception ex) { LogOnce("collect.model", "取我方单位异常 " + ex.GetType().Name + ":" + ex.Message); }

        /* 优先级 2：援护名单（部分流程只在这里） */
        try { Collect(bom.GetAssistantList(UNIT_FACTION.PLAYER), units, seen); }
        catch (Exception ex) { LogOnce("collect.assist", "取援护名单异常 " + ex.GetType().Name + ":" + ex.Message); }

        /* 优先级 3：存活名单兜底（不含援护） */
        if (units.Count == 0)
        {
            try { Collect(bom.GetAliveList(true, UNIT_FACTION.PLAYER), units, seen); }
            catch (Exception ex) { LogOnce("collect.alive", "取存活名单异常 " + ex.GetType().Name + ":" + ex.Message); }
        }

        /* 优先级 4：全量名单兜底，再按阵营过滤（连战换人后偶尔上面几条都返空） */
        if (units.Count == 0)
        {
            try
            {
                var all = bom.GetModelList();
                if (all != null)
                {
                    var mine = new List<BattleUnitModel>(all.Count);
                    for (int i = 0; i < all.Count; i++)
                    {
                        BattleUnitModel u = null;
                        try { u = all[i]; } catch { }
                        if (u == null) continue;
                        if (IsPlayerSide(u)) mine.Add(u);
                    }
                    Collect(mine, units, seen);
                }
            }
            catch (Exception ex) { LogOnce("collect.all", "取全量名单异常 " + ex.GetType().Name + ":" + ex.Message); }
        }

        /* 优先级 5：敌方单位（gift.foe.attach，默认开）。
           原生 EgoGiftManager 是「对每一个入场单位都调 OnAddUnitModel」，饰品里「给敌方施加 / 监听敌方」的
           那部分能力必须由敌方单位自己接过线才会被造出来；只接我方时这类效果整块缺失，
           在实战里的表现就是「饰品配好了，但给对面的效果不出现」。 */
        if (BoostConfig.GiftFoeAttach)
        {
            try { Collect(bom.GetModelList(UNIT_FACTION.ENEMY, true), units, seen); }
            catch (Exception ex) { LogOnce("collect.foe.model", "取敌方单位异常 " + ex.GetType().Name + ":" + ex.Message); }
            try { Collect(bom.GetAliveList(true, UNIT_FACTION.ENEMY), units, seen); }
            catch (Exception ex) { LogOnce("collect.foe.alive", "取敌方存活名单异常 " + ex.GetType().Name + ":" + ex.Message); }
        }

        _lastCandidates = units.Count;
        PruneAttached(units);

        int ok = 0;
        for (int i = 0; i < units.Count; i++)
        {
            if (AttachTo(units[i], timing)) ok++;
        }
        return ok;
    }

    /// <summary>把一批单位并入候选列表（按 InstanceID+指针 去重，跳过空与已死亡）</summary>
    private static void Collect(Il2CppSystem.Collections.Generic.List<BattleUnitModel> src,
        List<BattleUnitModel> dst, HashSet<string> seen)
    {
        if (src == null) return;
        int n = 0;
        try { n = src.Count; } catch { return; }
        for (int i = 0; i < n; i++)
        {
            BattleUnitModel u = null;
            try { u = src[i]; } catch { }
            AddOne(u, dst, seen);
        }
    }

    /// <summary>同上，接收托管 List（全量名单兜底时先自己筛过阵营）</summary>
    private static void Collect(List<BattleUnitModel> src, List<BattleUnitModel> dst, HashSet<string> seen)
    {
        if (src == null) return;
        for (int i = 0; i < src.Count; i++) AddOne(src[i], dst, seen);
    }

    private static void AddOne(BattleUnitModel u, List<BattleUnitModel> dst, HashSet<string> seen)
    {
        if (u == null) return;
        if (IsDeadUnit(u)) return;              /* 已死亡单位不再接入，避免往尸体上造能力 */
        string key = UnitKey(u);
        if (key.Length > 0 && !seen.Add(key)) return;
        dst.Add(u);
    }

    /// <summary>
    /// 批量接入前的存活校验：
    /// 去重表里「本批候选里没有」且「确认已死亡 / 指针失效」的条目剔除，
    /// 只在本次没出现、但仍然活着的单位（退场 / 待命）保留，避免它们重新上场后被重复造能力。
    /// </summary>
    private static void PruneAttached(List<BattleUnitModel> present)
    {
        int total;
        lock (Gate) { total = _attachedUnits.Count; }
        if (total == 0) return;

        var live = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < present.Count; i++)
        {
            string k = UnitKey(present[i]);
            if (k.Length > 0) live.Add(k);
        }

        List<string> dead = null;
        lock (Gate)
        {
            foreach (KeyValuePair<string, AttachedUnit> kv in _attachedUnits)
            {
                if (live.Contains(kv.Key)) continue;
                AttachedUnit au = kv.Value;
                bool gone = false;
                if (au == null || au.Unit == null) gone = true;
                else
                {
                    try { gone = au.Unit.IsDead(); }
                    catch { gone = true; }             /* 原生对象已销毁，代理访问会抛 */
                }
                if (!gone) continue;
                if (dead == null) dead = new List<string>(2);
                dead.Add(kv.Key);
            }
            if (dead != null)
            {
                for (int i = 0; i < dead.Count; i++) _attachedUnits.Remove(dead[i]);
                _pruned += dead.Count;
            }
        }

        if (dead != null && dead.Count > 0)
            LogOnce("prune:" + dead.Count, $"去重表剔除失效条目 {dead.Count} 个（累计 {_pruned}），剩余 {AttachedCount}");
    }

    /// <summary>
    /// 把某个我方单位接到 manager 上。每个单位只接一次（InstanceID+指针去重），
    /// 重复接会让 OnAddUnitModel 反复造能力，buff 会叠。
    /// </summary>
    internal static bool AttachTo(BattleUnitModel unit, string timing)
    {
        if (unit == null) return false;
        bool isMine = IsPlayerSide(unit);
        /* 敌方单位在 gift.foe.attach=0 时不接线，行为与旧版一致 */
        if (!isMine && !BoostConfig.GiftFoeAttach) return false;
        if (IsDeadUnit(unit)) return false;

        EgoGiftManager mgr = EnsureBuilt();
        if (mgr == null) return false;

        string key = UnitKey(unit);
        if (key.Length == 0) return false;

        lock (Gate)
        {
            if (_attachedUnits.ContainsKey(key)) return true;
        }

        int before = CountActive(unit);
        bool okBefore = false;
        bool okMain = false;

        try { mgr.OnAddUnitModel_Before(unit); okBefore = true; }
        catch (Exception ex)
        {
            LogOnce("attach.before", "OnAddUnitModel_Before 异常 " + ex.GetType().Name + ":" + ex.Message);
        }
        try { mgr.OnAddUnitModel(unit); okMain = true; }
        catch (Exception ex)
        {
            LogOnce("attach.main", "OnAddUnitModel 异常 " + ex.GetType().Name + ":" + ex.Message);
        }

        if (!okBefore && !okMain) return false;

        lock (Gate)
        {
            var au = new AttachedUnit();
            au.Unit = unit;
            try { au.Ptr = unit.Pointer.ToInt64(); } catch { au.Ptr = 0; }
            _attachedUnits[key] = au;
            _attaches++;
        }

        int after = CountActive(unit);
        Diag.Log(Tag, $"单位 key={key}「{BoostUtil.NameOf(unit)}」({(isMine ? "我方" : "敌方")}) 已接入原生 manager 饰品能力数={before}->{after} 时机={timing}");

        if (before >= 0 && after >= 0 && after <= before && _failLogged.Add("attach.nochange:" + key))
            Diag.Log(Tag, $"key={key} 接入后饰品能力数没变（{before}->{after}），留意该单位是否已自带饰品或未加入 BattleObjectManager");

        /* 只读自证：原生 manager 挂完之后，把「实际挂上了哪些能力类」按饰品 ID 去重打出来 */
        DiagGiftAbilities(unit, timing);

        return true;
    }

    /// <summary>
    /// 只读诊断：读单位当前的饰品能力表，按饰品 ID 归并后每件饰品本场只打一条日志
    /// （能力数 + 实际挂上的能力类名清单），并单独核对 #9273 的六个实现类是否命中。
    /// 只读不写：不构造能力、不派发相位、不改挂载时机与效果逻辑。
    /// </summary>
    private static void DiagGiftAbilities(BattleUnitModel unit, string timing)
    {
        if (unit == null) return;

        Il2CppSystem.Collections.Generic.List<DungeonAbility> all;
        try { all = unit.GetAllActiveEgoGiftAbilites(); }
        catch (Exception ex)
        {
            LogOnce("diag.list", "能力清单读取异常 " + ex.GetType().Name + ":" + ex.Message);
            return;
        }
        if (all == null) return;

        int total = 0;
        try { total = all.Count; } catch { total = 0; }

        var map = new Dictionary<int, List<string>>();
        var order = new List<int>();
        for (int i = 0; i < total; i++)
        {
            DungeonAbility ab = null;
            try { ab = all[i]; } catch { }
            if (ab == null) continue;

            string cls = RealClassName(ab);

            int gid = GiftIdOf(ab, cls);
            List<string> names;
            if (!map.TryGetValue(gid, out names))
            {
                names = new List<string>(4);
                map[gid] = names;
                order.Add(gid);
            }
            if (!names.Contains(cls)) names.Add(cls);
        }
        if (order.Count == 0) return;

        string uname = "";
        try { uname = BoostUtil.NameOf(unit); } catch { uname = ""; }
        string ukey = UnitKey(unit);

        lock (Gate)
        {
            _giftAbilDiagUnits++;
            for (int i = 0; i < order.Count; i++)
            {
                int gid = order[i];
                List<string> names = map[gid];

                GiftAbilDiag d;
                if (!_giftAbilDiag.TryGetValue(gid, out d) || d == null)
                {
                    d = new GiftAbilDiag();
                    d.GiftId = gid;
                    _giftAbilDiag[gid] = d;
                }
                d.Seen++;
                d.Count = names.Count;
                d.Classes.Clear();
                d.Classes.AddRange(names);
                d.UnitName = uname;
                d.UnitKey = ukey;
                d.Timing = timing;
                if (gid == 9273) d.Hits = HitsOf(names);

                if (!_giftAbilLogged.Add(gid)) continue;

                string line = "gift.abil 饰品=" + gid + " 能力类数=" + names.Count +
                              " 单位能力总条数=" + total +
                              " 类=" + string.Join(",", names.ToArray()) +
                              " 单位「" + uname + "」时机=" + timing;
                Diag.Log(Tag, line);

                if (gid == 9273)
                    Diag.Log(Tag, "gift.abil 9273 命中核对 " + d.Hits);
            }

            /* 反向核对：配置里勾了、但这张能力表里一条都没有的饰品，也要留痕（这就是「勾了没挂上」的直接证据） */
            List<KeyValuePair<int, int>> wants = null;
            try { wants = BoostConfig.GiftLevelSnapshot(); } catch { wants = null; }
            if (wants != null)
            {
                for (int i = 0; i < wants.Count; i++)
                {
                    int gid = wants[i].Key;
                    if (gid <= 0 || map.ContainsKey(gid)) continue;
                    if (!_giftAbilLogged.Add(gid)) continue;

                    GiftAbilDiag d;
                    if (!_giftAbilDiag.TryGetValue(gid, out d) || d == null)
                    {
                        d = new GiftAbilDiag();
                        d.GiftId = gid;
                        _giftAbilDiag[gid] = d;
                    }
                    d.Count = 0;
                    d.Classes.Clear();
                    d.UnitName = uname;
                    d.UnitKey = ukey;
                    d.Timing = timing;
                    if (gid == 9273) d.Hits = HitsOf(d.Classes);

                    Diag.Log(Tag, "gift.abil 饰品=" + gid + " 能力数=0 类=(该单位未挂上任何能力类)" +
                                  " 单位「" + uname + "」时机=" + timing);
                    if (gid == 9273)
                        Diag.Log(Tag, "gift.abil 9273 命中核对 " + d.Hits);
                }
            }
        }
    }

    /// <summary>
    /// 取能力的「真实 IL2CPP 类名」。
    /// 不能只用 GetType().Name：interop 只为能映射的类生成托管类型，映射不到的实例会退成声明的
    /// 托管基类（于是所有饰品能力都显示成 DungeonAbility，看起来「能力数=1」而实际挂了多条、
    /// 也无法判断游戏到底造的是具体实现类还是基类空壳）。这里直接问 il2cpp 运行时拿类名。
    /// </summary>
    private static string RealClassName(DungeonAbility ab)
    {
        try
        {
            IntPtr klass = ab.ObjectClass;
            if (klass != IntPtr.Zero)
            {
                string n = Il2CppInterop.Runtime.IL2CPP.il2cpp_class_get_name_(klass);
                if (!string.IsNullOrEmpty(n)) return n;
            }
        }
        catch { }
        try { return ab.GetType().Name; } catch { return "?"; }
    }

    /// <summary>能力 → 饰品 ID：先问原生 GetEgoGiftID，取不到再从类名 EGOGiftAbility_xxx 抠前缀数字</summary>
    private static int GiftIdOf(DungeonAbility ab, string cls)
    {
        if (ab != null)
        {
            try
            {
                EGOGiftAbility g = ab.TryCast<EGOGiftAbility>();
                if (g != null)
                {
                    int id = 0;
                    try { id = g.GetEgoGiftID(); } catch { id = 0; }
                    if (id > 0) return id;
                }
            }
            catch { }
        }

        const string prefix = "EGOGiftAbility_";
        if (!string.IsNullOrEmpty(cls) && cls.StartsWith(prefix, StringComparison.Ordinal))
        {
            int end = prefix.Length;
            while (end < cls.Length && cls[end] >= '0' && cls[end] <= '9') end++;
            if (end > prefix.Length)
            {
                int id;
                if (int.TryParse(cls.Substring(prefix.Length, end - prefix.Length), out id) && id > 0) return id;
            }
        }
        return -1;
    }

    /// <summary>#9273 六个实现类的命中情况，形如「EGOGiftAbility_9273=有 EGOGiftAbility_92731=无 ...」</summary>
    private static string HitsOf(List<string> names)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < Diag9273Classes.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(Diag9273Classes[i]).Append('=').Append(names.Contains(Diag9273Classes[i]) ? "有" : "无");
        }
        return sb.ToString();
    }

    /// <summary>能力挂载诊断的只读快照（/api/state 的 giftAbilityDiag 字段，配置台只读查看）</summary>
    internal static string GiftAbilityDiagJson()
    {
        var sb = new StringBuilder();
        lock (Gate)
        {
            sb.Append("{\"units\":").Append(_giftAbilDiagUnits);
            sb.Append(",\"gifts\":").Append(_giftAbilDiag.Count);
            sb.Append(",\"items\":[");
            var keys = new List<int>(_giftAbilDiag.Keys);
            keys.Sort();
            for (int i = 0; i < keys.Count; i++)
            {
                GiftAbilDiag d = _giftAbilDiag[keys[i]];
                if (d == null) continue;
                if (i > 0) sb.Append(',');
                sb.Append("{\"gift\":").Append(d.GiftId);
                sb.Append(",\"count\":").Append(d.Count);
                sb.Append(",\"seen\":").Append(d.Seen);
                sb.Append(",\"classes\":[");
                for (int c = 0; c < d.Classes.Count; c++)
                {
                    if (c > 0) sb.Append(',');
                    sb.Append('"').Append(WebServer.JsonEscape(d.Classes[c])).Append('"');
                }
                sb.Append(']');
                sb.Append(",\"unit\":\"").Append(WebServer.JsonEscape(d.UnitName)).Append('"');
                sb.Append(",\"unitKey\":\"").Append(WebServer.JsonEscape(d.UnitKey)).Append('"');
                sb.Append(",\"timing\":\"").Append(WebServer.JsonEscape(d.Timing)).Append('"');
                if (d.GiftId == 9273)
                    sb.Append(",\"hits\":\"").Append(WebServer.JsonEscape(d.Hits)).Append('"');
                sb.Append('}');
            }
            sb.Append("]}");
        }
        return sb.ToString();
    }

    /// <summary>我方阵营判定：援护 / 待命位 IsFactionAlsoNotAssistance 会返回 false，退回纯阵营比较</summary>
    private static bool IsPlayerSide(BattleUnitModel unit)
    {
        if (unit == null) return false;
        try { if (unit.IsFactionAlsoNotAssistance(UNIT_FACTION.PLAYER)) return true; }
        catch { }
        try { return (int)unit.Faction == (int)UNIT_FACTION.PLAYER; }
        catch { return false; }
    }

    private static bool IsDeadUnit(BattleUnitModel unit)
    {
        if (unit == null) return true;
        try { return unit.IsDead(); }
        catch { return false; }        /* 查不了就按活着处理，别把能接的单位漏掉 */
    }

    /// <summary>去重键：InstanceID@指针全 64 位十六进制（不做 int 截断，避免撞键）</summary>
    private static string UnitKey(BattleUnitModel unit)
    {
        if (unit == null) return "";
        int id = 0;
        long ptr = 0;
        try { id = unit.InstanceID; } catch { id = 0; }
        try { ptr = unit.Pointer.ToInt64(); } catch { ptr = 0; }
        if (id == 0 && ptr == 0) return "";
        return id + "@" + ptr.ToString("X");
    }

    private static int CountActive(BattleUnitModel unit)
    {
        try
        {
            var all = unit.GetAllActiveEgoGiftAbilites();
            return all != null ? all.Count : -1;
        }
        catch { return -1; }
    }

    /* ---------------- 相位派发 ---------------- */

    /// <summary>战斗开始（timing 由调用方给出，异常值回落到 ON_BATTLE_START）</summary>
    internal static void DispatchBattleStart(BATTLE_EVENT_TIMING timing)
    {
        BATTLE_EVENT_TIMING t = Normalize(timing, BATTLE_EVENT_TIMING.ON_BATTLE_START);
        DispatchEach("战斗开始", "battleStart", delegate (AcquiredEgoGift g) { g.OnBattleStart(t); });
    }

    /// <summary>波次开始（原生 AcquiredEgoGift.OnWaveStart 不带 timing，无法传值）</summary>
    internal static void DispatchWaveStart()
    {
        DispatchEach("波次开始", "waveStart", delegate (AcquiredEgoGift g) { g.OnWaveStart(); });
    }

    /// <summary>关卡开始（原生没有 ON_START_STAGE，异常值回落到 ON_START_WAVE）</summary>
    internal static void DispatchStageStart(BATTLE_EVENT_TIMING timing)
    {
        BATTLE_EVENT_TIMING t = Normalize(timing, BATTLE_EVENT_TIMING.ON_START_WAVE);
        DispatchEach("关卡开始", "stageStart", delegate (AcquiredEgoGift g) { g.OnStageStart(t); });
    }

    /// <summary>回合开始（事件结算之后，原生就是在这一刻给饰品结算）</summary>
    internal static void DispatchRoundStartAfterEvent(BATTLE_EVENT_TIMING timing)
    {
        BATTLE_EVENT_TIMING t = Normalize(timing, BATTLE_EVENT_TIMING.ON_START_ROUND);
        DispatchEach("回合开始", "roundStart", delegate (AcquiredEgoGift g) { g.OnRoundStart_After_Event(t); });
    }

    /// <summary>回合结束（异常值回落到 ON_END_ROUND）</summary>
    internal static void DispatchRoundEnd(BATTLE_EVENT_TIMING timing)
    {
        BATTLE_EVENT_TIMING t = Normalize(timing, BATTLE_EVENT_TIMING.ON_END_ROUND);
        DispatchEach("回合结束", "roundEnd", delegate (AcquiredEgoGift g) { g.OnRoundEnd(t); });
    }

    /// <summary>
    /// 战斗结束（异常值回落到 ON_END_BATTLE）。
    /// 之前缺这一相位，靠 OnEndBattle 结算的饰品（如 9314「请遵从管制」→ 93143：
    /// 战斗结束对对友方造成最高伤害的敌方施加 RestrictDeniedExtreme）永远不会触发。
    /// </summary>
    internal static void DispatchEndBattle(BATTLE_EVENT_TIMING timing)
    {
        BATTLE_EVENT_TIMING t = Normalize(timing, BATTLE_EVENT_TIMING.ON_END_BATTLE);
        DispatchEach("战斗结束", "endBattle", delegate (AcquiredEgoGift g) { g.OnEndBattle(t); });
    }

    /// <summary>
    /// 回合结束之后（原生 ON_END_ROUND 之后的那一轮）：异常值回落到 ON_END_ROUND。
    /// 原生 EgoGiftManager.OnRoundEnd_After 在 OnRoundEnd_After_Model 里结算，
    /// 「回合结束才结算的增益衰减 / 层数变化」类饰品全在这个相位，之前整块空转。
    /// </summary>
    internal static void DispatchRoundEndAfter(BATTLE_EVENT_TIMING timing)
    {
        BATTLE_EVENT_TIMING t = Normalize(timing, BATTLE_EVENT_TIMING.ON_END_ROUND);
        DispatchEach("回合结束之后", "roundEndAfter", delegate (AcquiredEgoGift g) { g.OnRoundEnd_After(t); });
    }

    /// <summary>指令确认之前（原生 OnBeforeCompleteCommand 无参）</summary>
    internal static void DispatchBeforeCompleteCommand()
    {
        DispatchEach("指令确认前", "beforeCompleteCommand", delegate (AcquiredEgoGift g) { g.OnBeforeCompleteCommand(); });
    }

    /// <summary>指令确认之后（原生 OnCompleteCommand 无参）：换技能 / 改行动槽类饰品靠它</summary>
    internal static void DispatchCompleteCommand()
    {
        DispatchEach("指令确认后", "completeCommand", delegate (AcquiredEgoGift g) { g.OnCompleteCommand(); });
    }

    /// <summary>
    /// 击破单位（原生 OnBreakOtherUnit）：break 的一方是本方法第一个参数。
    /// 之前缺这一相位，「击破时获得 XX」类饰品全部静默失效。
    /// </summary>
    internal static void DispatchBreakOtherUnit(BattleUnitModel breakedUnit, BATTLE_EVENT_TIMING timing)
    {
        if (breakedUnit == null) return;
        BATTLE_EVENT_TIMING t = Normalize(timing, BATTLE_EVENT_TIMING.ON_BREAK_TARGET);
        DispatchEach("击破单位", "breakOther", delegate (AcquiredEgoGift g) { g.OnBreakOtherUnit(breakedUnit, t); });
    }

    /// <summary>
    /// 单位死亡之前（原生 OnDieUnit_Before）：挂在原生 OnDieUnit 的 Prefix 上，
    /// 必须赶在单位状态被标记死亡 / 伤害统计清零之前读，否则读到的都是已死的空数据。
    /// </summary>
    internal static void DispatchDieUnitBefore(BattleUnitModel killer, BattleUnitModel dead,
        BATTLE_EVENT_TIMING timing, BUFF_UNIQUE_KEYWORD keyword)
    {
        BATTLE_EVENT_TIMING t = Normalize(timing, BATTLE_EVENT_TIMING.ON_DIE);
        DispatchEach("单位死亡前", "dieUnitBefore", delegate (AcquiredEgoGift g) { g.OnDieUnit_Before(killer, dead, t, keyword); });
    }

    /// <summary>单位死亡之后（原生 OnDieUnit）：击杀触发类饰品的主相位</summary>
    internal static void DispatchDieUnit(BattleUnitModel killer, BattleUnitModel dead,
        BATTLE_EVENT_TIMING timing, BUFF_UNIQUE_KEYWORD keyword)
    {
        BATTLE_EVENT_TIMING t = Normalize(timing, BATTLE_EVENT_TIMING.ON_DIE);
        DispatchEach("单位死亡", "dieUnit", delegate (AcquiredEgoGift g) { g.OnDieUnit(killer, dead, t, keyword); });
    }

    /// <summary>
    /// 撤退（原生 OnRetreat）。原生钩子 OnRetreatUnit 只给得到 retreatUnit，
    /// triggerUnit 取不到——这里用它自己填，保证不是空引用（饰品绝大多数只读 retreatUnit）。
    /// </summary>
    internal static void DispatchRetreat(BattleUnitModel retreatUnit, BATTLE_EVENT_TIMING timing)
    {
        if (retreatUnit == null) return;
        BATTLE_EVENT_TIMING t = Normalize(timing, BATTLE_EVENT_TIMING.ON_END_TURN);
        DispatchEach("撤退", "retreat", delegate (AcquiredEgoGift g) { g.OnRetreat(retreatUnit, retreatUnit, t); });
    }

    /// <summary>待命释放（原生 OnReleaseStandBy）：原生钩子不带 timing，回落到 ON_END_TURN</summary>
    internal static void DispatchReleaseStandBy(BattleUnitModel addedUnit)
    {
        if (addedUnit == null) return;
        BATTLE_EVENT_TIMING t = Normalize(default(BATTLE_EVENT_TIMING), BATTLE_EVENT_TIMING.ON_END_TURN);
        DispatchEach("待命释放", "releaseStandBy", delegate (AcquiredEgoGift g) { g.OnReleaseStandBy(addedUnit, t); });
    }

    /// <summary>回到场上（原生 OnReturnToField）：换人 / 复活回场类饰品靠它</summary>
    internal static void DispatchReturnToField(BattleUnitModel returnUnit, int retreatTurn, BATTLE_EVENT_TIMING timing)
    {
        if (returnUnit == null) return;
        BATTLE_EVENT_TIMING t = Normalize(timing, BATTLE_EVENT_TIMING.ON_START_ROUND);
        DispatchEach("回到场上", "returnToField", delegate (AcquiredEgoGift g) { g.OnReturnToField(returnUnit, retreatTurn, t); });
    }

    /// <summary>关卡收尾（原生在清场时统一走这一个）</summary>
    internal static void DispatchStageEndCommon()
    {
        DispatchEach("关卡结束", "stageEnd", delegate (AcquiredEgoGift g) { g.OnStageEndCommon(); });
    }

    /// <summary>
    /// timing 合法化：越界或 NONE 一律回落到该相位的自然时机。
    /// 之前的实现把所有相位都传 default(BATTLE_EVENT_TIMING)，而枚举第 0 项是 ON_START_WAVE，
    /// 「回合结束」「战斗开始」被当成「波次开始」，按 timing 分支结算的饰品会走错分支。
    /// </summary>
    private static BATTLE_EVENT_TIMING Normalize(BATTLE_EVENT_TIMING timing, BATTLE_EVENT_TIMING fallback)
    {
        int v = (int)timing;
        if (v < 0 || v > (int)BATTLE_EVENT_TIMING.NONE) return fallback;
        if (timing == BATTLE_EVENT_TIMING.NONE) return fallback;
        return timing;
    }

    /// <summary>
    /// 通用派发：遍历 manager 已激活的饰品，逐个调它自己的相位方法。
    /// 不照抄按饰品 ID 硬编码的大表——哪种饰品实现了哪个相位，由它自己的类型决定；
    /// 没实现的相位（MissingMethod / NotSupported）静默跳过，不影响其它饰品。
    /// </summary>
    private static void DispatchEach(string phase, string statKey, Action<AcquiredEgoGift> invoke)
    {
        EgoGiftManager mgr = _allyMgr;
        if (mgr == null || invoke == null) return;

        Il2CppSystem.Collections.Generic.List<AcquiredEgoGift> list = null;
        try { list = mgr.GetAllActivatedEGOGifts(); }
        catch (Exception ex) { LogOnce("get:" + statKey, phase + " 取已激活饰品异常 " + ex.GetType().Name + ":" + ex.Message); }
        if (list == null || list.Count == 0)
        {
            try { list = mgr._egoGiftList; } catch { }
        }
        if (list == null || list.Count == 0)
        {
            LogOnce("empty:" + statKey, phase + " 无可派发饰品（manager 的已获得列表为空）");
            return;
        }

        int ok = 0;
        int skip = 0;
        int total = 0;
        try { total = list.Count; } catch { total = 0; }
        for (int i = 0; i < total; i++)
        {
            AcquiredEgoGift g = null;
            try { g = list[i]; } catch { }
            if (g == null) { skip++; continue; }
            try
            {
                invoke(g);
                ok++;
            }
            catch (MissingMethodException)
            {
                /* 该饰品没实现这个相位，正常情况 */
                skip++;
            }
            catch (Exception ex)
            {
                skip++;
                /* 去重键改用饰品稳定标识（饰品 ID 优先），避免列表顺序一变就重复刷日志 */
                string gk = GiftKey(g);
                if (_failLogged.Add("phase:" + statKey + ":" + gk))
                    Diag.Log(Tag, $"{phase} 饰品 {gk} 异常 {ex.GetType().Name}:{ex.Message}");
            }
        }

        PhaseStat st = StatOf(statKey);
        st.Calls++;
        st.Ok = ok;
        st.Skip = skip;

        if (_dispatchLogs < DispatchLogLimit)
        {
            _dispatchLogs++;
            Diag.Log(Tag, $"{phase} 派发完成 生效={ok} 跳过={skip} 总数={total}");
        }
    }

    /// <summary>饰品的稳定标识：优先饰品 ID，取不到才退回指针</summary>
    private static string GiftKey(AcquiredEgoGift g)
    {
        if (g == null) return "null";
        try
        {
            int id = g.EgoGiftID;
            if (id != 0) return "#" + id;
        }
        catch { }
        try { return "p" + g.Pointer.ToInt64().ToString("X"); }
        catch { return "?"; }
    }

    private static readonly string[] PhaseKeys = new string[]
    {
        "battleStart", "stageStart", "waveStart", "roundStart", "roundEnd", "roundEndAfter",
        "completeCommand", "breakOther", "dieUnit", "endBattle", "stageEnd"
    };

    private static PhaseStat StatOf(string key)
    {
        PhaseStat st;
        if (_phaseStats.TryGetValue(key, out st) && st != null) return st;
        st = new PhaseStat();
        _phaseStats[key] = st;
        return st;
    }

    private static string PhaseSummary()
    {
        string[] names = new string[]
        {
            "战斗", "关卡", "波次", "回合始", "回合末", "回合后",
            "指令", "击破", "死亡", "战斗终", "收尾"
        };
        var sb = new StringBuilder();
        for (int i = 0; i < PhaseKeys.Length; i++)
        {
            PhaseStat st = StatOf(PhaseKeys[i]);
            if (i > 0) sb.Append(' ');
            sb.Append(names[i]).Append(st.Calls == 0 ? "-" : (st.Ok + "/" + st.Skip));
        }
        return sb.ToString();
    }

    private static void LogOnce(string key, string message)
    {
        if (_failLogged.Add(key)) Diag.Log(Tag, message);
    }

    /* ---------------- 清理 ---------------- */

    /// <summary>关卡 / 战斗结束：先让饰品走一遍原生收尾，再丢掉 manager（下一场重建，不重复造能力）</summary>
    internal static void ClearBattle()
    {
        if (_allyMgr != null) DispatchStageEndCommon();

        lock (Gate)
        {
            _attachedUnits.Clear();
            _allyMgr = null;
            _builtSig = "";
            _gameMgrPresent = null;
            _dispatchLogs = 0;
            _lastCandidates = 0;
            _pruned = 0;
            _deferLogged = false;
            _phaseStats.Clear();
            _giftAbilDiag.Clear();
            _giftAbilLogged.Clear();
            _giftAbilDiagUnits = 0;
        }
        Diag.Log(Tag, "战斗结束清理：manager 已释放、单位去重表已清空（饰品列表保留给 F5 弹窗）");
    }
}
