using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace MirrorBoost;

/// <summary>
/// 被动依赖自动补齐。
///
/// 背景：Lang 里大量被动的描述写着「获得 [LookingFuture]」「消耗 [AccelBullet] 时增伤」，
/// 但被动本身不会凭空产出这些关键字 buff，孤零零挂上去等于空转。
/// 这里把被动描述里出现的英文关键字抓出来，挂载时顺手补到挂着它的单位身上，让被动真正跑起来。
///
/// 规则：
///   1) 只认描述里 [英文标识] 形式，中文方括号里的中文名不认（那多数是状态说明，不是关键字）；
///   2) 必须是合法 BUFF_UNIQUE_KEYWORD，并且不是 dot 类（燃烧/出血/震颤/破裂/沉沦）——
///      dot 补到自己身上等于自残，直接排除；
///   3) 语境过滤，按「子句 + 角色」定性，这是踩坑之后重做的：
///      「使[A]转化为[B]」的 B 是变过去的样子、补它等于自己给自己上负面；
///      「[SuperCoin]攻击」这种是硬币 / 伤害类型修饰词，根本不是 buff；
///      「拼点时获得 / 命中时获得 / 受到攻击后获得 / 回合结束时获得」是条件产出，
///      机制自己到时候会发，预补就是白送脏 buff（预知眼被补出 21 层 Off 就是这么来的）；
///      「伙伴阵亡 / 自身陷入混乱之后才获得」的赔付型状态同理；
///      真正该补的只有三类：燃料（被动要吃它）、前置（写着「带有 / 层数为」才生效）、
///      登场无条件产出（战斗中首次登场时获得 N 层[X]）；
///   4) 层数按描述来：描述写「获得 30 层[X]」就补到 30 层（上限 30），
///      写多少补多少、和 passive.deps.stack 取大值——只补 1 层的话，
///      像预知眼那种「拼点扣 1 层、归零后转化」的机制会当场归零，然后每回合在 On / Off 之间反复滚；
///      描述里明写「获得 0 层[X]」的直接不补，补了也是 0 层空壳；
///   5) 补到目标层数，身上已经够层数就不动；没有剩余回合数的补 1 回合，避免带回合数的 buff 到点消失；
///   6) 只给「配置里勾选 + 白人名单允许 + 身上确实挂着这条被动」的单位补；
///   7) passive.deps=0 可以整块关掉。
///
/// 补齐救不了的三类：描述依赖「本体与部位」（我方没有部位系统）、依赖专属技能（要另外注入技能）、
/// 敌方异想体被动本身对我方无意义。这三类在配置台上会单独标出来。
/// </summary>
internal static class PassiveDeps
{
    /// <summary>单条被动最多认几个依赖关键字，防止描述里塞一堆名词把单位淹了</summary>
    private const int MaxPerPassive = 8;

    /// <summary>描述里写「获得 N 层」时最多认到几层，防止某些条目写个 999 把层数顶爆</summary>
    private const int MaxStackPerDep = 30;

    /// <summary>一条依赖：补哪个关键字、描述要求补到几层（0 = 描述没写，走配置层数）</summary>
    internal struct Dep
    {
        internal int Kw;
        internal int Stack;

        /// <summary>
        /// true = 一次性注入：描述明写「获得 N 层」，按 N 发一次就撒手，
        /// 之后被打掉也不回补（否则层数型机制永远掉不到 0，转化/过热那条支线看不到）。
        /// </summary>
        internal bool Once;
    }

    private static readonly object Gate = new object();

    /// <summary>被动 ID -> 依赖关键字（空数组表示该条没有可补的依赖）</summary>
    private static readonly Dictionary<int, Dep[]> _cache = new Dictionary<int, Dep[]>();

    /// <summary>描述里的 [EnglishKeyword]</summary>
    private static readonly Regex KwRe = new Regex(@"\[([A-Za-z][A-Za-z0-9_]{1,40})\]", RegexOptions.Compiled);

    /// <summary>子句切分：换行与斜杠，触发条件按子句单独判断</summary>
    private static readonly Regex ClauseRe = new Regex(@"[\r\n/]+", RegexOptions.Compiled);

    // 角色码：一个 [关键字] 在某句里到底是燃料、前置、无条件产出、条件产出，还是只是被提及
    private const int RSkip = 0;
    private const int RFuel = 1;
    private const int RPrereq = 2;
    private const int RFree = 3;
    private const int RCond = 4;
    private const int RMention = 5;

    /// <summary>产出动词：出现在关键字前面说明这句是在「发放」它</summary>
    private static readonly string[] OutWords = { "获得", "施加", "增加", "恢复", "赋予", "提升", "减少" };

    /// <summary>消耗类动词：被动要吃它，属于燃料</summary>
    private static readonly string[] FuelWords = { "消耗", "使用", "失去" };

    /// <summary>前置判断：写着「带有 / 拥有 / 层数为」的，是生效前提</summary>
    private static readonly string[] PreWords = { "带有", "拥有", "层数为", "层数不低于", "层数不高于", "处于", "累计", "存在" };

    /// <summary>dot 类关键字按名字排除：补到自己身上是自残，不是增益</summary>
    private static readonly HashSet<string> SkipNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Combustion", "Laceration", "Vibration", "Burst", "Sinking",
        // 硬币 / 伤害类型，不是状态 buff；语境规则一般也能拦住，这里再兜一道
        "SuperCoin", "UnbreakableCoin"
    };

    /// <summary>dot 类关键字按数值兜底排除（38~42），名字对不上也不至于漏</summary>
    private static readonly HashSet<int> SkipValues = new HashSet<int> { 38, 39, 40, 41, 42 };

    /// <summary>取某条被动的依赖关键字，结果按 ID 缓存（Lang 描述不会变，只解析一次）</summary>
    internal static Dep[] DepsOf(int passiveId)
    {
        lock (Gate)
        {
            Dep[] hit;
            if (_cache.TryGetValue(passiveId, out hit)) return hit;
        }

        Dep[] built = Build(passiveId);

        lock (Gate) _cache[passiveId] = built;
        return built;
    }

    private static Dep[] Build(int passiveId)
    {
        string desc = "";
        try { desc = Catalog.DescOf(passiveId) ?? ""; } catch { }
        if (desc.Length == 0) return new Dep[0];

        var result = new List<Dep>();
        var roles = new Dictionary<int, HashSet<int>>();
        var names = new Dictionary<int, string>();
        var order = new List<int>();
        var stacks = new Dictionary<int, int>();
        try
        {
            // 先按子句拆开：同一个关键字在不同子句里可能是「燃料」也可能是「条件产出」，
            // 必须逐句定性，不能拿整段描述一刀切。
            string[] clauses = ClauseRe.Split(desc);
            for (int c = 0; c < clauses.Length; c++)
            {
                string clause = clauses[c] ?? "";
                if (clause.Length == 0) continue;

                var ms = KwRe.Matches(clause);
                for (int i = 0; i < ms.Count; i++)
                {
                    string name = ms[i].Groups[1].Value;
                    if (SkipNames.Contains(name)) continue;

                    int kw = BoostDot.KeywordValue(name);
                    if (kw < 0) continue;
                    if (SkipValues.Contains(kw)) continue;

                    int role = RoleOf(clause, ms[i].Index, ms[i].Length);
                    if (role == RSkip) continue;

                    HashSet<int> rs;
                    if (!roles.TryGetValue(kw, out rs))
                    {
                        rs = new HashSet<int>();
                        roles[kw] = rs;
                        names[kw] = name;
                        order.Add(kw);
                        stacks[kw] = GainStackIn(desc, name);
                    }
                    rs.Add(role);
                }
            }

            for (int i = 0; i < order.Count && result.Count < MaxPerPassive; i++)
            {
                int kw = order[i];
                var rs = roles[kw];
                // 只有「燃料（消耗 / 使用 / 失去）」「前置（带有 / 拥有 / 层数为）」「登场无条件产出」值得预补；
                // 条件产出、纯提及、转化目标一律不补——那些是机制自己到时候发的，预补只会堆脏 buff。
                if (!rs.Contains(RFuel) && !rs.Contains(RPrereq) && !rs.Contains(RFree)) continue;
                if (ExplicitZeroStack(desc, names[kw])) continue;

                var dep = new Dep();
                dep.Kw = kw;
                dep.Stack = stacks[kw];
                // 描述里写了「获得 N 层」的，是登场发一次的定量给养；每回合回满会把
                // 消耗型机制（层数打光后转化 / 过热）永远压住，所以标记成一次性。
                dep.Once = dep.Stack > 0;
                result.Add(dep);
            }
        }
        catch { }
        return result.ToArray();
    }

    /// <summary>描述里明写「获得 0 层[X]」的，补了也是 0 层空壳，直接不要</summary>
    private static bool ExplicitZeroStack(string desc, string name)
    {
        try { return Regex.IsMatch(desc, @"获得\s*0\s*层\s*\[" + Regex.Escape(name) + @"\]"); }
        catch { return false; }
    }

    /// <summary>
    /// 给子句里的这一个 [关键字] 定性。返回 RSkip 表示彻底不补，其余为角色码。
    /// 触发条件就体现在这里：有「若 / 当 / …时」的产出是条件产出，交给机制自己发。
    /// </summary>
    private static int RoleOf(string clause, int idx, int len)
    {
        try
        {
            int bFrom = idx > 14 ? idx - 14 : 0;
            string before = idx > bFrom ? clause.Substring(bFrom, idx - bFrom) : "";
            int aLen = clause.Length - (idx + len);
            if (aLen > 10) aLen = 10;
            string after = aLen > 0 ? clause.Substring(idx + len, aLen) : "";

            // ① 转化目标：那是「变成什么」，补它等于自己给自己上负面状态
            if (before.IndexOf("转化为", StringComparison.Ordinal) >= 0
                || before.IndexOf("转换为", StringComparison.Ordinal) >= 0
                || before.IndexOf("转变", StringComparison.Ordinal) >= 0)
                return RSkip;

            // ② 硬币 / 伤害类型之类的修饰词：[SuperCoin]攻击 不是 buff
            if (after.StartsWith("攻击", StringComparison.Ordinal)
                || after.StartsWith("伤害", StringComparison.Ordinal)
                || after.StartsWith("属性", StringComparison.Ordinal))
                return RSkip;

            // ③ 赔付型状态：伙伴阵亡、自身陷入混乱之后才给的，常驻挂着纯属自找
            if (before.IndexOf("阵亡", StringComparison.Ordinal) >= 0
                || before.IndexOf("陷入混乱", StringComparison.Ordinal) >= 0
                || before.IndexOf("解除待命", StringComparison.Ordinal) >= 0)
                return RSkip;

            // ④ 燃料：被动要吃掉它，身上没有就是空转，必须补
            if (ContainsAny(before, FuelWords)) return RFuel;

            // ⑤ 产出：看这句是不是无条件的（登场 / 战斗开始时），带了「若 / 当 / …时」就不预补
            if (ContainsAny(before, OutWords))
                return FreeGainHead(clause.Substring(0, idx)) ? RFree : RCond;

            // ⑥ 前置：被动要「带有 / 层数为」它才生效，属于必备前提
            if (ContainsAny(before, PreWords)) return RPrereq;
        }
        catch { }
        return RMention;
    }

    /// <summary>
    /// 产出的前置条件是不是「无条件」。只认登场 / 战斗开始时；
    /// 其余出现「若 / 当 / 时」的一律算条件产出，交给机制自己发。
    /// </summary>
    private static bool FreeGainHead(string head)
    {
        string h = head ?? "";
        h = h.Replace("首次登场时", "").Replace("登场时", "").Replace("战斗开始时", "");
        return h.IndexOf('若') < 0 && h.IndexOf('当') < 0 && h.IndexOf('时') < 0
            && h.IndexOf("如果", StringComparison.Ordinal) < 0
            && h.IndexOf("每有", StringComparison.Ordinal) < 0;
    }

    private static bool ContainsAny(string s, string[] words)
    {
        if (string.IsNullOrEmpty(s)) return false;
        for (int i = 0; i < words.Length; i++)
            if (s.IndexOf(words[i], StringComparison.Ordinal) >= 0) return true;
        return false;
    }

    /// <summary>描述里「获得 N 层[关键字]」的 N；没写就返回 0，交回配置层数</summary>
    private static int GainStackIn(string desc, string name)
    {
        try
        {
            var m = Regex.Match(desc, @"获得\s*(\d{1,3})\s*层\s*\[" + Regex.Escape(name) + @"\]");
            if (m.Success)
            {
                int v;
                if (int.TryParse(m.Groups[1].Value, out v) && v > 0)
                    return v > MaxStackPerDep ? MaxStackPerDep : v;
            }
        }
        catch { }
        return 0;
    }

    /// <summary>每回合开始扫一遍：给挂着被动却缺依赖 buff 的单位补齐</summary>
    internal static void Apply(BattleObjectManager manager)
    {
        if (manager == null) return;
        if (!BoostConfig.Enabled) return;
        if (!BoostConfig.PassiveDepsEnabled) return;

        int[] ids;
        try { ids = BoostConfig.PassiveSnapshot(); }
        catch { return; }
        if (ids == null || ids.Length == 0) return;

        int want = BoostConfig.PassiveDepsStack;
        int done = 0;
        try
        {
            var list = manager.GetAliveList(false, (UNIT_FACTION)0);
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                BattleUnitModel unit = list[i];
                if (unit == null) continue;
                bool globalPass = BoostUtil.PersonPass(unit, 0);
                string pname = BoostUtil.NameOf(unit);

                for (int k = 0; k < ids.Length; k++)
                {
                    int id = ids[k];
                    if (!BoostConfig.PassiveAllowed(id, pname, globalPass)) continue;
                    // 只给身上真的挂着这条被动的单位补，没挂上的补了也白补
                    if (!BoostPassive.HasPassive(unit, id)) continue;
                    Fill(unit, id, want, ref done, true);
                }
            }
            if (done > 0)
                Plugin.Logger?.LogInfo($"[MirrorBoost] 被动依赖已补 回合={BoostRound.Round} 次数={done}");
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning("[MirrorBoost] 被动依赖补齐失败: " + ex.Message);
        }
    }

    /// <summary>单条被动挂上后立刻补一次依赖（不用等下一回合的整轮扫描）</summary>
    internal static void ForUnit(BattleUnitModel unit, int passiveId)
    {
        if (unit == null) return;
        if (!BoostConfig.Enabled) return;
        if (!BoostConfig.PassiveDepsEnabled) return;
        int done = 0;
        try { Fill(unit, passiveId, BoostConfig.PassiveDepsStack, ref done, false); }
        catch { }
    }

    /// <summary>
    /// maintainOnly=true 是每回合的维护扫描：只补需要常驻的依赖，
    /// 一次性给养（描述写「获得 N 层」）跳过，免得层数永远回满、把消耗型转化压死。
    /// </summary>
    private static void Fill(BattleUnitModel unit, int passiveId, int want, ref int done, bool maintainOnly)
    {
        Dep[] deps = DepsOf(passiveId);
        if (deps == null || deps.Length == 0) return;
        if (want < 1) want = 1;

        for (int i = 0; i < deps.Length; i++)
        {
            // 一次性给养只在挂上被动的那一刻发，之后交给机制自己扣
            if (maintainOnly && deps[i].Once) continue;

            int kw = deps[i].Kw;
            // 一次性：描述要求几层就是几层；维持型：描述层数与配置层数取大
            int target = deps[i].Once
                ? deps[i].Stack
                : (deps[i].Stack > want ? deps[i].Stack : want);
            if (target < 1) continue;
            try
            {
                int cur = 0;
                try { cur = unit.GetActivatedBuffStack((BUFF_UNIQUE_KEYWORD)kw, false); } catch { cur = 0; }
                if (cur >= target) continue;

                int curTurn = 0;
                try { curTurn = unit.GetActivatedBuffTurn((BUFF_UNIQUE_KEYWORD)kw, false); } catch { curTurn = 0; }

                int addStack = target - cur;
                int addTurn = curTurn < 1 ? 1 : 0;

                int a = 0, b = 0, c = 0, d = 0;
                unit.AddBuff_NonGiver((BUFF_UNIQUE_KEYWORD)kw, addStack, addTurn, 0,
                    ABILITY_SOURCE_TYPE.SYSTEM_ABILITY, BATTLE_EVENT_TIMING.ON_START_ROUND,
                    null, out a, out b, out c, out d);

                done++;
                if (done <= 12)
                    Diag.Log("deps.apply", $"uid={BoostUtil.UnitIdOf(unit)} passive={passiveId} kw={kw}({BoostDot.KeywordName(kw)}) {cur}->{target}{(deps[i].Once ? " once" : "")}");
            }
            catch (Exception ex)
            {
                Diag.Log("deps.err", $"passive={passiveId} kw={kw} {ex.GetType().Name}:{ex.Message}");
            }
        }
    }
}
