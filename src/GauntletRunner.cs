using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Il2CppInterop.Runtime.InteropTypes;
using LimbusCompany.BattleLibrary.StartData;
using LimbusCompany.Logics.BattleLib;
using MainUI;
using UnityEngine;

namespace MirrorBoost;

/// <summary>
/// 连战直发器：配置台里勾选要打的连战节点（可少选、可调顺序），点「开始连战」后
/// 立刻用当前编队进战，多战合并成同一关卡的多个波次（waveList），
/// 打完第 N 波由游戏原生流程直接接第 N+1 波，队伍血量 / buff / 回合数延续。
/// </summary>
internal static class GauntletRunner
{
    /// <summary>连战 mod 目录名（位于 Lethe\mods 下）</summary>
    internal const string ModFolderName = "MarvisFingerGauntlet";

    private static readonly object _sync = new object();
    private static int[] _requested;
    private static int[] _requestedCounts;

    /// <summary>每波自选敌人（编码串 "id x 数量 x 等级 x 同步阶,id x 数量"），空串 = 用节点默认单位</summary>
    private static string[] _requestedUnits;

    /// <summary>每波指定站位（enemyPositionID），0 / 缺省 = 用节点原生站位</summary>
    private static int[] _requestedPos;

    private static string _status = "待命";

    /// <summary>本次连战每一波的自选上场人数（与 _waveStages 一一对应）</summary>
    private static int[] _waveCounts;

    /// <summary>本次连战实际进战的关卡列表（按波次顺序）</summary>
    private static int[] _waveStages;

    /// <summary>本次连战使用的编队（用于波间补人）</summary>
    private static PlayerUnitFormation _formation;

    /// <summary>已处理过人数的波次索引，避免同波重复调整</summary>
    private static int _appliedWave = -1;

    /// <summary>是否在大厅（由 LobbyUIPresenter.Initialize / EnterStageWithoutPartData 维护）</summary>
    internal static bool InLobby;

    /// <summary>是否已发出进战请求、尚未结束</summary>
    internal static bool Busy;

    internal static string StatusText
    {
        get { lock (_sync) { return _status; } }
    }

    internal static void SetStatus(string text)
    {
        lock (_sync) { _status = text ?? ""; }
        try { Plugin.Logger?.LogInfo("[MirrorBoost][gauntlet] " + text); } catch { }
    }

    /// <summary>后台线程（HTTP）投递开战请求，主线程 Tick 消费</summary>
    internal static void Request(int[] stages, int[] counts)
    {
        Request(stages, counts, null, null);
    }

    /// <summary>开战请求：stages 为波次顺序，counts 为我方上场人数，waveUnits 为每波自选敌人（可空）</summary>
    internal static void Request(int[] stages, int[] counts, string[] waveUnits)
    {
        Request(stages, counts, waveUnits, null);
    }

    /// <summary>
    /// 开战请求（完整版）：
    /// waveUnits 每波自选敌人编码串，wavePos 每波指定站位 enemyPositionID（0 = 用节点原生站位）。
    /// </summary>
    internal static void Request(int[] stages, int[] counts, string[] waveUnits, int[] wavePos)
    {
        if (stages == null || stages.Length == 0)
        {
            SetStatus("未选择任何连战节点");
            return;
        }
        int[] use = NormalizeCounts(stages.Length, counts);
        lock (_sync)
        {
            _requested = (int[])stages.Clone();
            _requestedCounts = use;
            _requestedUnits = waveUnits;
            _requestedPos = wavePos;
        }
        var sb = new StringBuilder("已收到开战请求：");
        for (int i = 0; i < stages.Length; i++)
        {
            if (i > 0) sb.Append(" → ");
            sb.Append(stages[i]).Append('(').Append(use[i]).Append("人)");
            if (waveUnits != null && i < waveUnits.Length && !string.IsNullOrEmpty(waveUnits[i]))
                sb.Append("[自选敌人]");
            if (wavePos != null && i < wavePos.Length && wavePos[i] > 0)
                sb.Append("[站位").Append(wavePos[i]).Append(']');
        }
        SetStatus(sb.ToString());
    }

    /// <summary>把前端传来的人数数组规整成 1~7，长度对齐节点数（缺失按 7 人）</summary>
    private static int[] NormalizeCounts(int stageCount, int[] counts)
    {
        var r = new int[stageCount];
        for (int i = 0; i < stageCount; i++)
        {
            int c = (counts != null && i < counts.Length) ? counts[i] : 7;
            if (c < 1) c = 1;
            if (c > 7) c = 7;
            r[i] = c;
        }
        return r;
    }

    /// <summary>主线程每帧调用</summary>
    internal static void Tick()
    {
        int[] req;
        int[] reqCounts;
        string[] reqUnits;
        int[] reqPos;
        lock (_sync)
        {
            req = _requested;
            reqCounts = _requestedCounts;
            reqUnits = _requestedUnits;
            reqPos = _requestedPos;
            _requested = null;
            _requestedCounts = null;
            _requestedUnits = null;
            _requestedPos = null;
        }

        if (req != null)
        {
            try
            {
                Launch(req, reqCounts, reqUnits, reqPos);
            }
            catch (Exception ex)
            {
                Busy = false;
                SetStatus("开战失败：" + ex.Message);
                try { Plugin.Logger?.LogError("[MirrorBoost][gauntlet] launch error: " + ex); } catch { }
            }
        }

        PollWave();
    }

    internal static void OnStageEnd(bool win)
    {
        Busy = false;
        SetStatus(win ? "本场战斗结束（胜利）" : "本场战斗结束（未胜利）");
    }

    /// <summary>每帧检查当前波次，波次一变就按该波设定的人数调整上场队伍</summary>
    private static void PollWave()
    {
        if (!Busy) return;
        int[] counts = _waveCounts;
        if (counts == null || counts.Length == 0) return;

        int wave;
        try
        {
            StageController sc = Singleton<StageController>.Instance;
            if ((object)sc == null) return;
            wave = sc.GetCurrentWave();
        }
        catch
        {
            return;
        }

        if (wave < 0 || wave >= counts.Length) return;
        if (wave == _appliedWave) return;
        _appliedWave = wave;

        try
        {
            ApplyWaveCount(wave, counts[wave]);
        }
        catch (Exception ex)
        {
            SetStatus("第 " + (wave + 1) + " 波人数调整失败：" + ex.Message);
            try { Plugin.Logger?.LogError("[MirrorBoost][gauntlet] wave count error: " + ex); } catch { }
        }
    }

    /// <summary>把在场玩家单位数量调整到 target（多则撤退末位，少则从后备补人）</summary>
    private static void ApplyWaveCount(int wave, int target)
    {
        BattleObjectManager bom = SingletonBehavior<BattleObjectManager>.Instance;
        if ((UnityEngine.Object)(object)bom == (UnityEngine.Object)null) return;

        Il2CppSystem.Collections.Generic.List<BattleUnitModel> allies =
            bom.GetModelList(UNIT_FACTION.PLAYER, false);
        if (allies == null) return;

        var active = new List<BattleUnitModel>();
        for (int i = 0; i < allies.Count; i++)
        {
            BattleUnitModel u = allies[i];
            if ((object)u == null) continue;
            bool alive = true;
            try { alive = u.IsAliveOnBattleField(); } catch { }
            if (alive) active.Add(u);
        }

        int cur = active.Count;
        if (cur == target)
        {
            SetStatus("第 " + (wave + 1) + " 波：上场 " + cur + " 人（符合设定）");
            return;
        }

        if (cur > target)
        {
            int removed = 0;
            for (int i = cur - 1; i >= target; i--)
            {
                try
                {
                    bom.EnqueueRemoveUnitInstanceID(UNIT_FACTION.PLAYER, active[i].InstanceID, wave);
                    removed++;
                }
                catch (Exception ex)
                {
                    try { Plugin.Logger?.LogWarning("[MirrorBoost][gauntlet] 撤退单位失败: " + ex.Message); } catch { }
                }
            }
            SetStatus("第 " + (wave + 1) + " 波：上场 " + cur + " → " + target + " 人（撤下 " + removed + " 人）");
            return;
        }

        int added = AddBackUnits(bom, target - cur, wave);
        SetStatus("第 " + (wave + 1) + " 波：上场 " + cur + " → " + target + " 人（补上 " + added + " 人）");
    }

    /// <summary>人数被调大时，从后备队列拉人上场</summary>
    private static int AddBackUnits(BattleObjectManager bom, int need, int wave)
    {
        int added = 0;
        try
        {
            Il2CppSystem.Collections.Generic.List<BattleUnitModel> back =
                bom.GetBackUnitList(UNIT_FACTION.PLAYER, false, need);
            if (back == null) return 0;

            for (int i = 0; i < back.Count && added < need; i++)
            {
                BattleUnitModel u = back[i];
                if ((object)u == null) continue;
                try
                {
                    bom.AddUnit(u, 0, 0);
                    added++;
                }
                catch (Exception ex)
                {
                    try { Plugin.Logger?.LogWarning("[MirrorBoost][gauntlet] 补人失败: " + ex.Message); } catch { }
                }
            }
            try { bom.FlushAddUnitAllQueue(); } catch { }
        }
        catch (Exception ex)
        {
            try { Plugin.Logger?.LogWarning("[MirrorBoost][gauntlet] 取后备单位失败: " + ex.Message); } catch { }
        }
        return added;
    }

    private static void Launch(int[] stageIds, int[] counts, string[] waveUnits, int[] wavePos)
    {
        if (Busy)
        {
            SetStatus("上一场连战还在进行中，先打完或退出");
            return;
        }
        if (!InLobby)
        {
            SetStatus("请先回到大厅再点开始连战");
            return;
        }

        string encRoot = ResolveEncounterRoot();
        if (encRoot == null)
        {
            SetStatus("找不到 " + ModFolderName + "\\custom_encounters 目录");
            return;
        }

        var jsonList = new List<string>();
        var usedIds = new List<int>();
        foreach (int id in stageIds)
        {
            string file = FindEncounterFile(encRoot, id);
            if (file == null)
            {
                SetStatus("缺少连战节点 " + id + " 的 encounter.json");
                return;
            }
            jsonList.Add(File.ReadAllText(file, Encoding.UTF8));
            usedIds.Add(id);
        }

        string merged = BuildMultiWaveJson(jsonList, waveUnits, wavePos);
        StageStaticData stage = JsonUtility.FromJson<StageStaticData>(merged);
        if (stage == null)
        {
            SetStatus("关卡数据解析失败（waveList 合并出错）");
            return;
        }

        _confirmed = false;
        Busy = true;
        _waveStages = usedIds.ToArray();
        _waveCounts = NormalizeCounts(_waveStages.Length, counts);
        _formation = null;
        _appliedWave = -1;

        var sbText = new StringBuilder();
        for (int i = 0; i < _waveStages.Length; i++)
        {
            if (i > 0) sbText.Append(" → ");
            sbText.Append(_waveStages[i]).Append('(').Append(_waveCounts[i]).Append("人)");
        }
        string waveText = sbText.ToString();
        SetStatus("选好编队点确认进战：" + waveText + "（共 " + _waveStages.Length + " 波，每波人数按设定）");

        if (!OpenFormationPanel(stage))
        {
            SetStatus("编队面板不可用，改用当前编队进入连战：" + waveText);
            EnterBattleWithFormation(stage, BuildCurrentFormation());
        }
    }

    private static Il2CppSystem.Action<PlayerUnitFormation> _battleConfirmCb;
    private static Il2CppSystem.Action _battleCloseCb;
    private static bool _confirmed;

    /// <summary>
    /// 打开游戏原生编队选择面板（FormationUIPanel）：
    /// 玩家自行选人 → 点确认才进战；点关闭则放弃本次连战。
    /// </summary>
    private static bool OpenFormationPanel(StageStaticData stage)
    {
        try
        {
            UIController ui = SingletonBehavior<UIController>.Instance;
            if ((UnityEngine.Object)(object)ui == (UnityEngine.Object)null) return false;

            UIPanel rawPanel = ui.GetPanel(MAINUI_PANEL_TYPE.FORMATION);
            if ((UnityEngine.Object)(object)rawPanel == (UnityEngine.Object)null) return false;

            FormationUIPanel formationUI = ((Il2CppObjectBase)rawPanel).TryCast<FormationUIPanel>();
            if ((UnityEngine.Object)(object)formationUI == (UnityEngine.Object)null) return false;

            _battleConfirmCb = (Il2CppSystem.Action<PlayerUnitFormation>)(Action<PlayerUnitFormation>)delegate (PlayerUnitFormation chosen)
            {
                EnterBattleWithFormation(stage, chosen);
            };
            _battleCloseCb = (Il2CppSystem.Action)(Action)delegate
            {
                OnFormationPanelClosed();
            };

            FormationPanelConfirm confirm = FormationPanelConfirm.GetBattleConfirmData(_battleConfirmCb, true);
            var panelData = new StageBattleFormationPanelData(
                stage, ENTER_STAGE_TYPE.NORMAL_BATTLE, confirm, _battleCloseCb);

            formationUI.SetDataOpen(ui.GetCurrentPresenter(),
                ((Il2CppObjectBase)panelData).Cast<IFormationPanelData>());
            SetLowerControl(false);
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Logger?.LogError("[MirrorBoost][gauntlet] 打开编队面板失败: " + ex);
            return false;
        }
    }

    private static void OnFormationPanelClosed()
    {
        if (_confirmed) return;
        SetLowerControl(true);
        Busy = false;
        _battleConfirmCb = null;
        _battleCloseCb = null;
        SetStatus("已取消，未进入连战");
    }

    private static void EnterBattleWithFormation(StageStaticData stage, PlayerUnitFormation formation)
    {
        try
        {
            _confirmed = true;
            if (formation == null) formation = BuildCurrentFormation();
            _formation = formation;
            _appliedWave = -1;

            var unlocks = new Il2CppSystem.Collections.Generic.List<Server.AbnormalityUnlockInformationFormat>();
            var nodeInfo = new StageNodeIdInfo();
            nodeInfo.SetData(0, 0, 0, stage.ID, (Server.CLEARNODE_STATE)0);
            var startData = new StoryBattleStartData(
                ((Il2CppObjectBase)nodeInfo).Cast<ObjectPublicInNPIMInLFJKObInGNInUnique>(),
                (STAGE_TYPE)0);

            int waves = 0;
            try { waves = stage.GetMaxWaveCount(); } catch { }
            SetStatus("进入连战，共 " + waves + " 波");
            SetLowerControl(true);

            GlobalGameManager.Instance.EnterStageWithoutPartData(
                ((Il2CppObjectBase)startData).Cast<IBattleStartData>(),
                false,
                stage,
                (STAGE_TYPE)0,
                unlocks,
                formation,
                (OnExitBattle)null);
        }
        catch (Exception ex)
        {
            Busy = false;
            SetStatus("进战失败：" + ex.Message);
            try { Plugin.Logger?.LogError("[MirrorBoost][gauntlet] 进战失败: " + ex); } catch { }
        }
    }

    private static PlayerUnitFormation BuildCurrentFormation()
    {
        return new PlayerUnitDataMediator((RestrictParticipationData)null)
            .CreateFormation(new SupportDataManager((SupportDataManager.RegisterType)0));
    }

    /// <summary>编队面板打开时隐藏下层大厅按钮，关闭后恢复</summary>
    private static void SetLowerControl(bool on)
    {
        try
        {
            UIController ui = SingletonBehavior<UIController>.Instance;
            if ((UnityEngine.Object)(object)ui == (UnityEngine.Object)null) return;

            UIPanel rawPanel = ui.GetPanel(MAINUI_PANEL_TYPE.LOWER_CONTROL);
            if ((UnityEngine.Object)(object)rawPanel == (UnityEngine.Object)null) return;

            LowerControlUIPanel lower = ((Il2CppObjectBase)rawPanel).TryCast<LowerControlUIPanel>();
            if ((UnityEngine.Object)(object)lower == (UnityEngine.Object)null) return;

            lower.ActivateUserInfo(on);
            lower.ActivateButtons(on);
        }
        catch (Exception ex)
        {
            try { Plugin.Logger?.LogWarning("[MirrorBoost][gauntlet] lower-control toggle failed: " + ex.Message); } catch { }
        }
    }

    private static string FindEncounterFile(string encRoot, int stageId)
    {
        string suffix = stageId.ToString();
        string[] dirs;
        try { dirs = Directory.GetDirectories(encRoot); }
        catch { return null; }

        foreach (string d in dirs)
        {
            string name;
            try { name = Path.GetFileName(d); }
            catch { continue; }
            if (!name.EndsWith(suffix, StringComparison.Ordinal)) continue;
            string file = Path.Combine(d, "encounter.json");
            if (File.Exists(file)) return file;
        }
        return null;
    }

    /// <summary>
    /// 把 N 个 encounter.json 合成一个多波关卡：
    /// 首波沿用第 1 个节点的完整配置（地图 / BGM / 站位），后续波只给 unitList，
    /// 与原版多波连战（如 910503）写法一致。
    /// </summary>
    private static string BuildMultiWaveJson(List<string> jsonList)
    {
        return BuildMultiWaveJson(jsonList, null);
    }

    /// <summary>
    /// 同上，但允许每一波用配置台自选的敌人替换该波 unitList。
    /// waveUnits[i] 形如 "980201x1x85x1,8001x2"（id x 数量 x 等级 x 同步阶，逗号分隔），null / 空串表示沿用原节点单位。
    /// </summary>
    private static string BuildMultiWaveJson(List<string> jsonList, string[] waveUnits)
    {
        return BuildMultiWaveJson(jsonList, waveUnits, null);
    }

    /// <summary>
    /// 完整版：waveUnits 替换每波敌人，wavePos 指定每波敌方站位（enemyPositionID，0 / 缺省 = 原节点站位）。
    /// </summary>
    private static string BuildMultiWaveJson(List<string> jsonList, string[] waveUnits, int[] wavePos)
    {
        string baseJson = jsonList[0];

        var unitLists = new List<string>();
        for (int i = 0; i < jsonList.Count; i++)
        {
            string json = jsonList[i];
            string waveArray = JsonExtractValue(json, "waveList");
            string firstWave = JsonExtractFirstElement(waveArray);
            if (firstWave == null) throw new Exception("encounter.json 缺少 waveList 波次数据");
            string unitList = JsonExtractValue(firstWave, "unitList");
            if (unitList == null) throw new Exception("encounter.json 的首波缺少 unitList");

            if (waveUnits != null && i < waveUnits.Length && !string.IsNullOrEmpty(waveUnits[i]))
            {
                string custom = BuildUnitListJson(waveUnits[i], firstWave, json);
                if (custom != null) unitList = custom;
            }
            unitLists.Add(unitList);
        }

        string baseWaveArray = JsonExtractValue(baseJson, "waveList");
        string baseFirstWave = JsonExtractFirstElement(baseWaveArray);
        string firstWaveMerged = JsonReplaceValue(baseFirstWave, "unitList", unitLists[0]);
        int pos0 = PosAt(wavePos, 0);
        if (pos0 > 0) firstWaveMerged = JsonReplaceValue(firstWaveMerged, "enemyPositionID", pos0.ToString());

        var sb = new StringBuilder();
        sb.Append('[').Append(firstWaveMerged);
        for (int i = 1; i < unitLists.Count; i++)
        {
            sb.Append(",{\"unitList\":").Append(unitLists[i]);
            int pos = PosAt(wavePos, i);
            if (pos > 0) sb.Append(",\"enemyPositionID\":").Append(pos);
            sb.Append('}');
        }
        sb.Append(']');

        return JsonReplaceValue(baseJson, "waveList", sb.ToString());
    }

    private static int PosAt(int[] wavePos, int index)
    {
        if (wavePos == null || index < 0 || index >= wavePos.Length) return 0;
        int v = wavePos[index];
        return v > 0 ? v : 0;
    }

    /// <summary>
    /// 把配置台传来的 "id x 数量 x 等级 x 同步阶 x 起始行动槽 x 上限行动槽" 编码拼成 encounter 的 unitList JSON 片段。
    /// 数量 1~7；等级缺省沿用该节点原首波单位的 unitLevel；同步阶缺省 1；
    /// 行动槽取单位静态数据，取不到用 4 / 7。
    /// </summary>
    private static string BuildUnitListJson(string encoded, string firstWave, string encounterJson)
    {
        int defLevel = 85;
        string lvText = JsonExtractValue(firstWave, "unitLevel");
        if (string.IsNullOrEmpty(lvText)) lvText = JsonExtractValue(encounterJson, "unitLevel");
        if (!string.IsNullOrEmpty(lvText))
        {
            int tmp;
            if (int.TryParse(lvText.Trim().Trim('"'), out tmp) && tmp > 0) defLevel = tmp;
        }

        var sb = new StringBuilder("[");
        int n = 0;
        foreach (string raw in encoded.Split(','))
        {
            string seg = raw.Trim();
            if (seg.Length == 0) continue;

            int id = 0, cnt = 1, lv = 0, sync = 0, sSlot = 0, mSlot = 0;
            string[] pair = seg.Split('x', 'X', '×', '*');
            int.TryParse(pair[0].Trim(), out id);
            if (pair.Length > 1) int.TryParse(pair[1].Trim().TrimStart('×', '*'), out cnt);
            if (pair.Length > 2) int.TryParse(pair[2].Trim().TrimStart('×', '*'), out lv);
            if (pair.Length > 3) int.TryParse(pair[3].Trim().TrimStart('×', '*'), out sync);
            if (pair.Length > 4) int.TryParse(pair[4].Trim().TrimStart('×', '*'), out sSlot);
            if (pair.Length > 5) int.TryParse(pair[5].Trim().TrimStart('×', '*'), out mSlot);
            if (id <= 0) continue;
            if (cnt < 1) cnt = 1;
            if (cnt > 7) cnt = 7;
            if (lv < 1 || lv > 100) lv = defLevel;
            if (sync < 0 || sync > 5) sync = 1;

            EnemyCatalog.Entry e = EnemyCatalog.Find(id);
            int startSlot = (sSlot >= 0 && sSlot <= 7 && sSlot != 0) ? sSlot : (e != null ? e.StartSlot : 4);
            int maxSlot = (mSlot >= 1 && mSlot <= 12) ? mSlot : (e != null ? e.MaxSlot : 7);
            if (maxSlot < startSlot) maxSlot = startSlot;

            if (n++ > 0) sb.Append(',');
            sb.Append("{\"unitID\":").Append(id)
              .Append(",\"unitLevel\":").Append(lv)
              .Append(",\"unitCount\":").Append(cnt)
              .Append(",\"unitSyncLevel\":").Append(sync)
              .Append(",\"startActionSlotNum\":").Append(startSlot)
              .Append(",\"maxActionSlotNum\":").Append(maxSlot)
              .Append(",\"isHide\":false}");
        }
        sb.Append(']');
        return n > 0 ? sb.ToString() : null;
    }

    private static string ResolveEncounterRoot()
    {
        var candidates = new List<string>();
        try
        {
            string modDir = Plugin.ModDirectory;
            if (!string.IsNullOrEmpty(modDir))
            {
                string parent = Path.GetDirectoryName(modDir);
                if (!string.IsNullOrEmpty(parent))
                    candidates.Add(Path.Combine(parent, ModFolderName, "custom_encounters"));
                candidates.Add(Path.Combine(modDir, ModFolderName, "custom_encounters"));
            }
        }
        catch { }

        try
        {
            string pluginPath = BepInEx.Paths.PluginPath;
            if (!string.IsNullOrEmpty(pluginPath))
                candidates.Add(Path.Combine(pluginPath, "Lethe", "mods", ModFolderName, "custom_encounters"));
        }
        catch { }

        foreach (string c in candidates)
        {
            try { if (Directory.Exists(c)) return c; }
            catch { }
        }
        return null;
    }

    // ── 极简 JSON 片段定位（只用于整段搬运，不做完整解析） ──

    private static int JsonFindValueStart(string s, string key, int from = 0)
    {
        string pat = "\"" + key + "\"";
        int i = s.IndexOf(pat, from, StringComparison.Ordinal);
        if (i < 0) return -1;
        i += pat.Length;
        while (i < s.Length && (char.IsWhiteSpace(s[i]) || s[i] == ':')) i++;
        return i < s.Length ? i : -1;
    }

    private static int JsonFindValueEnd(string s, int start, bool isContainer)
    {
        if (isContainer)
        {
            char open = s[start];
            char close = open == '{' ? '}' : ']';
            int depth = 0;
            bool inStr = false, esc = false;
            for (int i = start; i < s.Length; i++)
            {
                char c = s[i];
                if (inStr)
                {
                    if (esc) esc = false;
                    else if (c == '\\') esc = true;
                    else if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') { inStr = true; continue; }
                if (c == open) depth++;
                else if (c == close)
                {
                    depth--;
                    if (depth == 0) return i;
                }
            }
            return -1;
        }

        int j = start;
        while (j < s.Length && s[j] != ',' && s[j] != '}' && s[j] != ']') j++;
        return j - 1;
    }

    private static string JsonExtractValue(string s, string key)
    {
        if (string.IsNullOrEmpty(s)) return null;
        int st = JsonFindValueStart(s, key);
        if (st < 0) return null;
        bool container = s[st] == '{' || s[st] == '[';
        int en = JsonFindValueEnd(s, st, container);
        if (en < st) return null;
        return s.Substring(st, en - st + 1);
    }

    private static string JsonExtractFirstElement(string arrayJson)
    {
        if (string.IsNullOrEmpty(arrayJson)) return null;
        int st = arrayJson.IndexOf('[');
        if (st < 0) return null;
        int i = st + 1;
        while (i < arrayJson.Length && char.IsWhiteSpace(arrayJson[i])) i++;
        if (i >= arrayJson.Length || arrayJson[i] != '{') return null;
        int en = JsonFindValueEnd(arrayJson, i, true);
        if (en < 0) return null;
        return arrayJson.Substring(i, en - i + 1);
    }

    private static string JsonReplaceValue(string s, string key, string newValue)
    {
        int st = JsonFindValueStart(s, key);
        if (st < 0) return s;
        bool container = s[st] == '{' || s[st] == '[';
        int en = JsonFindValueEnd(s, st, container);
        if (en < st) return s;
        return s.Substring(0, st) + newValue + s.Substring(en + 1);
    }
}

/// <summary>主线程泵：把 HTTP 线程投递的开战请求落到 Unity 主线程</summary>
public sealed class GauntletBehaviour : MonoBehaviour
{
    private void Update()
    {
        try { Probe.Tick(); }
        catch { }
        try { GauntletRunner.Tick(); }
        catch { }
        try { BuffIconExport.Tick(); }
        catch { }
        try { PersonaIconExport.Tick(); }
        catch { }
        try { GiftIconExport.Tick(); }
        catch { }
        try { BoostGiftDirect.Tick(); }
        catch { }
    }
}
