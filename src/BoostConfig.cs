using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace MirrorBoost;

/// <summary>
/// 配置：
///   倍率（阵营级）player= / enemy=      coin 硬币、hp 生命、power 基础威力，每回合 ×2
///   buff 上限（三档）cap.档.类别=数值
///     档：me 我方 / foe 敌方 / boss 战斗内识别到的 BOSS
///     类别：dot 持续伤害 / breath 呼吸 / charge 充能 / other 其余未分类 buff（护盾等）
///     数值：-1 不干预（原版上限）、0 无上限、N 上限固定为 N
///   层数不消耗（三档）turn.档=dot,breath,charge,other
///   自定义 buff       custom.关键字.档=数值   关键字可为数字或枚举名，命中时优先于类别
/// 白名单 persons=玩家方人格名字（空=整队）、foes=敌方单位名字（空=全部敌方）
/// </summary>
internal static class BoostConfig
{
    public const string EffectCoin = "coin";
    public const string EffectHp = "hp";
    public const string EffectPower = "power";
    public const string EffectDotStack = "dotstack";
    public const string EffectDotTurn = "dotturn";
    public const string EffectBreathStack = "breathstack";
    public const string EffectBreathTurn = "breathturn";
    public const string EffectChargeStack = "chargestack";
    public const string EffectChargeTurn = "chargeturn";

    public const int TierMe = 0;
    public const int TierFoe = 1;
    public const int TierBoss = 2;
    public const int TierCount = 3;

    public const string CapDot = "dot";
    public const string CapBreath = "breath";
    public const string CapCharge = "charge";
    public const string CapOther = "other";

    /// <summary>不干预：沿用原版上限</summary>
    public const int CapUnset = -1;

    private static readonly string[] CapKeys = { CapDot, CapBreath, CapCharge, CapOther };
    private static readonly string[] TierKeys = { "me", "foe", "boss" };

    private static readonly object Gate = new object();

    private static HashSet<string> _player = new HashSet<string>(StringComparer.Ordinal);
    private static HashSet<string> _enemy = new HashSet<string>(StringComparer.Ordinal);
    private static HashSet<string> _persons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    private static HashSet<string> _foes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// BOSS 白名单：bosses=名字,名字。留空 = 所有 BOSS 都吃 BOSS 档；
    /// 非空时只有名单内的 BOSS 走 BOSS 档，其余 BOSS 退回普通敌方档（等价原版）。
    /// </summary>
    private static readonly HashSet<string> _bosses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /* ── 按效果拆分的生效范围 ─────────────────────────────
       kind = buff / hp / power / coin。
       字典里没有这个 kind 的键  → 沿用全局 persons / foes 白名单（老配置行为不变）
       有键但集合为空            → 这一类在该侧作用到全体 */
    internal const string ScopeBuff = "buff";
    internal const string ScopeHp = "hp";
    internal const string ScopePower = "power";
    internal const string ScopeCoin = "coin";
    internal static readonly string[] ScopeKinds = { ScopeBuff, ScopeHp, ScopePower, ScopeCoin };

    private static readonly Dictionary<string, HashSet<string>> _scopePersons =
        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, HashSet<string>> _scopeFoes =
        new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

    /// <summary>被动自动采集开关：配置台点过「清空列表」后置 false，本场与本存档都不再把被动采回来</summary>
    private static bool _passiveScan = true;

    public static bool PassiveScanEnabled { get { return _passiveScan; } }

    /// <summary>被动依赖自动补齐开关：被动描述里 [关键字] 提到的 buff，挂载时自动补到单位身上</summary>
    private static bool _passiveDeps = true;

    /// <summary>依赖 buff 补到几层（默认 1 层，够触发被动判断即可）</summary>
    private static int _passiveDepsStack = 1;

    public static bool PassiveDepsEnabled { get { return _passiveDeps; } }

    /// <summary>dot 施加翻倍开关（dot.double=1 时我方施加 dot 层数翻倍）</summary>
    public static bool DotDoubleEnabled { get { return _dotDouble; } }

    /// <summary>人格等级上限放开量：&gt;0 时把 Util.GetPersonalityMaxLevel() 的结果加上这么多级</summary>
    public static int LevelCapAdd { get { return _levelCapAdd; } }

    public static int PassiveDepsStack
    {
        get
        {
            int n = _passiveDepsStack;
            if (n < 1) n = 1;
            if (n > 20) n = 20;
            return n;
        }
    }

    public static void SetPassiveScan(bool on)
    {
        lock (Gate)
        {
            _passiveScan = on;
            Save();   /* 立刻落盘：passive.scan=0 写进配置，重启游戏也不会自己长回来 */
        }
    }

    private static readonly int[,] _cap = new int[TierCount, 4];
    private static readonly bool[,] _turn = new bool[TierCount, 4];
    private static readonly Dictionary<int, int[]> _custom = new Dictionary<int, int[]>();

    /// <summary>对面伤害弱化：按档位记「伤害保留百分比」（0-100），CapUnset 表示不干预</summary>
    private static readonly int[] _weak = { CapUnset, CapUnset, CapUnset };

    /* ── 敌方「苦难」（suffer.*）─────────────────────────
       suffer.on=1           总开关
       suffer.atk=N          敌方攻击等级 +N
       suffer.def=N          敌方防御等级 +N
       suffer.clash=N        敌方拼点威力 +N
       suffer.final=N        敌方最终威力 +N
       suffer.taken=125      我方受到敌方伤害的百分比（100=不变，125=+25%）【面板已隐藏，仅兼容旧配置】
       suffer.dr=80          敌方减伤百分比（100=不变，80=敌方受到的伤害降到 80%，即减伤 20%）
       suffer.档.hp=125      体力上限百分比（100=不变，125=+25%）
       suffer.档.dmg=120     技能造成伤害百分比（120=+20%）
       等级/威力四项是全局维度，走 LimtoEnemyScaling 的静态加成；hp/dmg 仍按 foe/boss 分档；
       dr 我方打敌方时生效，与 foe/boss 档位无关。
       与 weak.* 可以并存：先乘弱化保留率，再乘苦难倍数。 */
    private static bool _sufferOn;

    private static readonly int[] _sufferHp = { CapUnset, CapUnset, CapUnset };
    private static readonly int[] _sufferDmg = { CapUnset, CapUnset, CapUnset };

    /// <summary>等级/威力四项的「不干预」哨兵：取 int.MinValue，好让 -1（下调一级）照样能配</summary>
    private const int LvUnset = int.MinValue;

    /// <summary>苦难·等级与威力四项（LvUnset = 不干预；0 也按不干预处理；允许负数下调）</summary>
    private static int _sufferAtk = LvUnset;
    private static int _sufferDef = LvUnset;
    private static int _sufferClash = LvUnset;
    private static int _sufferFinal = LvUnset;

    /// <summary>苦难·受到伤害倍率百分比（100 = 不变），CapUnset 表示不干预</summary>
    private static int _sufferTaken = CapUnset;

    /// <summary>苦难·敌方减伤百分比（100 = 不变，80 = 敌方受到的伤害降到 80%），CapUnset 表示不干预</summary>
    private static int _sufferDr = CapUnset;

    /// <summary>我方常驻 buff：buff 关键字 -> 目标层数</summary>
    private static readonly Dictionary<int, int> _keep = new Dictionary<int, int>();

    /// <summary>我方常驻 buff 的指定人格：buff 关键字 -> 生效人格名字列表（空 = 沿用全局 persons 白名单）</summary>
    private static readonly Dictionary<int, HashSet<string>> _keepPersons = new Dictionary<int, HashSet<string>>();

    /// <summary>我方被动：被动 ID 集合（passive.&lt;ID&gt;=1 表示给我方挂上）</summary>
    private static readonly HashSet<int> _passive = new HashSet<int>();

    /// <summary>我方被动的指定人格：被动 ID -> 生效人格名字列表（空 = 沿用全局 persons 白名单）</summary>
    private static readonly Dictionary<int, HashSet<string>> _passivePersons = new Dictionary<int, HashSet<string>>();

    /// <summary>我方饰品：饰品 ID -> 升级档（gift.&lt;ID&gt;=1 塞给我方；gift.&lt;ID&gt;.lv=0/1/2 对应 无 / ＋ / ＋＋）</summary>
    private static readonly Dictionary<int, int> _gift = new Dictionary<int, int>();

    /* 饰品升级档上限：0=原样，1=＋，2=＋＋（游戏里最多两档） */
    internal const int GiftLevelMax = 2;

    /// <summary>
    /// 敌方单位是否也接入原生 EgoGiftManager（gift.foe.attach，默认 1 开）。
    /// 原生 manager 对「每一个入场单位」都会调 OnAddUnitModel，饰品里「给敌方施加 / 监听敌方」的那部分
    /// 能力只有敌方单位也接过线才会被造出来；只接我方时这类效果整块缺失，表现就是「饰品给对面的效果不给」。
    /// </summary>
    private static bool _giftFoeAttach = true;

    /// <summary>dot 施加翻倍：我方给敌方施加 dot（燃烧/出血/震颤/破裂/沉沦）时层数 ×2</summary>
    private static bool _dotDouble;
    /// <summary>人格等级上限放开量（level.cap，0=不干预）</summary>
    private static int _levelCapAdd = 30;

    /// <summary>本机见过的单位：unitId -> 显示名</summary>
    private static readonly Dictionary<int, string> _seen = new Dictionary<int, string>();
    private static readonly Dictionary<int, string> _foesSeen = new Dictionary<int, string>();
    private static readonly HashSet<int> _bossSeen = new HashSet<int>();

    public static string FilePath = "";
    public static string SeenPath = "";
    public static string FoeSeenPath = "";

    /// <summary>插件目录（预设目录的父目录），Load 时写入</summary>
    public static string ModDir = "";

    public const string PresetDirName = "presets";

    /// <summary>挑战模式（反向强化）：开启后倍率效果作用到反方向阵营</summary>
    private static bool _challenge;

    /// <summary>热键总开关：true 时所有补丁直接放行、不改任何数值</summary>
    private static bool _hotkeyOff;

    /// <summary>技能改写型补丁总开关：rewrite.on=1 才注册 pursuit.action / pursuit.enforce / cutin.skillId / skillswap.*</summary>
    private static bool _rewriteOn;

    /// <summary>改写型补丁是否启用（默认 0：稳定性优先，只跑数值类与只读探针）</summary>
    public static bool RewriteEnabled { get { return _rewriteOn; } }

    public static void Load(string modDir)
    {
        try
        {
            FilePath = Path.Combine(modDir ?? "", "boost_settings.txt");
            SeenPath = Path.Combine(modDir ?? "", "persons_seen.txt");
            FoeSeenPath = Path.Combine(modDir ?? "", "foes_seen.txt");
            ModDir = modDir ?? "";
            EnsurePresetDir();
            lock (Gate)
            {
                ResetTables();
                _player = new HashSet<string>(StringComparer.Ordinal);
                _enemy = new HashSet<string>(StringComparer.Ordinal);
                _persons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _foes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _bossSeen.Clear();

                var lines = new List<string>();
                if (!string.IsNullOrEmpty(modDir) && File.Exists(FilePath))
                {
                    foreach (var raw in File.ReadAllLines(FilePath))
                    {
                        string line = (raw ?? "").Trim();
                        if (line.Length == 0 || line.StartsWith("#")) continue;
                        lines.Add(line);
                    }
                }

                bool scopeAll = false;
                foreach (var line in lines)
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    if (string.Equals(line.Substring(0, eq).Trim(), "dotscope", StringComparison.OrdinalIgnoreCase)
                        && IsOn(line.Substring(eq + 1).Trim())) scopeAll = true;
                }
                foreach (var line in lines) ConsumeLine(line, scopeAll);

                LoadSeen(SeenPath, _seen);
                LoadSeen(FoeSeenPath, _foesSeen);
                Plugin.Logger?.LogInfo("[MirrorBoost] 配置载入 " + DumpLines().Replace("\r", "").Replace("\n", " | "));
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning($"[MirrorBoost] 配置载入失败: {ex.Message}");
        }
    }

    /// <summary>旧版签名：忽略保护结果，仅用于无返回值的兼容调用</summary>
    public static void ApplyLines(string body)
    {
        string ignored;
        ApplyLines(body, out ignored);
    }

    /// <summary>
    /// 配置台提交：整份配置按 key=value 行覆盖。
    /// 写入前先备份原文件，并做「防抹平」校验：提交里一项有效配置都没有、
    /// 而磁盘上原本有，就直接拒绝（以前前端 state 读空后点保存会把整份配置写成默认）。
    /// </summary>
    public static bool ApplyLines(string body, out string reason)
    {
        reason = null;
        lock (Gate)
        {
            string oldBody = "";
            try { if (!string.IsNullOrEmpty(FilePath) && File.Exists(FilePath)) oldBody = File.ReadAllText(FilePath); }
            catch { }
            int oldScore = ConfigScore(oldBody);
            int newScore = ConfigScore(body);
            if (oldScore >= 2 && newScore == 0)
            {
                reason = "提交内容里没有任何生效的数值配置（原配置有 " + oldScore + " 项），已拒绝写入。"
                       + "如果确实想清空，请逐项清空后再保存。";
                Plugin.Logger?.LogWarning("[MirrorBoost] 配置写入已拦截（疑似整份抹平）: " + reason);
                return false;
            }
            BackupFile(FilePath, "autosave");
            ResetTables();
            _player = new HashSet<string>(StringComparer.Ordinal);
            _enemy = new HashSet<string>(StringComparer.Ordinal);
            _persons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _foes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!string.IsNullOrEmpty(body))
            {
                foreach (var raw in body.Replace("\r\n", "\n").Split('\n'))
                {
                    string line = (raw ?? "").Trim();
                    if (line.Length == 0 || line.StartsWith("#")) continue;
                    ConsumeLine(line, false);
                }
            }
            Save();
            Plugin.Logger?.LogInfo("[MirrorBoost] 配置已更新 " + DumpLines().Replace("\r", "").Replace("\n", " | "));
            return true;
        }
    }

    /// <summary>
    /// 数一份配置文本里「真正生效的数值项」有几条：容量不再是 -1、回合不再为空、
    /// 倍率/弱化/常驻/被动/自定义有条目。用来判断这次提交是不是把配置整份抹平了。
    /// </summary>
    private static int ConfigScore(string body)
    {
        if (string.IsNullOrEmpty(body)) return 0;
        int n = 0;
        foreach (var raw in body.Replace("\r\n", "\n").Split('\n'))
        {
            string line = (raw ?? "").Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            int eq = line.IndexOf('=');
            if (eq <= 0) continue;
            string key = line.Substring(0, eq).Trim().ToLowerInvariant();
            string val = line.Substring(eq + 1).Trim();
            if (key.Length == 0) continue;
            if (key.StartsWith("cap.")) { int v; if (int.TryParse(val, out v) && v != -1) n++; continue; }
            if (key.StartsWith("turn.")) { if (val.Length > 0) n++; continue; }
            if (key == "player" || key == "enemy") { if (val.Length > 0) n++; continue; }
            if (key == "weak.foe" || key == "weak.boss") { int v; if (int.TryParse(val, out v) && v != -1) n++; continue; }
            if (key == "suffer.on") continue;
            if (key.StartsWith("suffer.")) { int v; if (int.TryParse(val, out v) && v != -1) n++; continue; }
            if (key.StartsWith("keep.") || key.StartsWith("custom.")) { if (val.Length > 0) n++; continue; }
            if (key.StartsWith("gift.")) { if (val == "1") n++; continue; }
            if (key.StartsWith("passive."))
            {
                if (key.EndsWith(".persons")) { if (val.Length > 0) n++; continue; }
                if (key == "passive.scan" || key == "passive.deps" || key == "passive.deps.stack") continue;
                if (val == "1") n++;
                continue;
            }
        }
        return n;
    }

    /// <summary>写配置前把原文件留一份，保留最近 10 份 autosave，出事了能翻回去</summary>
    private static void BackupFile(string path, string tag)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            string dir = Path.GetDirectoryName(path);
            if (string.IsNullOrEmpty(dir)) return;
            string baseName = Path.GetFileName(path);
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            File.Copy(path, Path.Combine(dir, baseName + ".bak-" + tag + "-" + stamp), true);
            var olds = new List<string>(Directory.GetFiles(dir, baseName + ".bak-" + tag + "-*"));
            olds.Sort(StringComparer.Ordinal);
            for (int i = 0; i < olds.Count - 10; i++)
            {
                try { File.Delete(olds[i]); } catch { }
            }
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning("[MirrorBoost] 配置备份失败: " + ex.Message);
        }
    }

    private static void ResetTables()
    {
        for (int t = 0; t < TierCount; t++)
        {
            for (int i = 0; i < CapKeys.Length; i++)
            {
                _cap[t, i] = CapUnset;
                _turn[t, i] = false;
            }
        }
        _custom.Clear();
        for (int t = 0; t < TierCount; t++) _weak[t] = CapUnset;
        _sufferOn = false;
        for (int t = 0; t < TierCount; t++) { _sufferHp[t] = CapUnset; _sufferDmg[t] = CapUnset; }
        _sufferAtk = LvUnset; _sufferDef = LvUnset; _sufferClash = LvUnset; _sufferFinal = LvUnset;
        _sufferTaken = CapUnset;
        _sufferDr = CapUnset;
        _keep.Clear();
        _keepPersons.Clear();
        _passive.Clear();
        _passivePersons.Clear();
        _gift.Clear();
        _giftFoeAttach = true;
        _dotDouble = false;
        _levelCapAdd = 30;
        _bosses.Clear();
        _scopePersons.Clear();
        _scopeFoes.Clear();
        /* _passiveScan 不在这里复位：它由 passive.scan= 行与「清空列表」操作控制 */
    }

    private static void ConsumeLine(string line, bool legacyScopeAll)
    {
        int eq = line.IndexOf('=');
        if (eq <= 0) return;
        string key = line.Substring(0, eq).Trim().ToLowerInvariant();
        string val = line.Substring(eq + 1).Trim();

        if (key == "dotscope") return;

        if (key == "challenge") { _challenge = IsOn(val); return; }
        if (key == "hotkey.off") { _hotkeyOff = IsOn(val); return; }

        /* rewrite.on=1 才启用技能改写型补丁（默认 0：只跑数值类与只读探针，稳定性优先） */
        if (key == "rewrite.on") { _rewriteOn = IsOn(val); return; }

        if (key == "persons" || key == "person") { ParseIds(val, _persons); NormalizeTarget(_persons, _seen); return; }
        if (key == "foes" || key == "foe") { ParseIds(val, _foes); NormalizeTarget(_foes, _foesSeen); return; }
        /* bosses= 是 BOSS 白名单（早期版本曾把它当 foes 的别名，配置里从未真正写过 bosses=，可安全改语义） */
        if (key == "bosses" || key == "bosslist") { ParseIds(val, _bosses); NormalizeTarget(_bosses, _foesSeen); return; }

        /* passive.scan=0 关掉被动自动采集（清空列表后别再被本场回采写回来） */
        if (key == "passive.scan") { _passiveScan = IsOn(val); return; }

        /* passive.deps=0 关掉被动依赖自动补齐；passive.deps.stack=N 改补到几层 */
        if (key == "passive.deps") { _passiveDeps = val.Length == 0 || IsOn(val); return; }
        if (key == "passive.deps.stack")
        {
            int ds;
            if (!int.TryParse(val, out ds)) return;
            if (ds < 1) ds = 1;
            if (ds > 20) ds = 20;
            _passiveDepsStack = ds;
            return;
        }

        /* dot.double=1 我方施加 dot 时层数翻倍 */
        if (key == "dot.double" || key == "dotdouble" || key == "dot.doubleapply") { _dotDouble = IsOn(val); return; }

        /* level.cap=N 人格等级上限放开 N 级：缘分残片这类「给等级」的饰品加的等级会被原版上限钳住，
           加多少都只顶到上限，看起来就像没生效。0=不干预，最大放开 99 级。 */
        if (key == "level.cap" || key == "levelcap" || key == "level.capadd")
        {
            int lc;
            if (!int.TryParse(val, out lc)) return;
            if (lc < 0) lc = 0;
            if (lc > 99) lc = 99;
            _levelCapAdd = lc;
            return;
        }

        /* scope.<kind>.<persons|foes>=名字列表
           kind = buff / hp / power / coin，分别控制 buff 类、最大生命、基础威力、硬币威力的生效范围。
           写成空值 = 这一类在该侧作用到全体；整行不写 = 沿用全局 persons / foes 白名单。 */
        if (key.StartsWith("scope."))
        {
            var seg = key.Split('.');
            if (seg.Length != 3) return;
            string kind = seg[1].Trim();
            string side = seg[2].Trim();
            if (Array.IndexOf(ScopeKinds, kind) < 0) return;
            bool meSide = side == "persons" || side == "person" || side == "me";
            bool foeSide = side == "foes" || side == "foe";
            if (!meSide && !foeSide) return;
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ParseIds(val, set);
            if (meSide) { NormalizeTarget(set, _seen); _scopePersons[kind] = set; }
            else { NormalizeTarget(set, _foesSeen); _scopeFoes[kind] = set; }
            return;
        }

        if (key == "player" || key == "enemy")
        {
            int tier = key == "player" ? TierMe : TierFoe;
            var set = key == "player" ? _player : _enemy;
            set.Clear();
            if (key == "player") _player = set; else _enemy = set;
            foreach (var part in val.ToLowerInvariant().Split(new[] { ',', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string e = Normalize(part);
                if (e == null) continue;
                set.Add(e);
                ApplyLegacyEffect(tier, e, legacyScopeAll);
            }
            return;
        }

        if (key.StartsWith("cap."))
        {
            var seg = key.Split('.');
            if (seg.Length < 3) return;
            int tier = TierIndex(seg[1]);
            int idx = CapIndex(seg[2]);
            if (tier < 0 || idx < 0) return;
            _cap[tier, idx] = ParseCapValue(val);
            return;
        }

        if (key.StartsWith("turn."))
        {
            var seg = key.Split('.');
            if (seg.Length < 2) return;
            int tier = TierIndex(seg[1]);
            if (tier < 0) return;
            for (int i = 0; i < CapKeys.Length; i++) _turn[tier, i] = false;
            foreach (var part in val.ToLowerInvariant().Split(new[] { ',', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                int idx = CapIndex(part);
                if (idx >= 0) _turn[tier, idx] = true;
            }
            return;
        }

        if (key.StartsWith("weak."))
        {
            var seg = key.Split('.');
            int tier = TierIndex(seg.Length > 1 ? seg[1] : "");
            if (tier < 0) return;
            int pct;
            if (!int.TryParse(val, out pct) || pct < 0) { _weak[tier] = CapUnset; return; }
            if (pct > 100) pct = 100;
            _weak[tier] = pct;
            return;
        }

        /* suffer.on=1 开启敌方苦难；
           suffer.<atk|def|clash|final>=N 敌方等级/威力 +N（0 或 -1 = 不干预）；
           suffer.taken=百分比 我方挨打伤害倍率；suffer.档.hp / suffer.档.dmg = 百分比（100=不干预） */
        if (key == "suffer.on" || key == "suffer") { _sufferOn = IsOn(val); return; }
        if (key.StartsWith("suffer."))
        {
            var seg = key.Split('.');
            if (seg.Length == 2)
            {
                string dim = seg[1].Trim();
                int n;
                if (!int.TryParse(val, out n)) return;
                if (dim == "taken")
                {
                    if (n <= 0) { _sufferTaken = CapUnset; return; }
                    if (n == 100) { _sufferTaken = CapUnset; return; }
                    if (n > 1000) n = 1000;
                    _sufferTaken = n;
                    return;
                }
                /* suffer.dr = 敌方减伤百分比：100 = 不变，80 = 敌方受到的伤害降到 80% */
                if (dim == "dr")
                {
                    if (n <= 0) { _sufferDr = CapUnset; return; }
                    if (n == 100) { _sufferDr = CapUnset; return; }
                    if (n > 1000) n = 1000;
                    _sufferDr = n;
                    return;
                }
                if (n == 0) { n = LvUnset; }
                else if (n > 999) n = 999;
                else if (n < -999) n = -999;
                if (dim == "atk") { _sufferAtk = n; return; }
                if (dim == "def") { _sufferDef = n; return; }
                if (dim == "clash") { _sufferClash = n; return; }
                if (dim == "final") { _sufferFinal = n; return; }
                return;
            }
            if (seg.Length < 3) return;
            int tier = TierIndex(seg[1]);
            if (tier < 0) return;
            int pct;
            if (!int.TryParse(val, out pct)) return;
            if (pct <= 0 || pct == 100) { pct = CapUnset; }
            else if (pct > 1000) pct = 1000;
            string what = seg[2].Trim();
            if (what == "hp") { _sufferHp[tier] = pct; return; }
            if (what == "dmg") { _sufferDmg[tier] = pct; return; }
            return;
        }

        if (key.StartsWith("keep."))
        {
            var seg = key.Split('.');
            if (seg.Length == 3)
            {
                // keep.关键字.persons=1,2,3   该条常驻只对这些人格生效（留空 = 沿用全局 persons）
                // keep.关键字.name= 仅是显示名，忽略
                int kw3 = BoostDot.KeywordValue(seg[1]);
                if (kw3 < 0) return;
                if (!string.Equals(seg[2].Trim(), "persons", StringComparison.OrdinalIgnoreCase)) return;
                var ps = ParseIdSet(val);
                if (ps.Count == 0) _keepPersons.Remove(kw3);
                else
                {
                    NormalizeTarget(ps, _seen);
                    _keepPersons[kw3] = ps;
                }
                return;
            }
            if (seg.Length != 2) return;   // keep.关键字=层数
            int kw = BoostDot.KeywordValue(seg[1]);
            if (kw < 0) return;
            int stack;
            if (!int.TryParse(val, out stack) || stack < 1) { _keep.Remove(kw); return; }
            _keep[kw] = stack > 999 ? 999 : stack;
            return;
        }

        if (key.StartsWith("passive."))
        {
            var seg = key.Split('.');
            if (seg.Length == 3)
            {
                // passive.被动ID.persons=1,2,3   该条被动只对这些人格生效（留空 = 沿用全局 persons）
                // passive.被动ID.name= 仅是显示名，忽略
                int pid3;
                if (!int.TryParse(seg[1].Trim(), out pid3) || pid3 < 0) return;
                if (!string.Equals(seg[2].Trim(), "persons", StringComparison.OrdinalIgnoreCase)) return;
                var ps = ParseIdSet(val);
                if (ps.Count == 0) _passivePersons.Remove(pid3);
                else
                {
                    NormalizeTarget(ps, _seen);
                    _passivePersons[pid3] = ps;
                }
                return;
            }
            if (seg.Length != 2) return;   // passive.被动ID=1
            int pid;
            if (!int.TryParse(seg[1].Trim(), out pid) || pid < 0) return;
            if (val.Length == 0 || val == "0" || !IsOn(val)) { _passive.Remove(pid); return; }
            _passive.Add(pid);
            return;
        }

        /* 敌方也接原生饰品能力（默认开）：gift.foe.attach=0 / gift.foe=0 关闭。
           必须放在 gift. 段之前——gift. 段会把 seg[1] 当饰品 ID 解析，非数字直接 return。 */
        if (key == "gift.foe" || key == "gift.foe.attach" || key == "gift.foeattach")
        {
            _giftFoeAttach = IsOn(val);
            return;
        }

        if (key.StartsWith("gift."))
        {
            var seg = key.Split('.');
            // gift.饰品ID=1 塞给我方；gift.饰品ID.lv=0/1/2 是升级档（无 / ＋ / ＋＋）；gift.饰品ID.name= 仅是显示名，忽略
            int gid;
            if (seg.Length < 2 || !int.TryParse(seg[1].Trim(), out gid) || gid <= 0) return;

            if (seg.Length == 2)
            {
                if (val.Length == 0 || val == "0" || !IsOn(val)) { _gift.Remove(gid); return; }
                if (!_gift.ContainsKey(gid)) _gift[gid] = 0;
                return;
            }

            if (seg[2] == "lv" || seg[2] == "level" || seg[2] == "up")
            {
                int lv;
                if (!int.TryParse(val, out lv)) return;
                if (lv < 0) lv = 0;
                if (lv > GiftLevelMax) lv = GiftLevelMax;
                if (!_gift.ContainsKey(gid)) _gift[gid] = 0;
                _gift[gid] = lv;
                return;
            }
            return;
        }

        if (key.StartsWith("custom."))
        {
            var seg = key.Split('.');
            if (seg.Length < 3) return;
            int tier = TierIndex(seg[2]);
            if (tier < 0) return;
            int kw = BoostDot.KeywordValue(seg[1]);
            if (kw < 0) return;
            int[] arr;
            if (!_custom.TryGetValue(kw, out arr))
            {
                arr = new[] { CapUnset, CapUnset, CapUnset };
                _custom[kw] = arr;
            }
            arr[tier] = ParseCapValue(val);
            return;
        }
    }

    /// <summary>旧格式（player=/enemy= 里列效果名）迁移到新的三档上限表</summary>
    private static void ApplyLegacyEffect(int tier, string effect, bool scopeAll)
    {
        switch (effect)
        {
            case EffectDotStack:
                _cap[tier, 0] = 0;
                if (scopeAll) _cap[tier, 3] = 0;
                break;
            case EffectDotTurn:
                _turn[tier, 0] = true;
                if (scopeAll) _turn[tier, 3] = true;
                break;
            case EffectBreathStack: _cap[tier, 1] = 0; break;
            case EffectBreathTurn: _turn[tier, 1] = true; break;
            case EffectChargeStack: _cap[tier, 2] = 0; break;
            case EffectChargeTurn: _turn[tier, 2] = true; break;
        }
    }

    private static int ParseCapValue(string val)
    {
        string v = (val ?? "").Trim().ToLowerInvariant();
        if (v.Length == 0) return CapUnset;
        if (v == "-1" || v == "off" || v == "none" || v == "不干预" || v == "默认") return CapUnset;
        if (v == "0" || v == "inf" || v == "无上限" || v == "unlimited") return 0;
        int n;
        if (int.TryParse(v, out n)) return n >= 0 ? n : CapUnset;
        return CapUnset;
    }

    private static bool IsOn(string val)
    {
        return string.Equals(val, "all", StringComparison.OrdinalIgnoreCase)
               || string.Equals(val, "1", StringComparison.Ordinal)
               || string.Equals(val, "true", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 名单解析：只按逗号/竖线切分。**不能按空格切** —— 单位名与人格名普遍含空格
    /// （如「中指 父辈 - 马蒂亚斯」），按空格切会把一个名字切成一堆碎片，
    /// 存盘后既对不上号、战斗中也不再命中白名单。
    /// </summary>
    private static void ParseIds(string csv, HashSet<string> target)
    {
        if (string.IsNullOrEmpty(csv)) return;
        foreach (var part in csv.Split(new[] { ',', '|', '，', '｜' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var s = CleanName(part);
            if (s.Length > 0) target.Add(s);
        }
    }

    /// <summary>名字净化：折掉换行/制表（换行会写坏配置文件的行结构）与内部分隔符，两端去空白</summary>
    internal static string CleanName(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (ch == '\r' || ch == '\n' || ch == '\t') { sb.Append(' '); continue; }
            if (ch == ',' || ch == '|' || ch == '，' || ch == '｜') { sb.Append(' '); continue; }
            sb.Append(ch);
        }
        return sb.ToString().Trim();
    }

    /// <summary>名字比对键：抹掉空白与常见分隔符号后的大小写无关串，用于白名单兜底匹配</summary>
    internal static string NameKey(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw)
        {
            if (char.IsWhiteSpace(ch)) continue;
            switch (ch)
            {
                case '-': case '—': case '–': case '－': case '_': case '·': case '•':
                case ':': case '：': case '・': case '|': case '｜': case ',': case '，':
                    continue;
            }
            sb.Append(ch);
        }
        return sb.ToString().ToLowerInvariant();
    }

    private static HashSet<string> ParseIdSet(string csv)
    {
        var set = new HashSet<string>();
        ParseIds(csv, set);
        return set;
    }

    /// <summary>持久化层双向归一化：已见过的人名转 uid，未见过的 uid 转为对应名字；纯未知串保留原样。</summary>
    private static void NormalizeTarget(HashSet<string> target, Dictionary<int, string> seen)
    {
        if (target == null || target.Count == 0) return;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in target)
        {
            var t = CleanName(s);
            if (t.Length == 0) continue;
            int n;
            if (!int.TryParse(t, out n)) { names.Add(t); continue; }   // 非数字串直接作为名字保留
            string nm;
            if (seen.TryGetValue(n, out nm) && !string.IsNullOrEmpty(nm)) names.Add(CleanName(nm)); // 已见过 uid -> 名字
            else names.Add(t);                                     // 未见过的 uid / 未知数 -> 保持原样
        }
        RepairFragments(names, seen);
        target.Clear();
        foreach (var n in names) { var c = CleanName(n); if (c.Length > 0) target.Add(c); }
    }

    /// <summary>
    /// 修历史脏数据：旧版本按空格切名单，把「中指 父辈 - 马蒂亚斯」存成了
    /// 「中指/父辈/-/马蒂亚斯」这种碎片。这里把碎片按原顺序拼回去，
    /// 若能与某个已见名字的 NameKey 对上，就替换成正式名字，让老配置自愈。
    /// </summary>
    private static void RepairFragments(HashSet<string> names, Dictionary<int, string> seen)
    {
        if (names == null || names.Count < 2) return;
        // 只在全是碎片时尝试：任何一条本身已能对上已见名字，说明是多个目标，别硬拼
        var byKey = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in seen)
        {
            var nm = CleanName(kv.Value);
            if (nm.Length == 0) continue;
            var k = NameKey(nm);
            if (k.Length > 0 && !byKey.ContainsKey(k)) byKey[k] = nm;
        }
        if (byKey.Count == 0) return;
        foreach (var n in names)
        {
            if (byKey.ContainsKey(NameKey(n))) return;
        }
        var parts = new List<string>();
        int total = 0;
        foreach (var n in names)
        {
            var k = NameKey(n);
            if (k.Length == 0) continue;    // 纯符号碎片（「·」「-」）不占长度
            parts.Add(k);
            total += k.Length;
        }
        if (parts.Count == 0) return;
        // 顺序无关的拼接判据：碎片长度之和 == 目标名长度，且每条碎片都是目标名的子串
        string best = null;
        foreach (var kv in byKey)
        {
            if (kv.Key.Length != total) continue;
            bool all = true;
            for (int i = 0; i < parts.Count; i++)
            {
                if (kv.Key.IndexOf(parts[i], StringComparison.Ordinal) < 0) { all = false; break; }
            }
            if (all) { best = kv.Value; break; }
        }
        if (best != null)
        {
            names.Clear();
            names.Add(best);
        }
    }

    public static int CapIndex(string key)
    {
        switch ((key ?? "").Trim().ToLowerInvariant())
        {
            case "dot": case "dotstack": case "持续伤害": case "dot强度": return 0;
            case "breath": case "breathstack": case "呼吸": case "呼吸强度": return 1;
            case "charge": case "chargestack": case "充能": case "充能强度": return 2;
            case "other": case "all": case "rest": case "其余": case "其他": return 3;
            default: return -1;
        }
    }

    public static int TierIndex(string key)
    {
        switch ((key ?? "").Trim().ToLowerInvariant())
        {
            case "me": case "player": case "ally": case "我方": case "玩家方": return TierMe;
            case "foe": case "enemy": case "敌方": return TierFoe;
            case "boss": case "elite": case "首领": return TierBoss;
            default: return -1;
        }
    }

    public static string TierKey(int tier)
    {
        return tier >= 0 && tier < TierCount ? TierKeys[tier] : TierKeys[TierMe];
    }

    public static int CapOf(int tier, int capIndex)
    {
        lock (Gate)
        {
            if (_hotkeyOff) return CapUnset;
            if (tier < 0 || tier >= TierCount) return CapUnset;
            if (capIndex < 0 || capIndex >= CapKeys.Length) return CapUnset;
            return _cap[tier, capIndex];
        }
    }

    public static bool TurnOn(int tier, int capIndex)
    {
        lock (Gate)
        {
            if (_hotkeyOff) return false;
            if (tier < 0 || tier >= TierCount) return false;
            if (capIndex < 0 || capIndex >= CapKeys.Length) return false;
            return _turn[tier, capIndex];
        }
    }

    /// <summary>自定义 buff 上限：返回 &gt;=0 表示命中，-1 表示未配置</summary>
    public static int CustomOf(int tier, int keyword)
    {
        lock (Gate)
        {
            if (_hotkeyOff) return CapUnset;
            int[] arr;
            if (!_custom.TryGetValue(keyword, out arr)) return CapUnset;
            if (tier < 0 || tier >= TierCount) return CapUnset;
            return arr[tier];
        }
    }

    private static string Normalize(string raw)
    {
        switch ((raw ?? "").Trim().ToLowerInvariant())
        {
            case "coin": case "coinscale": case "硬币": return EffectCoin;
            case "hp": case "血量": return EffectHp;
            case "power": case "base": case "基础": case "威力": return EffectPower;
            case "dotstack": case "dot": case "强度": case "强度无上限": return EffectDotStack;
            case "dotturn": case "turn": case "层数": case "层数不消耗": return EffectDotTurn;
            case "breathstack": case "呼吸强度": case "呼吸无上限": return EffectBreathStack;
            case "breathturn": case "呼吸层数": case "呼吸不消耗": return EffectBreathTurn;
            case "chargestack": case "充能强度": case "充能无上限": return EffectChargeStack;
            case "chargeturn": case "充能层数": case "充能不消耗": return EffectChargeTurn;
            default: return null;
        }
    }

    private static void LoadSeen(string path, Dictionary<int, string> target)
    {
        try
        {
            target.Clear();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            foreach (var raw in File.ReadAllLines(path))
            {
                string line = (raw ?? "").Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                if (!int.TryParse(line.Substring(0, eq).Trim(), out int uid) || uid <= 0) continue;
                string name = line.Substring(eq + 1).Trim();
                if (name.Length == 0) name = uid.ToString();
                target[uid] = name;
            }
        }
        catch { }
    }

    private static void SaveSeen(string path, Dictionary<int, string> source)
    {
        try
        {
            if (string.IsNullOrEmpty(path)) return;
            var sb = new StringBuilder();
            sb.AppendLine("# MirrorBoost 见过的单位：unitId=名字（自动生成，可手动编辑）");
            foreach (var kv in source) sb.AppendLine(kv.Key + "=" + kv.Value);
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        }
        catch { }
    }

    /// <summary>记录一次实际出场的单位，供配置台列出。faction: 0=玩家方 1=敌方</summary>
    public static void RecordSeen(int faction, int unitId, string name, bool isBoss = false)
    {
        if (unitId <= 0) return;
        lock (Gate)
        {
            if (faction != 0 && isBoss) _bossSeen.Add(unitId);
            var map = faction == 0 ? _seen : _foesSeen;
            string old;
            bool exists = map.TryGetValue(unitId, out old);
            string useName = string.IsNullOrEmpty(name) ? (exists ? old : "") : CleanName(name);
            if (useName.Length == 0) useName = unitId.ToString();
            if (exists && string.Equals(old, useName, StringComparison.Ordinal)) return;
            map[unitId] = useName;
            SaveSeen(faction == 0 ? SeenPath : FoeSeenPath, map);
        }
    }

    public static void RecordSeen(int unitId, string name)
    {
        RecordSeen(0, unitId, name);
    }

    /// <summary>按显示名查 unitId：先精确匹配，失败则模糊匹配（含名/别名/简称），找不到返回 -1</summary>
    public static int UnitIdOfName(string name)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        var s = name.Trim();
        lock (Gate)
        {
            foreach (var kv in _seen) { if (string.Equals(kv.Value, s, StringComparison.Ordinal)) return kv.Key; } // 精确
            foreach (var kv in _seen) { if ((kv.Value + " " + kv.Key).IndexOf(s, StringComparison.OrdinalIgnoreCase) >= 0) return kv.Key; } // 含名/含id的模糊
        }
        return -1;
    }

    /// <summary>按 unitId 查显示名，取不到返回空串</summary>
    public static string NameOfUnitId(int uid)
    {
        lock (Gate)
        {
            string n;
            if (_seen.TryGetValue(uid, out n)) return n;
            if (_foesSeen.TryGetValue(uid, out n)) return n;
        }
        return "";
    }

    /// <summary>
    /// 配置台「清空列表」用：只清 BOSS 档上限，三档都空了的条目直接删掉。
    /// 其它档（我方 / 敌方）设置不动。返回删掉的条目数。
    /// </summary>
    public static int PurgeBossCustom()
    {
        lock (Gate)
        {
            var dead = new List<int>();
            foreach (var kv in _custom)
            {
                var arr = kv.Value;
                if (arr != null && arr.Length > TierBoss) arr[TierBoss] = CapUnset;
                bool empty = true;
                if (arr != null)
                {
                    for (int t = 0; t < TierCount; t++)
                    {
                        if (arr[t] != CapUnset) { empty = false; break; }
                    }
                }
                if (empty) dead.Add(kv.Key);
            }
            for (int i = 0; i < dead.Count; i++) _custom.Remove(dead[i]);
            Save();
            return dead.Count;
        }
    }

    /// <summary>
    /// 配置台「我方被动 · 清空列表」用：把挂上的被动连同每行指定的人格一起清掉。
    /// 返回清掉的条数。
    /// </summary>
    public static int PurgePassive()
    {
        lock (Gate)
        {
            int n = _passive.Count;
            _passive.Clear();
            _passivePersons.Clear();
            /* 清空即停止自动采集：否则下一场战斗回采又把被动写回来 */
            _passiveScan = false;
            Save();
            return n;
        }
    }

    /// <summary>配置台「给饰品 · 清空」用：把勾上的饰品全部清掉，返回清掉的条数</summary>
    public static int PurgeGift()
    {
        lock (Gate)
        {
            int n = _gift.Count;
            _gift.Clear();
            Save();
            return n;
        }
    }

    /// <summary>我方饰品 ID 快照（给饰品的补丁每回合读这份）</summary>
    public static int[] GiftSnapshot()
    {
        lock (Gate) return new List<int>(_gift.Keys).ToArray();
    }

    /// <summary>我方饰品 ID + 升级档快照（档位 0=原样 / 1=＋ / 2=＋＋）</summary>
    /// <summary>敌方单位是否也接原生饰品能力（默认 true）</summary>
    internal static bool GiftFoeAttach { get { return _giftFoeAttach; } }

    public static List<KeyValuePair<int, int>> GiftLevelSnapshot()
    {
        lock (Gate) return new List<KeyValuePair<int, int>>(_gift);
    }

    /// <summary>某件饰品是否在勾选列表里</summary>
    public static bool GiftWanted(int giftId)
    {
        lock (Gate) return _gift.ContainsKey(giftId);
    }

    private static string BuildFileText()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# MirrorBoost 设置（配置台会自动维护，也可手动编辑）");
        sb.AppendLine("# 倍率：player=我方阵营0, enemy=敌方阵营1，可填 coin,hp,power");
        sb.AppendLine("# buff 上限：cap.档.类别=数值   档=me/foe/boss，类别=dot/breath/charge/other");
        sb.AppendLine("#   数值 -1=不干预（原版上限），0=无上限，N=上限固定为 N");
        sb.AppendLine("# 层数不消耗：turn.档=dot,breath,charge,other");
        sb.AppendLine("# 自定义 buff：custom.关键字.档=数值（关键字可为数字或枚举名，优先于类别）");
        sb.AppendLine("# persons=我方生效人格名字（空=整队）；foes=敌方生效单位名字（空=全部敌方）");
        sb.AppendLine("#   注意：配置台勾选时按名字记名，插件载入时会把已见过的人名转回 uid");
        sb.AppendLine("# 对面伤害弱化：weak.foe=百分比 / weak.boss=百分比（100=不变，30=只吃 30% 伤害，-1=不干预）");
        sb.AppendLine("# 敌方苦难：suffer.on=1 开启（镜牢苦难那套维度搬到敌方身上）");
        sb.AppendLine("#   等级/威力：suffer.atk / suffer.def / suffer.clash / suffer.final = 敌方攻击等级 / 防御等级 / 拼点威力 / 最终威力 +N（0=不干预）");
        sb.AppendLine("#   受到伤害：suffer.taken = 敌方打我方时的伤害百分比（100=不变，125=+25%）；仅在战斗内生效，退出战斗即恢复（配置台已隐藏，仅兼容旧配置）");
        sb.AppendLine("#   敌方减伤：suffer.dr = 我方打敌方时的伤害百分比（100=不变，80=敌方受到的伤害降到 80%，即减伤 20%），与 foe/boss 档位无关，仅在战斗内生效");
        sb.AppendLine("#   体力/伤害：suffer.foe.hp / suffer.boss.hp = 敌方体力上限百分比（125=+25%），suffer.foe.dmg / suffer.boss.dmg = 敌方技能伤害百分比（120=+20%），100=不干预");
        sb.AppendLine("# 我方常驻 buff：keep.关键字=层数（关键字可为数字或枚举名，每回合补满并锁住不掉层）");
        sb.AppendLine("#   单条指定人格：keep.关键字.persons=A,B 只对这几位生效（留空/不写=沿用上面的 persons 白名单）");
        sb.AppendLine("# 挑战模式：challenge=1 时倍率效果反向（player= 作用到敌方、enemy= 作用到我方，白名单随之反向）");
        sb.AppendLine("# 我方饰品：gift.饰品ID=1（进战斗 / 波次开始时把这件 E.G.O 饰品塞给我方）");
        sb.AppendLine("#   升级档：gift.饰品ID.lv=0/1/2（0=原样，1=＋，2=＋＋，只对能升级的饰品生效）");
        sb.AppendLine("#   敌方接线：gift.foe.attach=1（默认开，敌方单位也接原生饰品能力；否则「饰品给敌方的效果」整块缺失，设 0 关闭）");
        sb.AppendLine("# dot 施加翻倍：dot.double=1（我方给敌方施加 dot 时层数 ×2）");
        sb.AppendLine("# 等级上限：level.cap=N（人格等级上限放开 N 级，缘分残片这类「给等级」的饰品才能突破上限，0=不干预，默认 30）");
        sb.AppendLine("# 热键总开关：hotkey.off=1 表示所有强化已由热键关闭（全部放行、不改数值），改回 0 即恢复");
        sb.Append(DumpLines());
        return sb.ToString();
    }

    private static void Save()
    {
        try
        {
            if (string.IsNullOrEmpty(FilePath)) return;
            File.WriteAllText(FilePath, BuildFileText(), Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning($"[MirrorBoost] 配置保存失败: {ex.Message}");
        }
    }

    /// <summary>名字集合序列化：逐条净化后逗号拼接，避免换行/逗号把配置行写坏</summary>
    private static string JoinNames(HashSet<string> set)
    {
        if (set == null || set.Count == 0) return "";
        var list = new List<string>();
        foreach (var s in set)
        {
            var c = CleanName(s);
            if (c.Length > 0) list.Add(c);
        }
        return string.Join(",", list);
    }

    /// <summary>苦难等级/威力：LvUnset 落盘成 0（0 表示不干预，负数表示下调）</summary>
    private static int ZeroIfUnset(int v)
    {
        return v == CapUnset ? 0 : v;
    }

    /// <summary>等级/威力四项的不干预哨兵归一为 0（配置台回读用）</summary>
    private static int ZeroIfLvUnset(int v)
    {
        return v == LvUnset ? 0 : v;
    }

    /// <summary>当前配置序列化为 key=value 行（配置台回读用）</summary>
    public static string DumpLines()
    {
        lock (Gate)
        {
            var sb = new StringBuilder();
            sb.AppendLine("player=" + string.Join(",", _player));
            sb.AppendLine("enemy=" + string.Join(",", _enemy));
            sb.AppendLine("persons=" + JoinNames(_persons));
            sb.AppendLine("foes=" + JoinNames(_foes));

            for (int t = 0; t < TierCount; t++)
            {
                for (int i = 0; i < CapKeys.Length; i++)
                {
                    sb.AppendLine("cap." + TierKeys[t] + "." + CapKeys[i] + "=" + _cap[t, i]);
                }
            }

            for (int t = 0; t < TierCount; t++)
            {
                var list = new List<string>();
                for (int i = 0; i < CapKeys.Length; i++) if (_turn[t, i]) list.Add(CapKeys[i]);
                sb.AppendLine("turn." + TierKeys[t] + "=" + string.Join(",", list));
            }

            foreach (var kv in _custom)
            {
                sb.AppendLine("custom." + kv.Key + ".name=" + BoostDot.KeywordName(kv.Key));
                for (int t = 0; t < TierCount; t++)
                {
                    sb.AppendLine("custom." + kv.Key + "." + TierKeys[t] + "=" + kv.Value[t]);
                }
            }

            sb.AppendLine("weak.foe=" + _weak[TierFoe]);
            sb.AppendLine("weak.boss=" + _weak[TierBoss]);
            sb.AppendLine("suffer.on=" + (_sufferOn ? 1 : 0));
            sb.AppendLine("suffer.atk=" + ZeroIfLvUnset(_sufferAtk));
            sb.AppendLine("suffer.def=" + ZeroIfLvUnset(_sufferDef));
            sb.AppendLine("suffer.clash=" + ZeroIfLvUnset(_sufferClash));
            sb.AppendLine("suffer.final=" + ZeroIfLvUnset(_sufferFinal));
            sb.AppendLine("suffer.taken=" + (_sufferTaken == CapUnset ? 100 : _sufferTaken));
            sb.AppendLine("suffer.dr=" + (_sufferDr == CapUnset ? 100 : _sufferDr));
            sb.AppendLine("suffer.foe.hp=" + _sufferHp[TierFoe]);
            sb.AppendLine("suffer.boss.hp=" + _sufferHp[TierBoss]);
            sb.AppendLine("suffer.foe.dmg=" + _sufferDmg[TierFoe]);
            sb.AppendLine("suffer.boss.dmg=" + _sufferDmg[TierBoss]);
            sb.AppendLine("bosses=" + SortedCsvStr(_bosses));
            sb.AppendLine("passive.scan=" + (_passiveScan ? 1 : 0));
            sb.AppendLine("passive.deps=" + (_passiveDeps ? 1 : 0));
            if (_passiveDepsStack != 1) sb.AppendLine("passive.deps.stack=" + PassiveDepsStack);
            foreach (var kind in ScopeKinds)
            {
                HashSet<string> meSet, foeSet;
                if (_scopePersons.TryGetValue(kind, out meSet))
                    sb.AppendLine("scope." + kind + ".persons=" + SortedCsvStr(meSet));
                if (_scopeFoes.TryGetValue(kind, out foeSet))
                    sb.AppendLine("scope." + kind + ".foes=" + SortedCsvStr(foeSet));
            }

            var keepKeys = new List<int>(_keep.Keys);
            keepKeys.Sort();
            foreach (var kw in keepKeys)
            {
                sb.AppendLine("keep." + kw + ".name=" + BoostDot.KeywordName(kw));
                sb.AppendLine("keep." + kw + "=" + _keep[kw]);
                HashSet<string> kp;
                if (_keepPersons.TryGetValue(kw, out kp) && kp != null && kp.Count > 0)
                    sb.AppendLine("keep." + kw + ".persons=" + SortedCsvStr(kp));
            }

            var passiveIds = new List<int>(_passive);
            passiveIds.Sort();
            foreach (var pid in passiveIds)
            {
                sb.AppendLine("passive." + pid + "=1");
                HashSet<string> pp;
                if (_passivePersons.TryGetValue(pid, out pp) && pp != null && pp.Count > 0)
                    sb.AppendLine("passive." + pid + ".persons=" + SortedCsvStr(pp));
            }

            var giftIds = new List<int>(_gift.Keys);
            giftIds.Sort();
            foreach (var gid in giftIds)
            {
                sb.AppendLine("gift." + gid + "=1");
                int lv;
                if (_gift.TryGetValue(gid, out lv) && lv > 0)
                    sb.AppendLine("gift." + gid + ".lv=" + (lv > GiftLevelMax ? GiftLevelMax : lv));
            }

            sb.AppendLine("gift.foe.attach=" + (_giftFoeAttach ? 1 : 0));

            sb.AppendLine("dot.double=" + (_dotDouble ? 1 : 0));
            sb.AppendLine("level.cap=" + _levelCapAdd);
            sb.AppendLine("challenge=" + (_challenge ? 1 : 0));
            sb.AppendLine("hotkey.off=" + (_hotkeyOff ? 1 : 0));
            sb.AppendLine("rewrite.on=" + (_rewriteOn ? 1 : 0));
            return sb.ToString();
        }
    }

    public static string PlayerCsv()
    {
        lock (Gate) return string.Join(",", _player);
    }

    public static string EnemyCsv()
    {
        lock (Gate) return string.Join(",", _enemy);
    }

    public static string PersonsCsv()
    {
        lock (Gate) return string.Join(",", _persons);
    }

    public static string FoesCsv()
    {
        lock (Gate) return string.Join(",", _foes);
    }

    /// <summary>人格白名单快照（空集合表示整队生效）</summary>
    public static HashSet<string> PersonsSnapshot()
    {
        lock (Gate) return new HashSet<string>(_persons);
    }

    /// <summary>敌方白名单快照（空集合表示全部敌方生效）</summary>
    public static HashSet<string> FoesSnapshot()
    {
        lock (Gate) return new HashSet<string>(_foes);
    }

    /// <summary>玩家方人格名字是否命中人格白名单（空=全部命中）</summary>
    public static bool PersonAllowed(string personName)
    {
        lock (Gate)
        {
            if (_persons.Count == 0) return true;
            if (_persons.Contains(personName)) return true;
            return KeyHit(_persons, personName);
        }
    }

    /// <summary>敌方单位名字是否命中敌方白名单（空=全部命中）</summary>
    public static bool FoeAllowed(string foeName)
    {
        lock (Gate)
        {
            if (_foes.Count == 0) return true;
            if (_foes.Contains(foeName)) return true;
            return KeyHit(_foes, foeName);
        }
    }

    /// <summary>BOSS 名字是否命中 BOSS 白名单（空=所有 BOSS 都吃 BOSS 档；非空时名单外 BOSS 退回普通敌方档）</summary>
    public static bool BossAllowed(string bossName)
    {
        lock (Gate)
        {
            if (_bosses.Count == 0) return true;
            if (_bosses.Contains(bossName)) return true;
            return KeyHit(_bosses, bossName);
        }
    }

    /// <summary>BOSS 白名单快照</summary>
    public static HashSet<string> BossesSnapshot()
    {
        lock (Gate) return new HashSet<string>(_bosses);
    }

    /// <summary>
    /// 兜底匹配：抹掉空白与符号后比对。防止配置里存的名字和运行时显示名
    /// 在空格/连字符/标点上有一点点差异就整条白名单失效。
    /// </summary>
    private static bool KeyHit(HashSet<string> set, string name)
    {
        var key = NameKey(name);
        if (key.Length == 0) return false;
        foreach (var s in set)
        {
            if (NameKey(s) == key) return true;
        }
        return false;
    }

    /// <summary>按阵营校验白名单命中（传入单位显示名）</summary>
    public static bool Allowed(int faction, string name)
    {
        return faction == 0 ? PersonAllowed(name) : FoeAllowed(name);
    }

    /// <summary>
    /// 按效果类别校验生效范围，kind = buff / hp / power / coin。
    /// 这一类单独配了名单（scope.kind.*）就只认这份名单，名单为空 = 该侧全体；
    /// 没单独配就沿用全局 persons / foes 白名单。
    /// </summary>
    public static bool AllowedFor(int faction, string name, string kind)
    {
        if (string.IsNullOrEmpty(kind)) return Allowed(faction, name);
        lock (Gate)
        {
            HashSet<string> set;
            var dict = faction == 0 ? _scopePersons : _scopeFoes;
            if (dict.TryGetValue(kind, out set))
            {
                if (set == null || set.Count == 0) return true;
                if (set.Contains(name)) return true;
                return KeyHit(set, name);
            }
            var global = faction == 0 ? _persons : _foes;
            if (global.Count == 0) return true;
            if (global.Contains(name)) return true;
            return KeyHit(global, name);
        }
    }

    /// <summary>某一类效果是否单独配过范围（配置台显示「跟随全局 / 全体 / 名单」用）</summary>
    public static bool HasScope(int faction, string kind, out string[] names)
    {
        names = new string[0];
        if (string.IsNullOrEmpty(kind)) return false;
        lock (Gate)
        {
            HashSet<string> set;
            var dict = faction == 0 ? _scopePersons : _scopeFoes;
            if (!dict.TryGetValue(kind, out set)) return false;
            if (set != null && set.Count > 0)
            {
                var arr = set.ToList();
                arr.Sort();
                names = arr.ToArray();
            }
            return true;
        }
    }

    /// <summary>配置台用：已见玩家方人格的 [{id,name}] 快照</summary>
    public static List<KeyValuePair<int, string>> SeenSnapshot()
    {
        return Snapshot(_seen);
    }

    /// <summary>配置台用：已见敌方单位的 [{id,name}] 快照</summary>
    public static List<KeyValuePair<int, string>> FoeSeenSnapshot()
    {
        return Snapshot(_foesSeen);
    }

    /// <summary>配置台用：本场识别到的 BOSS 单位（敌方阵营，按 BOSS 判定规则识别）</summary>
    public static List<KeyValuePair<int, string>> BossSeenSnapshot()
    {
        lock (Gate)
        {
            var list = new List<KeyValuePair<int, string>>();
            foreach (var id in _bossSeen)
            {
                string name;
                if (!_foesSeen.TryGetValue(id, out name) || string.IsNullOrEmpty(name)) name = id.ToString();
                list.Add(new KeyValuePair<int, string>(id, name));
            }
            list.Sort((a, b) => a.Key.CompareTo(b.Key));
            return list;
        }
    }

    private static List<KeyValuePair<int, string>> Snapshot(Dictionary<int, string> source)
    {
        lock (Gate)
        {
            var list = new List<KeyValuePair<int, string>>();
            foreach (var kv in source) list.Add(kv);
            list.Sort((a, b) => a.Key.CompareTo(b.Key));
            return list;
        }
    }

    /// <summary>对面伤害弱化：返回伤害保留百分比（0-100），CapUnset=-1 表示不干预</summary>
    public static int WeakOf(int tier)
    {
        lock (Gate)
        {
            if (_hotkeyOff) return CapUnset;
            if (tier < 0 || tier >= TierCount) return CapUnset;
            return _weak[tier];
        }
    }

    /// <summary>敌方苦难总开关（热键关闭时一并失效）</summary>
    public static bool SufferOn
    {
        get { lock (Gate) return !_hotkeyOff && _sufferOn; }
    }

    /// <summary>敌方苦难：体力上限百分比（100=不变，125=+25%），CapUnset 表示不干预</summary>
    public static int SufferHpOf(int tier)
    {
        lock (Gate)
        {
            if (_hotkeyOff || !_sufferOn) return CapUnset;
            if (tier < 0 || tier >= TierCount) return CapUnset;
            return _sufferHp[tier];
        }
    }

    /// <summary>敌方苦难：技能伤害百分比（120=+20%），CapUnset 表示不干预</summary>
    public static int SufferDmgOf(int tier)
    {
        lock (Gate)
        {
            if (_hotkeyOff || !_sufferOn) return CapUnset;
            if (tier < 0 || tier >= TierCount) return CapUnset;
            return _sufferDmg[tier];
        }
    }

    /// <summary>苦难维度：0=攻击等级 1=防御等级 2=拼点威力 3=最终威力，返回要叠加的等级/威力（0=不干预）</summary>
    public static int SufferLevelOf(int which)
    {
        lock (Gate)
        {
            if (_hotkeyOff || !_sufferOn) return 0;
            int v;
            switch (which)
            {
                case 0: v = _sufferAtk; break;
                case 1: v = _sufferDef; break;
                case 2: v = _sufferClash; break;
                case 3: v = _sufferFinal; break;
                default: return 0;
            }
            return v == LvUnset ? 0 : v;
        }
    }

    /// <summary>苦难·受到伤害百分比（100=不变），CapUnset 时返回 100</summary>
    public static int SufferTakenPct
    {
        get
        {
            lock (Gate)
            {
                if (_hotkeyOff || !_sufferOn) return 100;
                return _sufferTaken == CapUnset ? 100 : _sufferTaken;
            }
        }
    }

    /// <summary>苦难·敌方减伤百分比（100=不变，80=敌方受到的伤害降到 80%），CapUnset 时返回 100</summary>
    public static int SufferDrPct
    {
        get
        {
            lock (Gate)
            {
                if (_hotkeyOff || !_sufferOn) return 100;
                return _sufferDr == CapUnset ? 100 : _sufferDr;
            }
        }
    }

    /// <summary>我方常驻 buff 的目标层数，未配置返回 0</summary>
    public static int KeepOf(int keyword)
    {
        lock (Gate)
        {
            if (_hotkeyOff) return 0;
            int v;
            return _keep.TryGetValue(keyword, out v) ? v : 0;
        }
    }

    /// <summary>常驻 buff 表快照：关键字 -> 目标层数</summary>
    public static Dictionary<int, int> KeepSnapshot()
    {
        lock (Gate) return new Dictionary<int, int>(_keep);
    }

    /// <summary>常驻 buff 指定人格快照：关键字 -> 人格名字列表（空数组 = 沿用全局 persons）</summary>
    public static Dictionary<int, string[]> KeepPersonsSnapshot()
    {
        lock (Gate)
        {
            var map = new Dictionary<int, string[]>(_keepPersons.Count);
            foreach (var kv in _keepPersons)
            {
                var arr = kv.Value.ToList();
                arr.Sort();
                map[kv.Key] = arr.ToArray();
            }
            return map;
        }
    }

    /// <summary>
    /// 某条常驻 buff 是否对该单位生效：
    /// 配了 keep.关键字.persons 就只认这份名单，留空/缺省时沿用全局 persons 白名单结果（globalPass）。
    /// </summary>
    public static bool KeepPersonAllowed(int keyword, string personName, bool globalPass)
    {
        lock (Gate)
        {
            HashSet<string> set;
            if (_keepPersons.TryGetValue(keyword, out set) && set != null && set.Count > 0)
                return set.Contains(personName) || KeyHit(set, personName);
            return globalPass;
        }
    }

    /// <summary>我方被动 ID 快照（配置台勾选的被动）</summary>
    public static int[] PassiveSnapshot()
    {
        lock (Gate) return _passive.ToArray();
    }

    /// <summary>
    /// 某条我方被动是否对该单位生效：
    /// 配了 passive.被动ID.persons 就只认这份名单，留空/缺省时沿用全局 persons 白名单结果（globalPass）。
    /// </summary>
    public static bool PassiveAllowed(int passiveId, string personName, bool globalPass)
    {
        lock (Gate)
        {
            HashSet<string> set;
            if (_passivePersons.TryGetValue(passiveId, out set) && set != null && set.Count > 0)
                return set.Contains(personName) || KeyHit(set, personName);
            return globalPass;
        }
    }

    private static string SortedCsvStr(HashSet<string> source)
    {
        var list = new List<string>();
        foreach (var s in source)
        {
            var c = CleanName(s);
            if (c.Length > 0) list.Add(c);
        }
        list.Sort();
        return string.Join(",", list);
    }

    /// <summary>阵营是否启用某倍率效果。faction: 0=玩家方 1=敌方</summary>
    public static bool Has(int faction, string effect)
    {
        lock (Gate)
        {
            if (_hotkeyOff) return false;
            var set = faction == 0 ? _player : _enemy;
            return set != null && set.Contains(effect);
        }
    }

    /* ---------------- 总开关 / 挑战模式 ---------------- */

    /// <summary>总开关是否启用（热键关闭后为 false，所有强化直接放行）</summary>
    public static bool Enabled
    {
        get { lock (Gate) return !_hotkeyOff; }
    }

    public static bool HotkeyOff
    {
        get { lock (Gate) return _hotkeyOff; }
    }

    /// <summary>挑战模式：true = 倍率效果反方向作用</summary>
    public static bool ChallengeFlip
    {
        get { lock (Gate) return _challenge; }
    }

    /// <summary>阵营映射：挑战模式下 0⇄1 反向，否则原样返回</summary>
    public static int FlipFaction(int faction)
    {
        lock (Gate)
        {
            if (!_challenge) return faction;
            if (faction == 0) return 1;
            if (faction == 1) return 0;
            return faction;
        }
    }

    /// <summary>热键切换总开关，返回切换后是否启用；状态写盘以便重启保持</summary>
    public static bool ToggleHotkey()
    {
        lock (Gate) _hotkeyOff = !_hotkeyOff;
        Save();
        return Enabled;
    }

    /// <summary>配置台用：直接设置总开关</summary>
    public static void SetHotkeyOff(bool off)
    {
        lock (Gate) _hotkeyOff = off;
        Save();
    }

    /// <summary>配置台用：直接设置挑战模式</summary>
    public static void SetChallenge(bool on)
    {
        lock (Gate) _challenge = on;
        Save();
    }

    /* ---------------- 配置预设 ---------------- */

    public static string PresetsDir
    {
        get { return Path.Combine(string.IsNullOrEmpty(ModDir) ? "" : ModDir, PresetDirName); }
    }

    private static void EnsurePresetDir()
    {
        try
        {
            string dir = PresetsDir;
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
        }
        catch { }
    }

    /// <summary>预设名合法性：不允许路径分隔符与常见非法字符</summary>
    public static bool IsValidPresetName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        string s = name.Trim();
        if (s.Length == 0 || s.Length > 40) return false;
        if (s == "." || s == "..") return false;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c < 32) return false;
            if ("\\/:*?\"<>|".IndexOf(c) >= 0) return false;
        }
        return true;
    }

    /// <summary>预设文件路径（名字非法返回空串）</summary>
    public static string PresetPath(string name)
    {
        if (!IsValidPresetName(name)) return "";
        return Path.Combine(PresetsDir, name.Trim() + ".txt");
    }

    /// <summary>预设列表（按名字排序）</summary>
    public static List<string> ListPresets()
    {
        var list = new List<string>();
        try
        {
            string dir = PresetsDir;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return list;
            foreach (var f in Directory.GetFiles(dir, "*.txt"))
            {
                string n = Path.GetFileNameWithoutExtension(f);
                if (IsValidPresetName(n) && list.IndexOf(n) < 0) list.Add(n);
            }
            list.Sort(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning($"[MirrorBoost] 预设列表读取失败: {ex.Message}");
        }
        return list;
    }

    /// <summary>把当前整套配置存成预设（内容与 boost_settings.txt 同格式）</summary>
    public static bool SavePreset(string name)
    {
        try
        {
            string path = PresetPath(name);
            if (path.Length == 0) return false;
            EnsurePresetDir();
            File.WriteAllText(path, StripHotkeyLine(BuildFileText()), Encoding.UTF8);
            Plugin.Logger?.LogInfo($"[MirrorBoost] 预设已保存 {name.Trim()}");
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning($"[MirrorBoost] 预设保存失败 {name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 预设里不写 hotkey.off：热键总开关是运行态开关，不该被「载入预设」悄悄改掉，
    /// 否则载入一份当时正好被热键关掉的预设会把所有强化一起关掉。
    /// </summary>
    private static string StripHotkeyLine(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder();
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            string line = (raw ?? "").Trim();
            if (line.StartsWith("hotkey.off", StringComparison.OrdinalIgnoreCase)) continue;
            sb.AppendLine(raw);
        }
        return sb.ToString();
    }

    /// <summary>载入预设：整套覆盖当前配置并写回 boost_settings.txt</summary>
    public static bool LoadPreset(string name)
    {
        try
        {
            string path = PresetPath(name);
            if (path.Length == 0 || !File.Exists(path)) return false;

            var lines = new List<string>();
            foreach (var raw in File.ReadAllLines(path))
            {
                string line = (raw ?? "").Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;
                lines.Add(line);
            }

            lock (Gate)
            {
                ResetTables();
                _player = new HashSet<string>(StringComparer.Ordinal);
                _enemy = new HashSet<string>(StringComparer.Ordinal);
                _persons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                _foes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                bool scopeAll = false;
                foreach (var line in lines)
                {
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    if (string.Equals(line.Substring(0, eq).Trim(), "dotscope", StringComparison.OrdinalIgnoreCase)
                        && IsOn(line.Substring(eq + 1).Trim())) scopeAll = true;
                }
                foreach (var line in lines) ConsumeLine(line, scopeAll);
                Save();
            }
            Plugin.Logger?.LogInfo($"[MirrorBoost] 预设已载入 {name.Trim()}");
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning($"[MirrorBoost] 预设载入失败 {name}: {ex.Message}");
            return false;
        }
    }

    public static bool DeletePreset(string name)
    {
        try
        {
            string path = PresetPath(name);
            if (path.Length == 0 || !File.Exists(path)) return false;
            File.Delete(path);
            Plugin.Logger?.LogInfo($"[MirrorBoost] 预设已删除 {name.Trim()}");
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogWarning($"[MirrorBoost] 预设删除失败 {name}: {ex.Message}");
            return false;
        }
    }
}
