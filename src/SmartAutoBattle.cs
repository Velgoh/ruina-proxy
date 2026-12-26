using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using LOR_DiceSystem;
using UnityEngine;

namespace RuinaCompanionBridge
{
    internal static class AutoBattleLog
    {
        private const long MaxBytes = 2 * 1024 * 1024;
        private static readonly object LockObj = new object();
        private static bool _rotatedOnStart;

        public static string LogPath
        {
            get
            {
                var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (string.IsNullOrEmpty(baseDir))
                    baseDir = Path.GetTempPath();
                return Path.Combine(baseDir, "ruina-companion", "logs", "autobattle.log");
            }
        }

        public static void Write(string msg)
        {
            try
            {
                lock (LockObj)
                {
                    var path = LogPath;
                    var dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);
                    if (!_rotatedOnStart)
                    {
                        _rotatedOnStart = true;
                        if (File.Exists(path))
                        {
                            var prevPath = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, "autobattle.prev.log");
                            File.Copy(path, prevPath, true);
                            File.WriteAllText(path, "[log rotated on startup]\n");
                        }
                    }
                    else if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                    {
                        var prevPath = Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, "autobattle.prev.log");
                        File.Copy(path, prevPath, true);
                        File.WriteAllText(path, "[log rotated]\n");
                    }
                    var ts = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                    File.AppendAllText(path, "[" + ts + "] " + msg + Environment.NewLine, Encoding.UTF8);
                }
            }
            catch
            {
                // Avoid recursive AutoBattleLog.Write calls if the log file is locked or unwritable.
            }
        }
    }

    public class SmartAutoBattle : MonoBehaviour
    {
        private const float HardVetoScore = float.NegativeInfinity;

        private bool _fullAuto = true;
        private bool _autoAbno = true;

        private int _lastStageId = -1;
        private int _lastWaveSeen = -1;
        private SephirahType _lastFloorSeen = (SephirahType)(-1);
        private StageController _hookedStageController;
        private bool _outcomeLoggedForBattle;
        private string _lastLoggedOutcomeKey;
        private int _lastRoundSeen = -1;
        private StageController.StagePhase _lastPhaseSeen = (StageController.StagePhase)(-1);
        private float _phaseEnteredAt;
        private float _lastActionAt;
        private bool _plannedThisRound;
        private float _readyToStartAt;
        private readonly Dictionary<int, int> _lastPlayedCardIdByUnit = new Dictionary<int, int>();

        private bool _levelUpWasOpen;
        private float _levelUpOpenedAt;
        private float _lastLevelUpActionAt;

        private int _lastErrorRound = -1;
        private int _errorsInRound;

        private bool _loadoutLoggedForBattle;
        private readonly Dictionary<int, UnitRoundSnap> _roundStartSnaps = new Dictionary<int, UnitRoundSnap>();
        private bool _roundSnapCaptured;
        private int _roundParryCount;
        private int _roundOneSideCount;
        private int _lastSceneSummaryRound = -1;

        private struct UnitRoundSnap
        {
            public string Name;
            public bool IsAlly;
            public int Hp;
            public int MaxHp;
            public int Bp;
            public int MaxBp;
        }

        private FieldInfo _fiIsEgo;
        private FieldInfo _fiNeedUnit;
        private static readonly FieldInfo _fiQohGauge =
            typeof(PassiveAbility_501011).GetField("_currentGauge", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo _fiQohAreaRound =
            typeof(PassiveAbility_501013).GetField("_currentRound", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo _fiKodBlessedSword =
            typeof(PassiveAbility_502011).GetField("_blessedSword", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo _fiRedKnifeAtk =
            typeof(PassiveAbility_601011).GetField("_knifeAtk", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo _fiWolfHowl =
            typeof(PassiveAbility_601021).GetField("_howl", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo _fiCounterEvasionId =
            typeof(PassiveAbility_1302012).GetField("evasioncardid", BindingFlags.Instance | BindingFlags.NonPublic);

        private Texture2D _bgTex;
        private GUIStyle _boxStyle;
        private GUIStyle _btnActiveStyle;
        private GUIStyle _btnIdleStyle;

        private void Awake()
        {
            var flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            _fiIsEgo = typeof(LevelUpUI).GetField("_isEgo", flags);
            _fiNeedUnit = typeof(LevelUpUI).GetField("_needUnitSelection", flags);
        }

        private void Start()
        {
            AutoBattleLog.Write("SmartAutoBattle initialized | GlobalGameManager.WithMods=" + GlobalGameManager.WithMods);
        }

        private void OnDestroy()
        {
            if (_hookedStageController != null)
            {
                _hookedStageController.onChangePhase -= OnStagePhaseChanged;
                _hookedStageController = null;
            }
            if (_bgTex != null)
            {
                Destroy(_bgTex);
                _bgTex = null;
            }
        }

        private void OnGUI()
        {
            if (!BridgeHost.IsInActiveBattle())
                return;

            EnsureGuiStyles();
            float w = 310f;
            float h = 34f;
            float x = 12f;
            float y = 48f;

            GUI.Box(new Rect(x, y, w, h), GUIContent.none, _boxStyle);

            var autoLabel = _fullAuto ? "Auto: ON (F6)" : "Auto: OFF (F6)";
            if (GUI.Button(new Rect(x + 6f, y + 5f, 108f, 24f), autoLabel, _fullAuto ? _btnActiveStyle : _btnIdleStyle))
            {
                ToggleFullAuto();
            }

            if (GUI.Button(new Rect(x + 119f, y + 5f, 76f, 24f), "Slot (F7)", _btnIdleStyle))
            {
                TrySlotOnce();
            }

            var abnoLabel = _autoAbno ? "Abno: Auto" : "Abno: Pause";
            if (GUI.Button(new Rect(x + 200f, y + 5f, 104f, 24f), abnoLabel, _autoAbno ? _btnActiveStyle : _btnIdleStyle))
            {
                _autoAbno = !_autoAbno;
                AutoBattleLog.Write("Abno popup mode set to " + (_autoAbno ? "Auto" : "Pause"));
            }
        }

        private void EnsureGuiStyles()
        {
            if (_bgTex == null)
            {
                _bgTex = new Texture2D(1, 1);
                _bgTex.SetPixel(0, 0, new Color(0.09f, 0.08f, 0.11f, 0.90f));
                _bgTex.Apply();
            }
            if (_boxStyle == null)
            {
                _boxStyle = new GUIStyle(GUI.skin.box);
                _boxStyle.normal.background = _bgTex;
            }
            if (_btnActiveStyle == null)
            {
                _btnActiveStyle = new GUIStyle(GUI.skin.button);
                _btnActiveStyle.fontSize = 11;
                _btnActiveStyle.fontStyle = FontStyle.Bold;
                _btnActiveStyle.normal.textColor = new Color(0.95f, 0.80f, 0.38f, 1f);
                _btnActiveStyle.hover.textColor = Color.white;
            }
            if (_btnIdleStyle == null)
            {
                _btnIdleStyle = new GUIStyle(GUI.skin.button);
                _btnIdleStyle.fontSize = 11;
                _btnIdleStyle.normal.textColor = new Color(0.84f, 0.81f, 0.74f, 1f);
                _btnIdleStyle.hover.textColor = Color.white;
            }
        }

        private void ToggleFullAuto()
        {
            _fullAuto = !_fullAuto;
            _errorsInRound = 0;
            AutoBattleLog.Write("SmartAutoBattle toggled -> " + (_fullAuto ? "ON" : "OFF"));
        }

        private void TrySlotOnce()
        {
            if (!BridgeHost.IsInActiveBattle())
                return;
            var sc = StageController.Instance;
            if (sc == null || sc.Phase != StageController.StagePhase.ApplyLibrarianCardPhase)
                return;
            try
            {
                PlanAndSlotCards(true);
            }
            catch (Exception ex)
            {
                AutoBattleLog.Write("F7 manual slot error: " + ex);
            }
        }

        private void EnsureStageHook(StageController sc)
        {
            if (sc == null || _hookedStageController == sc)
                return;
            if (_hookedStageController != null)
                _hookedStageController.onChangePhase -= OnStagePhaseChanged;
            _hookedStageController = sc;
            _hookedStageController.onChangePhase += OnStagePhaseChanged;
        }

        private void OnStagePhaseChanged(StageController.StagePhase prevPhase, StageController.StagePhase nextPhase)
        {
            if ((nextPhase != StageController.StagePhase.EndBattle && nextPhase != StageController.StagePhase.EndBattle2)
                || _outcomeLoggedForBattle)
                return;
            LogBattleOutcomeFromStage(StageController.Instance, "OnStagePhaseChanged(" + nextPhase + ")");
        }

        private void LogBattleOutcomeFromStage(StageController sc, string source)
        {
            try
            {
                var stageModel = sc != null ? sc.GetStageModel() : null;
                if (_lastStageId != -1 && stageModel?.ClassInfo?.id != null && stageModel.ClassInfo.id.id != _lastStageId)
                    stageModel = null;

                int stageId = stageModel?.ClassInfo?.id != null ? stageModel.ClassInfo.id.id : _lastStageId;
                int waveIdx = sc != null && sc.CurrentWave > 0 ? sc.CurrentWave : _lastWaveSeen;
                SephirahType floorType = sc != null && sc.CurrentFloor != SephirahType.None ? sc.CurrentFloor : _lastFloorSeen;
                int round = sc != null ? sc.RoundTurn : Math.Max(0, _lastRoundSeen);

                StageWaveModel wave = null;
                if (stageModel != null && waveIdx >= 1 && waveIdx <= stageModel.WaveCount)
                {
                    try { wave = stageModel.GetWave(waveIdx); }
                    catch (Exception ex) { AutoBattleLog.Write(source + " GetWave(" + waveIdx + ") warning: " + ex.Message); }
                }

                StageLibraryFloorModel floor = null;
                if (stageModel != null && floorType != SephirahType.None && (int)floorType >= 0)
                {
                    try { floor = stageModel.GetFloor(floorType); }
                    catch (Exception ex) { AutoBattleLog.Write(source + " GetFloor(" + floorType + ") warning: " + ex.Message); }
                }

                GetAliveCounts(out int alliesAlive, out int enemiesAlive);
                string result;
                if (wave != null && wave.IsUnavailable())
                    result = "WON";
                else if (floor != null && floor.IsUnavailable())
                    result = "LOST";
                else if (alliesAlive > 0 && enemiesAlive == 0)
                    result = "WON";
                else if (alliesAlive == 0 && enemiesAlive > 0)
                    result = "LOST";
                else
                    result = "ABORTED";
                LogBattleOutcome(result, stageId, waveIdx, floorType, round, alliesAlive, enemiesAlive);
            }
            catch (Exception ex)
            {
                AutoBattleLog.Write(source + " error: " + ex);
            }
        }

        private static void GetAliveCounts(out int alliesAlive, out int enemiesAlive)
        {
            alliesAlive = 0;
            enemiesAlive = 0;
            var bom = BattleObjectManager.instance;
            if (bom == null)
                return;
            var allies = bom.GetAliveList(Faction.Player);
            var enemies = bom.GetAliveList(Faction.Enemy);
            alliesAlive = allies != null ? allies.Count : 0;
            enemiesAlive = enemies != null ? enemies.Count : 0;
        }

        private void LogBattleOutcome(string result, int stageId, int wave, SephirahType floorType, int round, int alliesAlive, int enemiesAlive)
        {
            _outcomeLoggedForBattle = true;
            string key = stageId + ":" + wave + ":" + (int)floorType + ":" + round + ":" + result;
            if (key == _lastLoggedOutcomeKey)
                return;
            _lastLoggedOutcomeKey = key;
            AutoBattleLog.Write(
                "Battle ended -> RESULT=" + result
                + " Stage=" + stageId
                + " Wave=" + wave
                + " Floor=" + floorType
                + " Round=" + round
                + " AlliesAlive=" + alliesAlive
                + " EnemiesAlive=" + enemiesAlive);
        }

        private void Update()
        {
            EnsureStageHook(StageController.Instance);
            if (!BridgeHost.IsInActiveBattle())
            {
                if (_lastStageId != -1)
                {
                    if (!_outcomeLoggedForBattle)
                    {
                        LogBattleOutcomeFromStage(StageController.Instance, "UpdateExit");
                        if (!_outcomeLoggedForBattle)
                        {
                            GetAliveCounts(out int alliesAlive, out int enemiesAlive);
                            LogBattleOutcome("ABORTED", _lastStageId, _lastWaveSeen, _lastFloorSeen, Math.Max(0, _lastRoundSeen), alliesAlive, enemiesAlive);
                        }
                    }
                    AutoBattleLog.Write("Battle exited -> returned to Hub/UI");
                }
                ResetBattleContext(-1, -1, (SephirahType)(-1));
                return;
            }
            if (Input.GetKeyDown(KeyCode.F6))
                ToggleFullAuto();
            if (Input.GetKeyDown(KeyCode.F7))
                TrySlotOnce();

            var sc = StageController.Instance;

            var stageModel = sc.GetStageModel();
            int curStageId = stageModel?.ClassInfo?.id != null ? stageModel.ClassInfo.id.id : 0;
            int curWave = sc.CurrentWave;
            var curFloor = sc.CurrentFloor;
            if (curStageId != _lastStageId || curWave != _lastWaveSeen || curFloor != _lastFloorSeen)
            {
                if (curStageId > 0)
                    _lastLoggedOutcomeKey = null;
                ResetBattleContext(curStageId, curWave, curFloor);
                AutoBattleLog.Write("Battle context -> Stage=" + curStageId + " Wave=" + curWave + " Floor=" + curFloor);
            }

            if (sc.RoundTurn != _lastRoundSeen)
            {
                _lastRoundSeen = sc.RoundTurn;
                _plannedThisRound = false;
                _errorsInRound = 0;
                _roundStartSnaps.Clear();
                _roundSnapCaptured = false;
                _roundParryCount = 0;
                _roundOneSideCount = 0;
            }

            if (sc.Phase != _lastPhaseSeen)
            {
                _lastPhaseSeen = sc.Phase;
                _phaseEnteredAt = Time.unscaledTime;
                if (sc.Phase != StageController.StagePhase.ApplyLibrarianCardPhase)
                    _plannedThisRound = false;
                if (sc.Phase == StageController.StagePhase.EndParrying)
                    _roundParryCount++;
                else if (sc.Phase == StageController.StagePhase.EndOneSideAction)
                    _roundOneSideCount++;
                else if (sc.Phase == StageController.StagePhase.ActivateStartBattleEffect && !_roundSnapCaptured)
                    CaptureRoundSnapshot();
                else if (sc.Phase == StageController.StagePhase.RoundEndPhase && _lastSceneSummaryRound != sc.RoundTurn)
                {
                    _lastSceneSummaryRound = sc.RoundTurn;
                    LogEndOfSceneSummary(sc.RoundTurn);
                }
                AutoBattleLog.Write(
                    "Phase -> Round=" + sc.RoundTurn
                    + " State=" + sc.State
                    + " Phase=" + sc.Phase
                    + " (auto=" + (_fullAuto ? "ON" : "OFF") + ")");
                if (!_loadoutLoggedForBattle && sc.Phase == StageController.StagePhase.RoundStartPhase_UI)
                    TryLogBattleStartLoadout(sc);
            }

            try
            {
                if (HandleLevelUpPopup())
                    return;

                if (!_fullAuto || IsBattleInputBlocked())
                    return;

                bool fastTimer = HasActiveTurnTimer();
                if (sc.Phase == StageController.StagePhase.RoundStartPhase_UI ||
                    sc.Phase == StageController.StagePhase.RoundStartPhase_System)
                {
                    float minWait = fastTimer
                        ? 0.02f
                        : (sc.Phase == StageController.StagePhase.RoundStartPhase_UI ? 0.20f : 0.25f);
                    float cd = fastTimer ? 0.05f : 0.40f;
                    if (Time.unscaledTime - _phaseEnteredAt >= minWait &&
                        Time.unscaledTime - _lastActionAt >= cd)
                    {
                        _lastActionAt = Time.unscaledTime;
                        sc.CheckInput(true);
                    }
                    return;
                }

                if (sc.Phase == StageController.StagePhase.ApplyLibrarianCardPhase)
                {
                    float planDelay = fastTimer ? 0.02f : 0.25f;
                    float readyOffset = fastTimer ? 0.05f : 0.35f;
                    float actionCd = fastTimer ? 0.05f : 0.45f;
                    if (!_plannedThisRound && Time.unscaledTime - _phaseEnteredAt >= planDelay)
                    {
                        PlanAndSlotCards(false);
                        _plannedThisRound = true;
                        _readyToStartAt = Time.unscaledTime + readyOffset;
                    }
                    else if (_plannedThisRound &&
                             Time.unscaledTime >= _readyToStartAt &&
                             Time.unscaledTime - _lastActionAt >= actionCd)
                    {
                        if (TryGetShyLookFace(out int shyFace))
                        {
                            float waited = Time.unscaledTime - _readyToStartAt;
                            if (shyFace != 4 && !(waited >= 6.0f && shyFace >= 3) && waited < 10.0f)
                                return;
                            AutoBattleLog.Write("ShyLook ready -> Face=" + shyFace + " (waited " + waited.ToString("0.0") + "s)");
                        }
                        _lastActionAt = Time.unscaledTime;
                        sc.CheckInput(true);
                    }
                }
            }
            catch (Exception ex)
            {
                if (_lastErrorRound != sc.RoundTurn)
                {
                    _lastErrorRound = sc.RoundTurn;
                    _errorsInRound = 0;
                }
                _errorsInRound++;
                AutoBattleLog.Write("Update phase=" + sc.Phase + " round=" + sc.RoundTurn + " err #" + _errorsInRound + ": " + ex);
                if (_errorsInRound >= 3)
                {
                    _fullAuto = false;
                    AutoBattleLog.Write("Paused SmartAutoBattle after 3 errors in round " + sc.RoundTurn + " to prevent softlock.");
                }
            }
        }

        private void ResetBattleContext(int stageId, int wave, SephirahType floor)
        {
            _lastStageId = stageId;
            _lastWaveSeen = wave;
            _lastFloorSeen = floor;
            _outcomeLoggedForBattle = false;
            _lastRoundSeen = -1;
            _lastPhaseSeen = (StageController.StagePhase)(-1);
            _plannedThisRound = false;
            _readyToStartAt = 0f;
            _lastActionAt = 0f;
            _errorsInRound = 0;
            _lastErrorRound = -1;
            _levelUpWasOpen = false;
            _lastPlayedCardIdByUnit.Clear();
            _loadoutLoggedForBattle = false;
            _roundStartSnaps.Clear();
            _roundSnapCaptured = false;
            _roundParryCount = 0;
            _roundOneSideCount = 0;
            _lastSceneSummaryRound = -1;
        }

        private bool HandleLevelUpPopup()
        {
            var uiMgr = BattleManagerUI.Instance;
            var lvlUi = uiMgr != null ? uiMgr.ui_levelup : null;
            bool isOpen = lvlUi != null && lvlUi.IsEnabled;
            if (!isOpen)
            {
                _levelUpWasOpen = false;
                return false;
            }

            if (!_levelUpWasOpen)
            {
                _levelUpWasOpen = true;
                _levelUpOpenedAt = Time.unscaledTime;
            }

            if (!_autoAbno)
                return true;

            if (Time.unscaledTime - _levelUpOpenedAt < 0.40f ||
                Time.unscaledTime - _lastLevelUpActionAt < 0.45f)
                return true;

            bool needUnit = _fiNeedUnit != null && _fiNeedUnit.GetValue(lvlUi) is bool nu && nu;
            if (needUnit)
            {
                BattleUnitModel bestAlly = null;
                float bestHp = -1f;
                bool preferBinah = StageController.Instance?.CurrentFloor == SephirahType.Binah;
                bool preferChainedWrath = HasScript(lvlUi.selectedEmotionCard?.Card?.Script, "murderer2");
                var targetOffers = new List<string>();
                if (BattleObjectManager.instance != null)
                {
                    var allies = BattleObjectManager.instance.GetAliveList(Faction.Player);
                    for (int i = 0; i < allies.Count; i++)
                    {
                        var a = allies[i];
                        if (a == null) continue;
                        float score = a.hp + (a.breakDetail != null ? a.breakDetail.breakGauge : 0);
                        if (preferBinah && a.UnitData?.unitData != null && a.UnitData.unitData.isSephirah && a.UnitData.unitData.OwnerSephirah == SephirahType.Binah)
                            score += 500f;
                        if (preferChainedWrath && (UnitHasPassive<PassiveAbility_250002>(a) || UnitHasPassive<PassiveAbility_250024>(a)))
                            score += 500f;
                        targetOffers.Add((a.UnitData?.unitData?.name ?? "Ally") + "=" + score.ToString("F0"));
                        if (score > bestHp)
                        {
                            bestHp = score;
                            bestAlly = a;
                        }
                    }
                }
                if (bestAlly != null)
                {
                    _lastLevelUpActionAt = Time.unscaledTime;
                    lvlUi.OnClickTargetUnit(bestAlly);
                    string pickedName = bestAlly.UnitData?.unitData?.name ?? "Ally";
                    AutoBattleLog.Write("LevelUpUI picked target unit: " + pickedName);
                    SafeLog("[XRAY-ABNO-TARGET] picked=" + pickedName + " | offers=[" + string.Join(", ", targetOffers) + "]");
                }
                return true;
            }

            if (lvlUi.selectedCard)
                return true;

            bool isEgo = _fiIsEgo != null && _fiIsEgo.GetValue(lvlUi) is bool ego && ego;
            if (isEgo && lvlUi.egoSlotList != null)
            {
                BattleDiceCardUI bestSlot = null;
                float bestEgoScore = float.MinValue;
                var egoOffers = new List<string>();
                for (int i = 0; i < lvlUi.egoSlotList.Length; i++)
                {
                    var slot = lvlUi.egoSlotList[i];
                    if (slot != null && slot.gameObject.activeInHierarchy && (slot.CardModel != null || slot.EgoXmlData != null))
                    {
                        float s = ScoreEgoOffer(slot.CardModel);
                        string offerName = slot.CardModel?.GetName() ?? ("EGO#" + (slot.EgoXmlData?.id ?? 0));
                        egoOffers.Add(offerName + "(c" + (slot.CardModel != null ? slot.CardModel.GetCost() : -1) + ",s=" + s.ToString("F1") + ")");
                        if (s > bestEgoScore)
                        {
                            bestEgoScore = s;
                            bestSlot = slot;
                        }
                    }
                }
                if (bestSlot != null)
                {
                    _lastLevelUpActionAt = Time.unscaledTime;
                    lvlUi.OnSelectEgoCard(bestSlot);
                    string egoName = bestSlot.CardModel?.GetName() ?? ("EGO#" + (bestSlot.EgoXmlData?.id ?? 0));
                    AutoBattleLog.Write("LevelUpUI picked E.G.O card: " + egoName + " (score=" + bestEgoScore.ToString("F1") + ")");
                    SafeLog("[XRAY-EGO] picked=" + egoName + "(s=" + bestEgoScore.ToString("F1") + ") | offers=[" + string.Join(", ", egoOffers) + "]");
                    return true;
                }
                return true;
            }

            if (lvlUi.candidates != null)
            {
                EmotionPassiveCardUI bestCard = null;
                int bestScore = int.MinValue;
                var abnoOffers = new List<string>();
                for (int i = 0; i < lvlUi.candidates.Length; i++)
                {
                    var cand = lvlUi.candidates[i];
                    if (cand == null || !cand.gameObject.activeInHierarchy || cand.Card == null)
                        continue;
                    int score = cand.Card.State == MentalState.Positive ? 120 : 10;
                    if (cand.Card.TargetType == EmotionTargetType.All)
                        score += 18;
                    if (HasScript(cand.Card.Script, "bigbird2") && StageController.Instance?.CurrentFloor == SephirahType.Binah)
                        score += 35; // Eternally Lit Lamp redirects infinity dice (e.g. Red Mist)
                    if (HasScript(cand.Card.Script, "murderer2") && StageController.Instance?.CurrentFloor == SephirahType.Yesod && BattleObjectManager.instance != null)
                    {
                        var pAllies = BattleObjectManager.instance.GetAliveList(Faction.Player);
                        for (int ai = 0; ai < pAllies.Count; ai++)
                        {
                            var pa = pAllies[ai];
                            if (pa != null && (UnitHasPassive<PassiveAbility_250002>(pa) || UnitHasPassive<PassiveAbility_250024>(pa)))
                            {
                                score += 145; // Chained Wrath + Myo's Prowess / Strongest = +5 Power on Yesod
                                break;
                            }
                        }
                    }
                    int risk = GetEmotionCardRiskPenalty(cand.Card);
                    score -= risk;
                    abnoOffers.Add(cand.Card.Name + "(" + cand.Card.State + ",s=" + score + ",risk=" + risk + ")");
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestCard = cand;
                    }
                }
                if (bestCard != null)
                {
                    _lastLevelUpActionAt = Time.unscaledTime;
                    lvlUi.OnSelectPassive(bestCard);
                    string scripts = bestCard.Card.Script != null ? string.Join(",", bestCard.Card.Script) : "";
                    AutoBattleLog.Write("LevelUpUI picked Abnormality card: " + bestCard.Card.Name + " (" + bestCard.Card.State + ", scripts=" + scripts + ")");
                    SafeLog("[XRAY-ABNO] picked=" + bestCard.Card.Name + "(s=" + bestScore + ") | offers=[" + string.Join(", ", abnoOffers) + "]");
                }
            }

            return true;
        }

        private static float ScoreEgoOffer(BattleDiceCardModel card)
        {
            if (card == null) return -1000f;
            float score = 0f;
            var spec = card.GetSpec();
            bool isMass = false;
            if (spec != null)
            {
                if (spec.Ranged == CardRange.FarArea)
                {
                    score += 35f;
                    isMass = true;
                }
                else if (spec.Ranged == CardRange.FarAreaEach)
                {
                    score += 30f;
                    isMass = true;
                }
                if (spec.affection == CardAffection.Team)
                    score += 12f;
                else if (spec.affection == CardAffection.All)
                    score -= 120f;
            }
            var dice = card.GetBehaviourList();
            float maxAvg = 0f;
            if (dice != null)
            {
                for (int i = 0; i < dice.Count; i++)
                {
                    var d = dice[i];
                    float avg = (d.Min + d.Dice) * 0.5f;
                    score += avg * 1.4f;
                    if (avg > maxAvg) maxAvg = avg;
                    if (d.Type == BehaviourType.Standby)
                        score += 3f;
                }
            }
            score += maxAvg * 0.8f;
            if (card.GetCost() >= 5 && !isMass)
                score -= 6f;
            string script = card.XmlData?.Script;
            string ls = string.IsNullOrEmpty(script) ? "" : script.ToLowerInvariant();
            bool isButterfly = ls.Contains("buterfly") || ls.Contains("butterfly");
            if (dice != null && !isButterfly)
            {
                for (int i = 0; i < dice.Count; i++)
                {
                    var ds = dice[i].Script;
                    if (!string.IsNullOrEmpty(ds))
                    {
                        string lds = ds.ToLowerInvariant();
                        if (lds.Contains("buterfly") || lds.Contains("butterfly"))
                        {
                            isButterfly = true;
                            break;
                        }
                    }
                }
            }
            if (isButterfly)
                score += 110f; // Solemn Lament reuses its die 7x (note game typo 'buterflyDice').
            if (ls.Length > 0)
            {
                if (ls.Contains("freischutz"))
                    score -= 100f; // Avoid Magic Bullet friendly fire.
                if (ls.Contains("nothingego") || ls.Contains("murderego") || ls.Contains("bigbirdego") || ls.Contains("apocalypse") || ls.Contains("longbird"))
                    score += 35f;
                if (ls.Contains("singingmachine"))
                    score -= 60f;
                if (ls.Contains("wrathego"))
                    score -= 120f;
                if (ls.Contains("team") || ls.Contains("heal") || ls.Contains("recover") || ls.Contains("draw") || ls.Contains("all"))
                    score += 8f;
            }
            if (isMass)
                score += 10f;
            if (card.GetCost() <= 4)
                score += 8f;
            return score;
        }

        private static bool IsSyncEgoCard(BattleDiceCardModel card)
        {
            if (card == null) return false;
            string script = card.XmlData?.Script;
            if (string.IsNullOrEmpty(script)) return false;
            string ls = script.ToLowerInvariant();
            if (ls.Contains("assimilation")
                || ls.Contains("sync")
                || ls.Contains("freischutz")
                || ls.Contains("whitenight")
                || (ls.Contains("redmist") && ls.Contains("ego"))
                || (ls.Contains("redhood") && ls.Contains("ego")))
            {
                return true;
            }
            var spec = card.GetSpec();
            return spec != null && spec.Ranged == CardRange.Instance && ls.Contains("ego") && (ls.Contains("change") || ls.Contains("replace"));
        }

        private static bool TryGetShyLookFace(out int face)
        {
            var map = BattleSceneRoot.Instance != null ? BattleSceneRoot.Instance.currentMapObject : null;
            if (map is ShyLookTodayMapManager shyMap)
            {
                face = shyMap.Face;
                return true;
            }
            if (map is ShyLookTodayFinalMapManager finalShyMap)
            {
                face = finalShyMap.Face;
                return true;
            }
            face = -1;
            return false;
        }

        private static int GetEmotionCardRiskPenalty(EmotionCardXmlInfo card)
        {
            if (card == null) return 0;
            var cname = card.Name ?? "";
            var scripts = card.Script;

            if (HasScript(scripts, "heart_rush", "burnninggirl2", "danggocreature3", "galaxychild2", "servantofwrath1")
                || cname.Contains("Fervent") || cname.Contains("Heart_Rush") || cname.Contains("Matchlight")
                || cname.Contains("ServantOfWrath_Berserk"))
            {
                return 200;
            }

            if (card.State != MentalState.Positive)
            {
                if (HasScript(scripts,
                        "doki", "fairy3", "galaxychild", "redshoes3", "singingmachine",
                        "bloodbath3", "blackswan2", "latitia2", "latitia3", "kingofgreed3", "bluestar2",
                        "murderer3", "clownofnihil1", "bloodytree3", "freischutz3")
                    || cname.Contains("Violence") || cname.Contains("RedShoes")
                    || cname.Contains("SingingMachine") || cname.Contains("Teddy")
                    || cname.Contains("BlackSwan") || cname.Contains("Nihil")
                    || cname.Contains("Bloodytree_Forcus")
                    || cname.Contains("Matan_Seven"))
                {
                    return 45;
                }
            }

            return 0;
        }

        private static bool HasScript(List<string> scripts, params string[] targets)
        {
            if (scripts == null || scripts.Count == 0) return false;
            for (int i = 0; i < scripts.Count; i++)
            {
                var s = scripts[i];
                if (string.IsNullOrEmpty(s)) continue;
                for (int j = 0; j < targets.Length; j++)
                {
                    if (s.IndexOf(targets[j], StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }
            return false;
        }

        [Flags]
        private enum CardMechanicFlags
        {
            None = 0,
            DestroysDice = 1 << 0,
            CostSpikeOrLightDenial = 1 << 1,
            TeamDefenseOrMassCounter = 1 << 2,
            NullifiesPower = 1 << 3,
            LethalResetOrReflect = 1 << 4,
            AppliesFairy = 1 << 5
        }

        private static readonly Dictionary<int, CardMechanicFlags> _cardMechanicsCache = new Dictionary<int, CardMechanicFlags>();

        private static CardMechanicFlags InspectCardMechanics(BattleDiceCardModel card)
        {
            if (card == null) return CardMechanicFlags.None;
            int id = card.GetID() != null ? card.GetID().id : 0;
            if (id != 0 && _cardMechanicsCache.TryGetValue(id, out var cached))
                return cached;

            var flags = CardMechanicFlags.None;
            var cs = card.XmlData?.Script;
            if (!string.IsNullOrEmpty(cs))
                flags |= ClassifyScriptTokens(cs);

            var dice = card.GetBehaviourList();
            if (dice != null)
            {
                for (int i = 0; i < dice.Count; i++)
                {
                    var ds = dice[i]?.Script;
                    if (!string.IsNullOrEmpty(ds))
                        flags |= ClassifyScriptTokens(ds);
                }
            }

            if (id != 0)
                _cardMechanicsCache[id] = flags;
            return flags;
        }

        private static CardMechanicFlags ClassifyScriptTokens(string script)
        {
            var f = CardMechanicFlags.None;
            string ls = script.ToLowerInvariant();
            if (ls.Contains("destroydice") || ls.Contains("destroynextdice") || ls.Contains("destroyalldice")
                || ls.Contains("chargedestroy") || ls.Contains("clockegodice") || ls.Contains("blacksilencespecialdice")
                || ls.Contains("bs3combodestroy") || ls.Contains("oswald_destroy") || ls.Contains("kalisuperattack")
                || ls.Contains("yanonly2dice") || ls.Contains("nicolaidice1") || ls.Contains("pillar"))
            {
                f |= CardMechanicFlags.DestroysDice;
            }
            if (ls.Contains("costup") || ls.Contains("seal") || ls.Contains("lock"))
            {
                f |= CardMechanicFlags.CostSpikeOrLightDenial;
            }
            if (ls.Contains("fairy"))
            {
                f |= CardMechanicFlags.AppliesFairy | CardMechanicFlags.CostSpikeOrLightDenial;
            }
            if (ls.Contains("binaharea") || ls.Contains("protection") || ls.Contains("combatprep") || ls.Contains("shockwave"))
            {
                f |= CardMechanicFlags.TeamDefenseOrMassCounter;
            }
            if (ls.Contains("nullifypower") || ls.Contains("disablepower"))
            {
                f |= CardMechanicFlags.NullifiesPower;
            }
            if (ls.Contains("kalisuperattack") || ls.Contains("onrush") || ls.Contains("dmg_by_percent")
                || ls.Contains("reflect") || ls.Contains("selfdmg"))
            {
                f |= CardMechanicFlags.LethalResetOrReflect;
            }
            return f;
        }

        private sealed class EnemyThreat
        {
            public BattleUnitModel Enemy;
            public int EnemyIndex;
            public int Slot;
            public int Speed;
            public BattlePlayingCardDataInUnitModel CardData;
            public List<DiceBehaviour> Dice;
            public float RawThreat;
            public BattleUnitModel TargetAlly;
            public int TargetAllySlot;
            public bool IsMassAttack;
            public bool IsMassSummation;
            public bool IsRanged;
            public bool HasUnopposedBonus;
            public bool WolfHealsOnHit;
            public bool WolfGainsStrengthOnClashWin;
            public bool IsReverseScale;
            public bool IsCryingPenalty;
            public CardMechanicFlags Mechanics;
            public List<BattlePlayingCardDataInUnitModel.SubTarget> SubTargets;
        }

        private sealed class CandidateCard
        {
            public BattleDiceCardModel Card;
            public bool IsEgo;
        }

        private struct InterceptInfo
        {
            public int Speed;
            public float WinRatio;
            public float AllWinOrDrawProb;
        }

        private sealed class AllyPlanState
        {
            public BattleUnitModel Ally;
            public int AllyIndex;
            public string AllyName;
            public bool IsQohVillain;
            public List<CandidateCard> Candidates;
            public HashSet<BattleDiceCardModel> UsedCards;
            public HashSet<int> UsedCardXmlIds;
            public int SimLight;
            public int HandCount;
            public List<BattleUnitModel> FixedTargets;
            public List<int> OpenSlots;
            public int PrevCardId;
            public int MinPlayableCost;
            public bool HasKogFragment;
            public int WisdomCount;
            public int GiftCount;
            public bool HasGiftHeartBuf;
        }

        private sealed class BossCombatContext
        {
            public int ActiveStageId;
            public bool IsRedMistFight;
            public bool IsLittleRedFight;
            public bool LittleRedMassImminent;
            public bool IsSnowQueenFight;
            public bool SnowQueenPrisonsAlive;
            public BattleUnitModel LowestHpIcePrison;
            public bool IsKingOfGreedFight;
            public bool IsScarecrowFight;
            public bool IsHodRealization;
            public bool IsWoodsmanFight;
            public bool IsBigBadWolfFight;
            public bool BigBadWolfHasEaten;
            public bool IsXiaoFight;
            public bool IsYanFight;
            public bool IsPurpleTearFight;
            public bool IsServantOfWrathFight;
            public bool HasFatalDespairSwords;
            public bool IsBigBirdFight;
            public bool IsPunishingBirdFight;
            public bool IsJudgementBirdFight;
            public bool RunawayBirdsAlive;
            public BattleUnitModel PunishingBirdUnit;
            public int PunishingBirdIndex = -1;
            public bool PunishingBirdEnraged;
            public bool PunishingBirdKeepersAlive;
            public BattleUnitModel AllyHoldingSmallBirdEvade;
            public bool IsWayBackHomeFight;
            public bool IsWizardFight;
            public bool IsPriceOfSilenceFight;
            public BattleUnitModel LowestHpRemnant;
            public int AliveRemnantCount;
            public bool IsBinahFinalFight;
            public bool IsHokmaFinalFight;
            public BattleUnitModel HokmaLowestBpGuardian;
            public bool IsOzmaFight;
            public bool IsPlutoFight;
            public bool IsEileenFight;
            public bool IsJaeheonFight;
            public bool IsElenaFight;
            public bool IsKeterRealization;
            public bool IsKeterHeartFight;
            public bool IsKeterPinocchioFight;
            public bool IsKeterSilentGirlFight;
            public bool IsGretaFight;
            public bool IsBremenFight;
            public bool IsBlackSilenceFight;
            public bool IsDistortedEnsembleFight;
            public bool IsMosbFinalFight;
            public bool IsGeburaFinalRedHood;
            public bool GeburaFinalWolfEaten;
            public bool IsChesedFinalLumberjack;
            public bool HokmaGuardiansUnbroken;
            public bool IsJesterNihilFight;
            public BattleUnitModel NihilUnit;
            public PassiveAbility_505500.Phase NihilPhase;
            public bool NihilStatuesAlive;
            public bool NihilHasMatchingAlly;
            public bool IsCryingChildrenFight;
            public bool IsArgaliaFight;
            public bool IsPhilipEnsembleFight;
            public bool IsTanyaEnsembleFight;
        }

        private static BattleUnitModel PickBestInstanceTarget(
            BattleUnitModel ally,
            BattleDiceCardModel card,
            List<BattleUnitModel> allies,
            List<BattleUnitModel> enemies,
            BattleUnitModel fallbackEnemy,
            bool isSilenceCard)
        {
            if (isSilenceCard)
                return ally;

            bool onlyAlly = card.IsOnlyAllyUnit();
            bool targetSelf = card.IsTargetableSelf();
            bool targetAll = card.IsTargetableAllUnit();

            if (onlyAlly || targetAll)
            {
                BattleUnitModel bestAlly = null;
                float bestAllyScore = float.NegativeInfinity;
                if (allies != null)
                {
                    for (int i = 0; i < allies.Count; i++)
                    {
                        var a = allies[i];
                        if (a == null || a.IsKnockout() || a.IsBreakLifeZero())
                            continue;
                        if (a == ally && !targetSelf)
                            continue;
                        if (!card.IsValidTarget(ally, card, a))
                            continue;
                        float hpRatio = a.MaxHp > 0 ? a.hp / (float)a.MaxHp : 1f;
                        int emo = a.emotionDetail != null ? a.emotionDetail.EmotionLevel : 0;
                        int diceCnt = a.speedDiceResult != null ? a.speedDiceResult.Count : 1;
                        float sc = emo * 10f + diceCnt * 15f + (1f - hpRatio) * 20f;
                        if (a == ally) sc += 2f;
                        if (sc > bestAllyScore)
                        {
                            bestAllyScore = sc;
                            bestAlly = a;
                        }
                    }
                }
                if (bestAlly != null)
                    return bestAlly;
                if (onlyAlly)
                    return null;
            }

            if (targetSelf && card.IsValidTarget(ally, card, ally))
                return ally;

            if (enemies != null)
            {
                BattleUnitModel bestEnemy = null;
                float bestEnemyScore = float.NegativeInfinity;
                for (int i = 0; i < enemies.Count; i++)
                {
                    var e = enemies[i];
                    if (e == null || e.IsKnockout() || !e.IsTargetable(ally))
                        continue;
                    int eid = e.UnitData?.unitData?.EnemyUnitId?.id ?? 0;
                    if (eid == 9050401 || eid == 9050541)
                        continue;
                    if (!card.IsValidTarget(ally, card, e))
                        continue;
                    float sc = e.IsBreakLifeZero() ? 100f : (e.MaxHp > 0 ? (1f - e.hp / (float)e.MaxHp) * 50f : 10f);
                    if (sc > bestEnemyScore)
                    {
                        bestEnemyScore = sc;
                        bestEnemy = e;
                    }
                }
                if (bestEnemy != null)
                    return bestEnemy;
            }

            if (fallbackEnemy != null && card.IsValidTarget(ally, card, fallbackEnemy))
            {
                int fbId = fallbackEnemy.UnitData?.unitData?.EnemyUnitId?.id ?? 0;
                if (fbId != 9050401 && fbId != 9050541)
                    return fallbackEnemy;
            }
            return targetSelf ? ally : null;
        }

        private static bool CardHasStandbyDie(BattleDiceCardModel card)
        {
            var dice = card?.GetBehaviourList();
            if (dice == null) return false;
            for (int i = 0; i < dice.Count; i++)
            {
                if (dice[i] != null && dice[i].Type == BehaviourType.Standby)
                    return true;
            }
            return false;
        }

        private static bool CardHasCounterAttackDie(BattleDiceCardModel card)
        {
            var dice = card?.GetBehaviourList();
            if (dice == null) return false;
            for (int i = 0; i < dice.Count; i++)
            {
                var d = dice[i];
                if (d != null && d.Type == BehaviourType.Standby
                    && d.Detail != BehaviourDetail.Guard && d.Detail != BehaviourDetail.Evasion)
                    return true;
            }
            return false;
        }

        private static bool AllyTargetedByPunishingBird(BattleUnitModel ally, BattleUnitModel birdUnit, List<EnemyThreat> threats)
        {
            if (ally == null || birdUnit == null || threats == null) return false;
            for (int i = 0; i < threats.Count; i++)
            {
                var thr = threats[i];
                if (thr != null && thr.Enemy == birdUnit && thr.TargetAlly == ally)
                    return true;
            }
            return false;
        }

        private static bool AllyHoldsSmallBirdLockAnyZone(BattleUnitModel ally)
        {
            var all = ally?.allyCardDetail?.GetAllDeck();
            if (all != null)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    if ((all[i]?.GetID()?.id ?? 0) == 980224)
                        return true;
                }
            }
            return AllyHoldsSmallBirdLock(ally);
        }

        private static bool AllyHoldsSmallBirdLock(BattleUnitModel ally)
        {
            var hand = ally?.allyCardDetail?.GetHand();
            if (hand == null) return false;
            for (int i = 0; i < hand.Count; i++)
            {
                if ((hand[i]?.GetID()?.id ?? 0) == 980224)
                    return true;
            }
            return false;
        }

        private static bool CardMayDiscardHand(BattleDiceCardModel card)
        {
            if (card == null) return false;
            string cardScript = card.XmlData?.Script;
            if (!string.IsNullOrEmpty(cardScript)
                && (cardScript.IndexOf("discard", StringComparison.OrdinalIgnoreCase) >= 0
                    || cardScript.IndexOf("thumbbullet", StringComparison.OrdinalIgnoreCase) >= 0))
                return true;
            var dice = card.GetBehaviourList();
            if (dice != null)
            {
                for (int i = 0; i < dice.Count; i++)
                {
                    string ds = dice[i]?.Script;
                    if (!string.IsNullOrEmpty(ds) && ds.IndexOf("discard", StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }
            return false;
        }

        private static bool AllyTargetedByNullifiedReverseScale(BattleUnitModel ally, List<EnemyThreat> threats)
        {
            if (ally == null || threats == null) return false;
            for (int i = 0; i < threats.Count; i++)
            {
                var thr = threats[i];
                if (thr != null && thr.IsReverseScale && thr.TargetAlly == ally
                    && thr.Enemy != null && thr.Enemy.IsNullifyPower()
                    && !thr.Enemy.IsBreakLifeZero()
                    && (thr.Enemy.breakDetail == null || thr.Enemy.breakDetail.breakGauge > 90)
                    && thr.Enemy.hp > 90f)
                {
                    return true;
                }
            }
            return false;
        }

        private static bool HasActiveTurnTimer()
        {
            if (SingletonBehavior<BattleSceneRoot>.Instance?.currentMapObject is ThePriceOfSilenceMapManager)
                return true;
            var bom = BattleObjectManager.instance;
            if (bom == null) return false;
            var enemies = bom.GetAliveList(Faction.Enemy);
            if (enemies != null)
            {
                for (int i = 0; i < enemies.Count; i++)
                {
                    int eid = enemies[i]?.UnitData?.unitData?.EnemyUnitId?.id ?? 0;
                    if (eid == 9090201) return true;
                }
            }
            var allies = bom.GetAliveList(Faction.Player);
            if (allies != null)
            {
                for (int i = 0; i < allies.Count; i++)
                {
                    if (GetCustomBufStack<BattleUnitBuf_Silence_TimeOut>(allies[i]) > 0)
                        return true;
                }
            }
            return false;
        }

        private static int GetMinPlayableCost(AllyPlanState st, HashSet<BattleDiceCardModel> sharedUsedFloorEgo)
        {
            int minCost = int.MaxValue;
            for (int ci = 0; ci < st.Candidates.Count; ci++)
            {
                var cc = st.Candidates[ci].Card;
                if (cc == null || st.UsedCards.Contains(cc) || sharedUsedFloorEgo.Contains(cc))
                    continue;
                if (!st.Ally.CheckCardAvailableForPlayer(cc))
                    continue;
                var cspec = cc.GetSpec();
                if (cspec != null && cspec.Ranged == CardRange.Instance)
                    continue;
                int c = cc.GetCost();
                if (c < minCost) minCost = c;
            }
            return minCost;
        }

        private void PlanAndSlotCards(bool triggeredByHotkey)
        {
            var bom = BattleObjectManager.instance;
            if (bom == null) return;

            var allies = bom.GetAliveList(Faction.Player);
            var enemies = bom.GetAliveList(Faction.Enemy);
            if (allies == null || enemies == null || allies.Count == 0 || enemies.Count == 0)
                return;

            var threats = CollectEnemyThreats(enemies);
            var intercepted = new Dictionary<string, InterceptInfo>();
            var queuedDmg = new Dictionary<int, float>();

            // Mark enemy slots already clashed by any manual/pre-slotted librarian cards
            for (int ai = 0; ai < allies.Count; ai++)
            {
                var ally = allies[ai];
                if (ally?.cardSlotDetail?.cardAry == null) continue;
                var ary = ally.cardSlotDetail.cardAry;
                for (int s = 0; s < ary.Count; s++)
                {
                    var existing = ary[s];
                    if (existing != null && existing.target != null && existing.target.faction == Faction.Enemy)
                    {
                        int eIdx = enemies.IndexOf(existing.target);
                        if (eIdx >= 0)
                        {
                            string key = eIdx + ":" + existing.targetSlotOrder;
                            int spd = ally.speedDiceResult != null && s < ally.speedDiceResult.Count ? ally.GetSpeed(s) : 0;
                            float winR = 0.5f;
                            float sweepP = 0.5f;
                            var thr = FindThreat(threats, eIdx, existing.targetSlotOrder);
                            if (thr != null && existing.card != null)
                            {
                                var es = existing.card.GetSpec();
                                var ce = EvaluateClash(
                                    ally, existing.card.GetBehaviourList(), es != null && es.Ranged == CardRange.Far,
                                    existing.target, thr.Dice, thr.IsRanged);
                                winR = ce.winRatio;
                                sweepP = ce.allWinOrDrawProb;
                            }
                            if (!intercepted.TryGetValue(key, out var cur) || spd > cur.Speed)
                                intercepted[key] = new InterceptInfo { Speed = spd, WinRatio = winR, AllWinOrDrawProb = sweepP };
                        }
                    }
                }
            }

            var scCtx = StageController.Instance;
            int activeStageId = scCtx?.GetStageModel()?.ClassInfo?.id != null ? scCtx.GetStageModel().ClassInfo.id.id : 0;
            var curMap = BattleSceneRoot.Instance != null ? BattleSceneRoot.Instance.currentMapObject : null;
            bool avoidRepeatCard = activeStageId == 201002 || curMap is TeddyMapManager;
            bool isFairyFestival = activeStageId == 201003 || curMap is FairyFestivalMapManager;
            BattleUnitModel fairyQueen = isFairyFestival ? FindFairyQueen(enemies) : null;
            var floorEgoHand = SpecialCardListModel.Instance != null ? SpecialCardListModel.Instance.GetHand() : null;
            var sharedUsedFloorEgo = new HashSet<BattleDiceCardModel>();
            TryGetQohState(enemies, out BattleUnitModel qohUnit, out bool qohIsHuman, out int qohHysteria, out int qohAreaRound);
            BattleUnitModel qohActiveHuman = qohIsHuman ? qohUnit : null;
            bool qohArcanaNextRound = qohUnit != null && !qohUnit.IsBreakLifeZero() && qohAreaRound == 3;
            TryGetKodState(enemies, out BattleUnitModel kodUnit, out PassiveAbility_502011.Phase kodPhase, out BattleUnitModel blessedSword);
            TryGetRedHoodState(enemies, out BattleUnitModel redUnit, out BattleUnitModel wolfUnit, out bool redPermanentRage, out bool _);
            var bossCtx = BuildBossCombatContext(activeStageId, scCtx, enemies, redUnit, wolfUnit);
            if (bossCtx.IsPunishingBirdFight)
            {
                for (int ei = 0; ei < enemies.Count; ei++)
                {
                    var e = enemies[ei];
                    if (e != null && !e.IsKnockout() && UnitHasPassive<PassiveAbility_802021>(e))
                    {
                        bossCtx.PunishingBirdKeepersAlive = true;
                        break;
                    }
                }
                if (bossCtx.PunishingBirdUnit != null)
                {
                    bossCtx.PunishingBirdIndex = enemies.IndexOf(bossCtx.PunishingBirdUnit);
                    for (int ti = 0; ti < threats.Count; ti++)
                    {
                        var th = threats[ti];
                        if (th != null && th.Enemy == bossCtx.PunishingBirdUnit && (th.CardData?.card?.GetID()?.id ?? 0) == 980212)
                        {
                            bossCtx.PunishingBirdEnraged = true;
                            break;
                        }
                    }
                }
                // Prefer the highest-HP non-staggered ally holding Forest Keeper's Lock (980224).
                BattleUnitModel bestUnstagHolder = null;
                BattleUnitModel bestAnyHolder = null;
                for (int ai = 0; ai < allies.Count; ai++)
                {
                    var a = allies[ai];
                    var h = a?.allyCardDetail?.GetHand();
                    if (a == null || a.IsKnockout() || h == null) continue;
                    bool holdsLock = false;
                    for (int hi = 0; hi < h.Count; hi++)
                    {
                        if ((h[hi]?.GetID()?.id ?? 0) == 980224)
                        {
                            holdsLock = true;
                            break;
                        }
                    }
                    if (!holdsLock) continue;
                    if (bestAnyHolder == null || a.hp > bestAnyHolder.hp)
                        bestAnyHolder = a;
                    if (!a.IsBreakLifeZero() && (bestUnstagHolder == null || a.hp > bestUnstagHolder.hp))
                        bestUnstagHolder = a;
                }
                bossCtx.AllyHoldingSmallBirdEvade = bestUnstagHolder ?? bestAnyHolder;
                if (!bossCtx.PunishingBirdKeepersAlive && bossCtx.PunishingBirdUnit != null)
                {
                    var lockInfo = new List<string>();
                    for (int ai = 0; ai < allies.Count; ai++)
                    {
                        var a = allies[ai];
                        if (a == null || a.IsKnockout()) continue;
                        int inHand = 0, inAll = 0;
                        var hh = a.allyCardDetail?.GetHand();
                        if (hh != null) for (int k = 0; k < hh.Count; k++) if ((hh[k]?.GetID()?.id ?? 0) == 980224) inHand++;
                        var ha = a.allyCardDetail?.GetAllDeck();
                        if (ha != null) for (int k = 0; k < ha.Count; k++) if ((ha[k]?.GetID()?.id ?? 0) == 980224) inAll++;
                        if (inAll > 0 || inHand > 0)
                            lockInfo.Add((a.UnitData?.unitData?.name ?? "?") + "(h=" + inHand + ",all=" + inAll + ",hp=" + (int)a.hp + ")");
                    }
                    SafeLog("[XRAY-LOCK] R" + (scCtx != null ? scCtx.RoundTurn : 0) + " enraged=" + bossCtx.PunishingBirdEnraged + " holders=[" + string.Join(",", lockInfo) + "]");
                }
            }
            for (int ti = 0; ti < threats.Count; ti++)
            {
                int tid = threats[ti]?.CardData?.card?.GetID()?.id ?? 0;
                if (tid == 9905215 || tid == 9905216 || tid == 9905217)
                {
                    bossCtx.HasFatalDespairSwords = true;
                    break;
                }
            }
            int roundNum = scCtx != null ? scCtx.RoundTurn : 0;
            if (!_loadoutLoggedForBattle)
                TryLogBattleStartLoadout(scCtx);
            CaptureRoundSnapshot();
            string roundStateLine = FormatRoundStateLine(roundNum, enemies, allies, qohUnit, qohIsHuman, qohHysteria, kodUnit, kodPhase, blessedSword);

            var logMoves = new List<string>();
            var xrayPicks = new List<string>();
            var allyStates = new List<AllyPlanState>(allies.Count);

            // Pass 1: Gather per-ally state, play safe Instant (On-Play) pages, and collect open Speed Dice
            for (int ai = 0; ai < allies.Count; ai++)
            {
                var ally = allies[ai];
                if (ally == null || ally.IsKnockout() || ally.IsBreakLifeZero() || ally.turnState == BattleUnitTurnState.BREAK)
                    continue;
                if (ally.allyCardDetail == null || ally.cardSlotDetail == null || ally.speedDiceResult == null)
                    continue;

                var hand = ally.allyCardDetail.GetHand();
                var personalEgo = ally.personalEgoDetail != null ? ally.personalEgoDetail.GetHand() : null;
                var usedCards = new HashSet<BattleDiceCardModel>();
                var usedCardXmlIds = new HashSet<int>();
                var ary = ally.cardSlotDetail.cardAry;
                if (ary != null)
                {
                    for (int s = 0; s < ary.Count; s++)
                    {
                        if (ary[s] != null && ary[s].card != null)
                        {
                            usedCards.Add(ary[s].card);
                            var existIdObj = ary[s].card.GetID();
                            if (existIdObj != null)
                                usedCardXmlIds.Add(existIdObj.id);
                        }
                    }
                }
                string allyName = ally.UnitData?.unitData?.name ?? ("Ally" + ai);
                bool isSynced = ally.bufListDetail != null && ally.bufListDetail.HasAssimilation();

                var allCandidates = new List<CandidateCard>();
                if (hand != null)
                {
                    for (int i = 0; i < hand.Count; i++)
                        if (hand[i] != null) allCandidates.Add(new CandidateCard { Card = hand[i], IsEgo = false });
                }
                if (personalEgo != null)
                {
                    for (int i = 0; i < personalEgo.Count; i++)
                    {
                        var pc = personalEgo[i];
                        if (pc != null && (!isSynced || !IsSyncEgoCard(pc)))
                            allCandidates.Add(new CandidateCard { Card = pc, IsEgo = true });
                    }
                }
                if (floorEgoHand != null)
                {
                    for (int i = 0; i < floorEgoHand.Count; i++)
                    {
                        var fc = floorEgoHand[i];
                        if (fc != null && !sharedUsedFloorEgo.Contains(fc) && (!isSynced || !IsSyncEgoCard(fc)))
                            allCandidates.Add(new CandidateCard { Card = fc, IsEgo = true });
                    }
                }
                if (allCandidates.Count == 0)
                    continue;

                int simLight = Math.Max(0, ally.cardSlotDetail.PlayPoint - ally.cardSlotDetail.ReservedPlayPoint);
                int massReserveLight = 0;
                if (threats != null)
                {
                    for (int ti = 0; ti < threats.Count; ti++)
                    {
                        var th = threats[ti];
                        if (th != null && th.IsMassAttack && (th.TargetAlly == null || th.TargetAlly == ally))
                        {
                            massReserveLight = 2;
                            break;
                        }
                    }
                }
                var attemptedInstances = new HashSet<BattleDiceCardModel>();
                int instantCastCount = 0;
                BattleUnitModel instantTarget = FindFirstTargetableEnemy(ally, enemies);

                for (int ci = 0; ci < allCandidates.Count && instantCastCount < 8; ci++)
                {
                    var cand = allCandidates[ci].Card;
                    var cSpec = cand.GetSpec();
                    if (cSpec == null || cSpec.Ranged != CardRange.Instance)
                        continue;
                    if (usedCards.Contains(cand) || sharedUsedFloorEgo.Contains(cand) || attemptedInstances.Contains(cand))
                        continue;
                    attemptedInstances.Add(cand);

                    int cardCost = cand.GetCost();
                    if (cardCost > simLight || !ally.CheckCardAvailableForPlayer(cand))
                        continue;
                    if (GetResourcePenalty(ally, cand) < -5f)
                        continue;
                    if (IsSelfImmobilizeCard(cand) && !ally.IsImmune(KeywordBuf.Stun))
                        continue;

                    string scriptName = cand.XmlData != null ? cand.XmlData.Script : null;
                    int instCardId = cand.GetID() != null ? cand.GetID().id : 0;
                    // Never trigger Price of Silence's 25% team-wide HP drain card (990204 / hokma2_librarian).
                    if (instCardId == 990204 || string.Equals(scriptName, "hokma2_librarian", StringComparison.OrdinalIgnoreCase))
                        continue;

                    bool isSilenceCard = string.Equals(scriptName, "silence_emotion_silence", StringComparison.OrdinalIgnoreCase);
                    if (isSilenceCard)
                    {
                        bool safeHp = ally.MaxHp > 0 && ally.hp > ally.MaxHp * 0.35f;
                        bool hasTimeOut = GetCustomBufStack<BattleUnitBuf_Silence_TimeOut>(ally) > 0;
                        bool hasUrgentThreat = false;
                        if (threats != null)
                        {
                            for (int ti = 0; ti < threats.Count; ti++)
                            {
                                var th = threats[ti];
                                if (th != null && (th.IsMassAttack || (th.Enemy?.emotionDetail != null && th.Enemy.emotionDetail.EmotionLevel >= 3)))
                                {
                                    hasUrgentThreat = true;
                                    break;
                                }
                            }
                        }
                        if (!safeHp || (!hasTimeOut && !hasUrgentThreat))
                            continue;
                    }
                    else if (string.Equals(scriptName, "silence_emotion_haste", StringComparison.OrdinalIgnoreCase))
                    {
                        if (ally.MaxHp <= 0 || ally.hp <= ally.MaxHp * 0.30f)
                            continue;
                    }
                    else if (string.Equals(scriptName, "emotion_small_beak", StringComparison.OrdinalIgnoreCase))
                    {
                        if (simLight >= 2 || ally.MaxHp <= 0 || ally.hp <= ally.MaxHp * 0.25f)
                            continue;
                    }
                    else if (string.Equals(scriptName, "emotion_martyr", StringComparison.OrdinalIgnoreCase))
                    {
                        if (ally.MaxHp <= 0 || ally.hp <= ally.MaxHp * 0.35f)
                            continue;
                    }
                    else if (string.Equals(scriptName, "yanInstantEnergy", StringComparison.OrdinalIgnoreCase))
                    {
                        // Spending this when not starved steals Light from next round.
                        if (simLight > 0)
                            continue;
                    }
                    else if (string.Equals(scriptName, "black_4th_afterimage", StringComparison.OrdinalIgnoreCase))
                    {
                        bool hasNeg = ally.bufListDetail != null && ally.bufListDetail.GetActivatedBufList()
                            .Exists(b => b != null && !b.IsDestroyed() && b.positiveType == BufPositiveType.Negative);
                        if (!hasNeg)
                            continue;
                    }
                    else if (cardCost > 0 && massReserveLight > 0 && simLight - cardCost < massReserveLight)
                    {
                        // Preserve Light needed to answer an incoming Mass Attack.
                        continue;
                    }

                    BattleUnitModel chosenTarget = PickBestInstanceTarget(ally, cand, allies, enemies, instantTarget, isSilenceCard);
                    if (chosenTarget == null)
                        continue;

                    try
                    {
                        ally.cardOrder = 0;
                        ally.cardSlotDetail.AddCard(cand, chosenTarget, 0, false);
                        usedCards.Add(cand);
                        instantCastCount++;
                        if (cand.XmlData != null && cand.XmlData.IsFloorEgo())
                            sharedUsedFloorEgo.Add(cand);
                        simLight = Math.Max(0, ally.cardSlotDetail.PlayPoint - ally.cardSlotDetail.ReservedPlayPoint);
                        string tgtName = chosenTarget.UnitData?.unitData?.name ?? "target";
                        logMoves.Add(allyName + "[Instant->" + tgtName + "]=" + cand.GetName() + "(c" + cardCost + ")");
                    }
                    catch (Exception iex)
                    {
                        AutoBattleLog.Write("Instant card error (" + cand.GetName() + "): " + iex.Message);
                    }
                }

                var openSlots = new List<int>();
                for (int sIdx = 0; sIdx < ally.speedDiceResult.Count; sIdx++)
                {
                    var sd = ally.speedDiceResult[sIdx];
                    if (sd != null && !sd.breaked && sd.isControlable && (ary == null || sIdx >= ary.Count || ary[sIdx] == null))
                        openSlots.Add(sIdx);
                }
                if (openSlots.Count == 0)
                    continue;

                bool hasKogFragment = false;
                int wisdomCount = 0;
                int giftCount = 0;
                if (hand != null)
                {
                    for (int hi = 0; hi < hand.Count; hi++)
                    {
                        var hc = hand[hi];
                        int hId = hc?.GetID()?.id ?? 0;
                        if (hId == 902522 || hId == 902523) hasKogFragment = true;
                        else if (hId == 901902) wisdomCount++;
                        else if (hId == 9903451 || hId == 9903452 || hId == 902451 || hId == 902452) giftCount++;
                    }
                }
                bool hasGiftHeartBuf = false;
                var aBufs = ally.bufListDetail?.GetActivatedBufList();
                if (aBufs != null)
                {
                    for (int bi = 0; bi < aBufs.Count; bi++)
                    {
                        if (aBufs[bi] is BattleUnitBuf_Latitia_Heart || aBufs[bi] is BattleUnitBuf_Latitia_Heart_Final)
                        {
                            hasGiftHeartBuf = true;
                            break;
                        }
                    }
                }

                List<BattleUnitModel> fixedTargets = ally.GetFixedTargets();
                if (fixedTargets != null && fixedTargets.Count > 0)
                {
                    // Ignore dead/untargetable fixedTarget entries (e.g. BigBird_Eye after its caster dies)
                    // so the ally never deadlocks with "no legal moves".
                    var liveFixed = new List<BattleUnitModel>();
                    for (int fi = 0; fi < fixedTargets.Count; fi++)
                    {
                        var ft = fixedTargets[fi];
                        if (ft != null && !ft.IsDead() && !ft.IsKnockout() && ft.IsTargetable(ally))
                            liveFixed.Add(ft);
                    }
                    fixedTargets = liveFixed.Count > 0 ? liveFixed : null;
                }
                allyStates.Add(new AllyPlanState
                {
                    Ally = ally,
                    AllyIndex = ai,
                    AllyName = allyName,
                    IsQohVillain = qohActiveHuman != null && IsQueenVillain(ally),
                    Candidates = allCandidates,
                    UsedCards = usedCards,
                    UsedCardXmlIds = usedCardXmlIds,
                    SimLight = simLight,
                    HandCount = hand != null ? hand.Count : 0,
                    FixedTargets = fixedTargets,
                    OpenSlots = openSlots,
                    PrevCardId = _lastPlayedCardIdByUnit.TryGetValue(ally.index, out int prevId) ? prevId : -1,
                    HasKogFragment = hasKogFragment,
                    WisdomCount = wisdomCount,
                    GiftCount = giftCount,
                    HasGiftHeartBuf = hasGiftHeartBuf
                });
            }

            int totalOpenSlots = 0;
            int controllableAllies = 0;
            for (int si = 0; si < allyStates.Count; si++)
            {
                if (allyStates[si].OpenSlots.Count > 0)
                {
                    controllableAllies++;
                    totalOpenSlots += allyStates[si].OpenSlots.Count;
                }
            }

            // Pass 2: Global best-move-first across all remaining open librarian Speed Dice
            bool massPriorityActive = true;
            int queuedFloorEgoMassCount = 0;
            while (true)
            {
                for (int si = 0; si < allyStates.Count; si++)
                    allyStates[si].MinPlayableCost = allyStates[si].OpenSlots.Count > 0 ? GetMinPlayableCost(allyStates[si], sharedUsedFloorEgo) : int.MaxValue;

                var incomingMassBuffer = new List<EnemyThreat>(4);
                bool massOnly = false;
                if (massPriorityActive)
                {
                    for (int si = 0; si < allyStates.Count && !massOnly; si++)
                    {
                        var stCheck = allyStates[si];
                        for (int oi = 0; oi < stCheck.OpenSlots.Count; oi++)
                        {
                            FindIncomingMassThreats(threats, stCheck.Ally, stCheck.OpenSlots[oi], incomingMassBuffer);
                            if (incomingMassBuffer.Count > 0)
                            {
                                massOnly = true;
                                break;
                            }
                        }
                    }
                }

                AllyPlanState bestState = null;
                int bestOpenIdx = -1;
                int bestSlotIdx = -1;
                int bestMySpeed = 0;
                BattleDiceCardModel bestCard = null;
                BattleUnitModel bestTarget = null;
                int bestTargetSlot = 0;
                bool bestIsClash = false;
                bool bestIsMass = false;
                float bestWinRatio = 0.5f;
                float bestSweepProb = 1f;
                float bestExpectedHpDmg = 0f;
                int bestEnemyIdx = -1;
                float bestScore = massOnly ? float.NegativeInfinity : -50f;
                EnemyThreat bestThreat = null;
                bool bestIsEgo = false;
                bool bestRepeatedTeddy = false;
                float runnerScore = float.NegativeInfinity;
                string runnerAllyName = null;
                int runnerSlotIdx = -1;
                string runnerCardName = null;
                int runnerEnemySlot = -1;
                string runnerTargetName = null;

                for (int si = 0; si < allyStates.Count; si++)
                {
                    var st = allyStates[si];
                    var ally = st.Ally;
                    int remainingOpenDice = st.OpenSlots.Count;
                    if (remainingOpenDice == 0) continue;

                    for (int oi = 0; oi < remainingOpenDice; oi++)
                    {
                        int sIdx = st.OpenSlots[oi];
                        int mySpeed = ally.GetSpeed(sIdx);
                        FindIncomingMassThreats(threats, ally, sIdx, incomingMassBuffer);
                        EnemyThreat incomingMass = incomingMassBuffer.Count > 0 ? incomingMassBuffer[0] : null;
                        if (massOnly && incomingMass == null)
                            continue;
                        if (!massPriorityActive && incomingMass != null)
                            continue;

                        bool hasCheaperCard = false;
                        int playableMassAnswers = 0;
                        bool hasPlayableNonMass = false;
                        for (int ci = 0; ci < st.Candidates.Count; ci++)
                        {
                            var cc = st.Candidates[ci].Card;
                            if (cc == null || st.UsedCards.Contains(cc) || sharedUsedFloorEgo.Contains(cc))
                                continue;
                            if (cc.GetCost() > st.SimLight || !ally.CheckCardAvailableForPlayer(cc))
                                continue;
                            var cspec = cc.GetSpec();
                            if (cspec != null && cspec.Ranged == CardRange.Instance)
                                continue;
                            if (cc.GetCost() <= Math.Min(2, st.SimLight))
                                hasCheaperCard = true;
                            if (qohArcanaNextRound && incomingMass == null)
                            {
                                if (GetCardDiceSum(ally, cc.GetBehaviourList()) >= 13f)
                                    playableMassAnswers++;
                                else
                                    hasPlayableNonMass = true;
                            }
                        }
                        bool holdLastMassAnswer = qohArcanaNextRound && incomingMass == null && playableMassAnswers == 1 && hasPlayableNonMass;

                        var otherInterceptorsByKey = new Dictionary<string, int>();
                        for (int ti = 0; ti < threats.Count; ti++)
                        {
                            var thr = threats[ti];
                            if (thr == null || thr.IsMassAttack) continue;
                            string key = thr.EnemyIndex + ":" + thr.Slot;
                            if (intercepted.ContainsKey(key) || otherInterceptorsByKey.ContainsKey(key))
                                continue;
                            otherInterceptorsByKey[key] = CountOtherInterceptors(allyStates, st, sIdx, thr);
                        }

                        for (int ci = 0; ci < st.Candidates.Count; ci++)
                        {
                            var cand = st.Candidates[ci];
                            var card = cand.Card;
                            if (card == null || st.UsedCards.Contains(card) || sharedUsedFloorEgo.Contains(card))
                                continue;
                            if (card.GetCost() > st.SimLight)
                                continue;
                            if (!ally.CheckCardAvailableForPlayer(card))
                                continue;

                            var spec = card.GetSpec();
                            if (spec != null && spec.Ranged == CardRange.Instance)
                                continue;

                            var cardIdObj = card.GetID();
                            int cardXmlId = cardIdObj != null ? cardIdObj.id : 0;
                            // Hard-veto Price of Silence in-battle Silence card (990204 / hokma2_librarian): triggers 25% team HP drain.
                            if (cardXmlId == 990204 || string.Equals(card.XmlData?.Script, "hokma2_librarian", StringComparison.OrdinalIgnoreCase))
                                continue;
                            // Xiao Reverse Scale Counter-Die Guard: never leave a Counter/Standby die on an ally targeted by Reverse Scale during NullifyPower.
                            if (bossCtx.IsXiaoFight && AllyTargetedByNullifiedReverseScale(ally, threats) && CardHasStandbyDie(card))
                                continue;
                            // Punishing Bird (208002): Counter-Attack dice trigger +50 Power retaliation against Peck/Punishment!.
                            if (bossCtx.IsPunishingBirdFight && AllyTargetedByPunishingBird(ally, bossCtx.PunishingBirdUnit, threats) && CardHasCounterAttackDie(card))
                                continue;
                            if (bossCtx.IsPunishingBirdFight && AllyHoldsSmallBirdLock(ally) && CardMayDiscardHand(card))
                                continue;
                            // Never fire indiscriminate team-kill E.G.O. (e.g. Blind Rage / CardAffection.All) while teammates are alive.
                            if (spec != null && spec.affection == CardAffection.All && allies.Count > 1)
                                continue;
                            bool repeatedForTeddy = avoidRepeatCard && cardXmlId != 0 && (cardXmlId == st.PrevCardId || st.UsedCardXmlIds.Contains(cardXmlId));
                            bool isMass = spec != null && (spec.Ranged == CardRange.FarArea || spec.Ranged == CardRange.FarAreaEach);
                            // Tiphereth Phase 2 Fatal swords (9905215-9905217): Mass Attacks stagger them before clashes stick all 3.
                            if (bossCtx.HasFatalDespairSwords && isMass)
                                continue;
                            if (incomingMass != null && isMass)
                                continue;
                            if (cand.IsEgo && isMass)
                            {
                                if (queuedFloorEgoMassCount > 0)
                                    continue;
                                if (enemies.Count == 1 && enemies[0] != null && enemies[0].hp <= 45f && !enemies[0].IsInvincibleHp(ally))
                                    continue;
                            }

                            for (int ei = 0; ei < enemies.Count; ei++)
                            {
                                var enemy = enemies[ei];
                                if (enemy == null || enemy.IsKnockout() || !enemy.IsTargetable(ally))
                                    continue;
                                if (st.FixedTargets != null && st.FixedTargets.Count > 0 && !st.FixedTargets.Contains(enemy))
                                    continue;
                                int slotCount = enemy.speedDiceResult != null && enemy.speedDiceResult.Count > 0
                                    ? enemy.speedDiceResult.Count
                                    : 1;
                                if (!enemy.IsTargetable_theLast() && slotCount > 1)
                                    slotCount = 1;

                                for (int eSlot = 0; eSlot < slotCount; eSlot++)
                                {
                                    if (!BattleUnitModel.IsTargetableUnit(card, ally, enemy, eSlot))
                                        continue;

                                    EnemyThreat threat = FindThreat(threats, ei, eSlot);
                                    bool isClash = false;
                                    int otherInterceptors = 0;
                                    if (!isMass && threat != null && !threat.IsMassAttack)
                                    {
                                        bool targetingMeHere = threat.TargetAlly == ally && threat.TargetAllySlot == sIdx;
                                        bool canRedirect = threat.Speed < 999
                                            && mySpeed > threat.Speed
                                            && ally.CanChangeAttackTarget(enemy, sIdx, eSlot)
                                            && enemy.AllowTargetChanging(ally, eSlot);
                                        isClash = targetingMeHere || canRedirect;
                                        if (isClash)
                                            otherInterceptorsByKey.TryGetValue(ei + ":" + eSlot, out otherInterceptors);
                                    }

                                    float score = ScoreMove(
                                        ally, sIdx, mySpeed, card, cardXmlId, cand.IsEgo, enemy, ei, eSlot,
                                        threat, threats, incomingMassBuffer, isClash, isMass, intercepted, queuedDmg,
                                        otherInterceptors, st.SimLight, remainingOpenDice, hasCheaperCard,
                                        st.HandCount, st.HasKogFragment, st.WisdomCount, st.GiftCount, st.HasGiftHeartBuf,
                                        enemies, bossCtx,
                                        repeatedForTeddy, fairyQueen, qohActiveHuman, qohHysteria, st.IsQohVillain,
                                        kodUnit, kodPhase, blessedSword,
                                        redUnit, wolfUnit, redPermanentRage,
                                        holdLastMassAnswer, out bool effectiveIsClash, out float winRatio, out float sweepProb, out float expectedHpDmg);

                                    if (float.IsNegativeInfinity(score))
                                        continue;

                                    if (score > bestScore)
                                    {
                                        if (bestCard != null && (bestState != st || bestSlotIdx != sIdx || bestCard != card))
                                        {
                                            runnerScore = bestScore;
                                            runnerAllyName = bestState != null ? bestState.AllyName : null;
                                            runnerSlotIdx = bestSlotIdx;
                                            runnerCardName = bestCard.GetName();
                                            runnerTargetName = bestTarget?.UnitData?.unitData?.name ?? "Enemy";
                                            runnerEnemySlot = bestTargetSlot;
                                        }
                                        bestScore = score;
                                        bestState = st;
                                        bestOpenIdx = oi;
                                        bestSlotIdx = sIdx;
                                        bestMySpeed = mySpeed;
                                        bestCard = card;
                                        bestTarget = enemy;
                                        bestTargetSlot = eSlot;
                                        bestIsClash = effectiveIsClash;
                                        bestIsMass = isMass;
                                        bestWinRatio = winRatio;
                                        bestSweepProb = sweepProb;
                                        bestExpectedHpDmg = expectedHpDmg;
                                        bestEnemyIdx = ei;
                                        bestThreat = threat;
                                        bestIsEgo = cand.IsEgo;
                                        bestRepeatedTeddy = repeatedForTeddy;
                                    }
                                    else if (score > runnerScore && (bestState != st || bestSlotIdx != sIdx || bestCard != card))
                                    {
                                        runnerScore = score;
                                        runnerAllyName = st.AllyName;
                                        runnerSlotIdx = sIdx;
                                        runnerCardName = card.GetName();
                                        runnerTargetName = enemy.UnitData?.unitData?.name ?? "Enemy";
                                        runnerEnemySlot = eSlot;
                                    }
                                }
                            }
                        }
                    }
                }

                if (bestState == null || bestCard == null || bestTarget == null)
                {
                    if (massOnly)
                    {
                        massPriorityActive = false;
                        continue;
                    }
                    // Fallback: if we have placed zero moves so far despite controllable open slots,
                    // accept the highest-scoring non-hard-vetoed legal move so we never stall idle.
                    if (logMoves.Count == 0 && totalOpenSlots > 0)
                    {
                        float fbScore = float.NegativeInfinity;
                        for (int si = 0; si < allyStates.Count; si++)
                        {
                            var st = allyStates[si];
                            if (st.OpenSlots.Count == 0) continue;
                            var ally = st.Ally;
                            int oi = 0;
                            int sIdx = st.OpenSlots[oi];
                            int mySpeed = ally.GetSpeed(sIdx);
                            for (int ci = 0; ci < st.Candidates.Count; ci++)
                            {
                                var cand = st.Candidates[ci];
                                var card = cand.Card;
                                if (card == null || st.UsedCards.Contains(card) || sharedUsedFloorEgo.Contains(card))
                                    continue;
                                if (card.GetCost() > st.SimLight || !ally.CheckCardAvailableForPlayer(card))
                                    continue;
                                var spec = card.GetSpec();
                                if (spec != null && spec.Ranged == CardRange.Instance)
                                    continue;
                                int cardXmlId = card.GetID() != null ? card.GetID().id : 0;
                                if (cardXmlId == 990204 || string.Equals(card.XmlData?.Script, "hokma2_librarian", StringComparison.OrdinalIgnoreCase))
                                    continue;
                                if (bossCtx.IsXiaoFight && AllyTargetedByNullifiedReverseScale(ally, threats) && CardHasStandbyDie(card))
                                    continue;
                                if (bossCtx.IsPunishingBirdFight && AllyTargetedByPunishingBird(ally, bossCtx.PunishingBirdUnit, threats) && CardHasCounterAttackDie(card))
                                    continue;
                                if (bossCtx.IsPunishingBirdFight && AllyHoldsSmallBirdLock(ally) && CardMayDiscardHand(card))
                                    continue;
                                if (spec != null && spec.affection == CardAffection.All && allies.Count > 1)
                                    continue;
                                bool isMass = spec != null && (spec.Ranged == CardRange.FarArea || spec.Ranged == CardRange.FarAreaEach);
                                if (bossCtx.HasFatalDespairSwords && isMass)
                                    continue;
                                for (int ei = 0; ei < enemies.Count; ei++)
                                {
                                    var enemy = enemies[ei];
                                    if (enemy == null || enemy.IsKnockout() || !enemy.IsTargetable(ally))
                                        continue;
                                    if (st.FixedTargets != null && st.FixedTargets.Count > 0 && !st.FixedTargets.Contains(enemy))
                                        continue;
                                    int slotCount = enemy.speedDiceResult != null && enemy.speedDiceResult.Count > 0 ? enemy.speedDiceResult.Count : 1;
                                    if (!enemy.IsTargetable_theLast() && slotCount > 1) slotCount = 1;
                                    for (int eSlot = 0; eSlot < slotCount; eSlot++)
                                    {
                                        if (!BattleUnitModel.IsTargetableUnit(card, ally, enemy, eSlot))
                                            continue;
                                        var thr = FindThreat(threats, ei, eSlot);
                                        bool isClash = !isMass && thr != null && !thr.IsMassAttack
                                            && ((thr.TargetAlly == ally && thr.TargetAllySlot == sIdx)
                                                || (thr.Speed < 999 && mySpeed > thr.Speed && ally.CanChangeAttackTarget(enemy, sIdx, eSlot) && enemy.AllowTargetChanging(ally, eSlot)));
                                        float s = isClash ? 10f - card.GetCost() : -card.GetCost();
                                        if (IsAllLightCostCard(card, cardXmlId))
                                            s -= 50f;
                                        if (bossCtx.IsPunishingBirdFight)
                                        {
                                            if (cardXmlId == 980224 && !(isClash && enemy == bossCtx.PunishingBirdUnit && (thr?.CardData?.card?.GetID()?.id ?? 0) == 980212))
                                                continue;
                                            if (enemy == bossCtx.PunishingBirdUnit)
                                            {
                                                if (bossCtx.PunishingBirdKeepersAlive)
                                                    continue;
                                                if (isClash && CountAttackDice(card.GetBehaviourList()) > 0 && cardXmlId != 980224)
                                                    continue;
                                                if (!isClash && (!AllyHoldsSmallBirdLockAnyZone(ally) || ally.IsBreakLifeZero() || bossCtx.PunishingBirdEnraged || CountAttackDice(card.GetBehaviourList()) == 0))
                                                    continue;
                                            }
                                        }
                                        if (bossCtx.IsGeburaFinalRedHood)
                                        {
                                            int gfEid = enemy.UnitData?.unitData?.EnemyUnitId?.id ?? 0;
                                            int gfAtk = CountAttackDice(card.GetBehaviourList());
                                            if (gfEid == 9060511 && enemy.hp <= 75f && gfAtk > 0)
                                                continue;
                                            if (gfEid == 9060512 && enemy.hp <= 45f && gfAtk > 0 && !isClash)
                                                continue;
                                        }
                                        if (bossCtx.IsBinahFinalFight && (enemy.UnitData?.unitData?.EnemyUnitId?.id ?? 0) == 9080521)
                                        {
                                            int eCard = thr?.CardData?.card?.GetID()?.id ?? 0;
                                            if (isClash && CountAttackDice(card.GetBehaviourList()) > 0 && (eCard == 9908211 || eCard == 9908213 || eCard == 9908214))
                                                continue;
                                        }
                                        if (bossCtx.IsWayBackHomeFight && (enemy.UnitData?.unitData?.EnemyUnitId?.id ?? 0) == 9070301)
                                            continue;
                                        if (isClash && thr != null && thr.IsReverseScale && enemy.IsNullifyPower())
                                            continue;
                                        if (s > fbScore)
                                        {
                                            fbScore = s;
                                            bestState = st;
                                            bestOpenIdx = oi;
                                            bestSlotIdx = sIdx;
                                            bestMySpeed = mySpeed;
                                            bestCard = card;
                                            bestTarget = enemy;
                                            bestTargetSlot = eSlot;
                                            bestIsClash = isClash;
                                            bestIsMass = isMass;
                                            bestWinRatio = 0.5f;
                                            bestSweepProb = 1f;
                                            bestExpectedHpDmg = 0f;
                                            bestEnemyIdx = ei;
                                        }
                                    }
                                }
                            }
                        }
                    }
                    if (bestState == null || bestCard == null || bestTarget == null)
                        break;
                }

                bestState.Ally.cardOrder = bestSlotIdx;
                int finalTargetSlot = bestState.Ally.ChangeTargetSlot(bestCard, bestTarget, bestSlotIdx, bestTargetSlot, bestState.Ally.TeamKill());
                bestState.Ally.cardSlotDetail.AddCard(bestCard, bestTarget, finalTargetSlot, false);
                bestState.SimLight = Math.Max(0, bestState.Ally.cardSlotDetail.PlayPoint - bestState.Ally.cardSlotDetail.ReservedPlayPoint);
                bestState.UsedCards.Add(bestCard);
                if (bestCard.XmlData != null && bestCard.XmlData.IsFloorEgo())
                {
                    sharedUsedFloorEgo.Add(bestCard);
                    if (bestIsMass)
                        queuedFloorEgoMassCount++;
                }
                var chosenIdObj = bestCard.GetID();
                int chosenXmlId = chosenIdObj != null ? chosenIdObj.id : 0;
                if (chosenXmlId != 0)
                {
                    bestState.UsedCardXmlIds.Add(chosenXmlId);
                    _lastPlayedCardIdByUnit[bestState.Ally.index] = chosenXmlId;
                }
                bestState.OpenSlots.RemoveAt(bestOpenIdx);

                if (bestIsClash && bestEnemyIdx >= 0)
                {
                    intercepted[bestEnemyIdx + ":" + finalTargetSlot] = new InterceptInfo
                    {
                        Speed = bestMySpeed,
                        WinRatio = bestWinRatio,
                        AllWinOrDrawProb = bestSweepProb
                    };
                }
                if (bestIsMass)
                {
                    var bDice = bestCard.GetBehaviourList();
                    for (int ei = 0; ei < enemies.Count; ei++)
                    {
                        var e = enemies[ei];
                        if (e == null || e.IsKnockout() || !e.IsTargetable(bestState.Ally) || e.IsInvincibleHp(bestState.Ally) || e.IsImmuneDmg() || (e.IsImmortal() && e.hp <= 1f))
                            continue;
                        float dmg = EstimateUnopposedDamage(bestState.Ally, bDice, e).hpDmg * 0.85f;
                        if (dmg > 0f)
                        {
                            queuedDmg.TryGetValue(ei, out float curQ);
                            queuedDmg[ei] = curQ + dmg;
                        }
                    }
                }
                else if (bestEnemyIdx >= 0 && bestExpectedHpDmg > 0f)
                {
                    queuedDmg.TryGetValue(bestEnemyIdx, out float curQ);
                    queuedDmg[bestEnemyIdx] = curQ + bestExpectedHpDmg;
                }

                logMoves.Add(
                    bestState.AllyName + "[s" + bestSlotIdx + "]=" + bestCard.GetName()
                    + "(c" + bestCard.GetCost() + ")->" + (bestTarget.UnitData?.unitData?.name ?? "Enemy")
                    + "[" + finalTargetSlot + "]" + (bestIsClash ? " CLASH" : " FREE"));
                try
                {
                    string enemyCardStr = bestIsClash && bestThreat?.CardData?.card != null
                        ? bestThreat.CardData.card.GetName()
                        : (bestIsMass ? "MASS" : "Unopposed");
                    float avgRoll = ComputeCardAvgRoll(bestState.Ally, bestCard);
                    string runnerStr = runnerCardName != null
                        ? runnerCardName + "(" + runnerAllyName + "[s" + runnerSlotIdx + "]->" + runnerTargetName + "[" + runnerEnemySlot + "],s=" + runnerScore.ToString("F1") + ")"
                        : "none";
                    var flagList = new List<string>(5);
                    if (bestIsClash) flagList.Add("CLASH");
                    else flagList.Add("FREE");
                    if (bestIsMass) flagList.Add("MASS");
                    if (bestIsEgo) flagList.Add("EGO");
                    if (bestRepeatedTeddy) flagList.Add("TEDDY_REPEAT");
                    var mech = InspectCardMechanics(bestCard);
                    if (mech != CardMechanicFlags.None) flagList.Add(mech.ToString());
                    xrayPicks.Add(
                        "[XRAY-PICK] R" + roundNum + " " + bestState.AllyName + "[s" + bestSlotIdx + " spd=" + bestMySpeed + "] -> "
                        + bestCard.GetName() + "(c" + bestCard.GetCost() + ") vs "
                        + (bestTarget.UnitData?.unitData?.name ?? "Enemy") + "[s" + finalTargetSlot + "](" + enemyCardStr + ")"
                        + " | score=" + bestScore.ToString("F1")
                        + " | win=" + bestWinRatio.ToString("F2")
                        + " sweep=" + bestSweepProb.ToString("F2")
                        + " expDmg=" + bestExpectedHpDmg.ToString("F1")
                        + " avgRoll=" + avgRoll.ToString("F1")
                        + " | runner=" + runnerStr
                        + " | flags=" + string.Join(",", flagList));
                }
                catch { }
            }

            RefreshBattleUi();

            var sc = StageController.Instance;
            int round = sc != null ? sc.RoundTurn : 0;
            if (!triggeredByHotkey || logMoves.Count > 0)
            {
                AutoBattleLog.Write(roundStateLine);
                LogPerSceneSnapshot(round, enemies, allies, threats);
            }
            string moveSummary = logMoves.Count > 0
                ? string.Join(" | ", logMoves)
                : (totalOpenSlots == 0
                    ? "no controllable open slots (allies staggered/charmed/uncontrollable)"
                    : "no legal moves (openSlots=" + totalOpenSlots + ", controllableAllies=" + controllableAllies + ")");
            AutoBattleLog.Write(
                "Round " + round + (triggeredByHotkey ? " [F7]" : " [Auto]") + ": " + moveSummary);
            for (int xi = 0; xi < xrayPicks.Count; xi++)
                SafeLog(xrayPicks[xi]);
        }

        private static List<EnemyThreat> CollectEnemyThreats(List<BattleUnitModel> enemies)
        {
            var list = new List<EnemyThreat>();
            for (int ei = 0; ei < enemies.Count; ei++)
            {
                var enemy = enemies[ei];
                if (enemy == null || enemy.cardSlotDetail?.cardAry == null)
                    continue;
                var ary = enemy.cardSlotDetail.cardAry;
                for (int s = 0; s < ary.Count; s++)
                {
                    var pcd = ary[s];
                    if (pcd == null || pcd.card == null)
                        continue;
                    var dice = pcd.GetDiceBehaviourXmlList();
                    var spec = pcd.card.GetSpec();
                    bool isMass = spec != null && (spec.Ranged == CardRange.FarArea || spec.Ranged == CardRange.FarAreaEach);
                    bool isSum = spec != null && spec.Ranged == CardRange.FarArea;
                    bool isRanged = spec != null && spec.Ranged == CardRange.Far;
                    bool hasUnopposedBonus = false;
                    bool wolfHealsOnHit = false;
                    bool wolfGainsStrengthOnWin = false;
                    bool isReverseScale = false;
                    bool isCryingPenalty = false;
                    var mechanics = InspectCardMechanics(pcd.card);
                    var cardScript = pcd.card.XmlData?.Script;
                    int pcdCardId = pcd.card.GetID() != null ? pcd.card.GetID().id : 0;
                    if (pcdCardId == 610012 || pcdCardId == 610013)
                        isReverseScale = true;
                    if (!string.IsNullOrEmpty(cardScript))
                    {
                        if (cardScript.IndexOf("noparring", StringComparison.OrdinalIgnoreCase) >= 0)
                            hasUnopposedBonus = true;
                        if (cardScript.Equals("dragonAnger", StringComparison.OrdinalIgnoreCase))
                            isReverseScale = true;
                    }
                    float threatVal = 0f;
                    if (dice != null)
                    {
                        for (int di = 0; di < dice.Count; di++)
                        {
                            var d = dice[di];
                            if (!string.IsNullOrEmpty(d.Script))
                            {
                                if (!hasUnopposedBonus && d.Script.IndexOf("noparring", StringComparison.OrdinalIgnoreCase) >= 0)
                                    hasUnopposedBonus = true;
                                if (d.Script.Equals("redhood_wolfbleed2", StringComparison.OrdinalIgnoreCase))
                                    wolfHealsOnHit = true;
                                else if (d.Script.Equals("redhood_wolfstrength1", StringComparison.OrdinalIgnoreCase))
                                    wolfGainsStrengthOnWin = true;
                                else if (d.Script.Equals("dragonAngerDice", StringComparison.OrdinalIgnoreCase))
                                    isReverseScale = true;
                                else if (d.Script.Equals("cryingChildPenalty", StringComparison.OrdinalIgnoreCase))
                                    isCryingPenalty = true;
                            }
                            if (d.Type == BehaviourType.Atk)
                            {
                                float dAvg = Math.Max(0f, (d.Min + d.Dice) * 0.5f + GetAttackPowerMod(enemy, d.Detail));
                                if (!string.IsNullOrEmpty(d.Script)
                                    && d.Script.Equals("kod_dmg_by_percent", StringComparison.OrdinalIgnoreCase))
                                {
                                    float targetHp = pcd.target != null && pcd.target.MaxHp > 0 ? pcd.target.MaxHp : 75f;
                                    dAvg = Math.Max(dAvg, targetHp * dAvg * 0.02f * 1.4f);
                                }
                                threatVal += dAvg;
                            }
                        }
                    }
                    if (hasUnopposedBonus)
                        threatVal = threatVal * 1.45f + 6f;
                    if (pcd.target != null && pcd.target.faction == Faction.Player)
                    {
                        if (pcd.target.IsBreakLifeZero() || pcd.target.turnState == BattleUnitTurnState.BREAK)
                            threatVal *= 2.0f;
                        else if (pcd.target.MaxHp > 0 && pcd.target.hp < pcd.target.MaxHp * 0.45f)
                            threatVal *= 1.45f;
                    }
                    int spd = enemy.speedDiceResult != null && s < enemy.speedDiceResult.Count
                        ? enemy.GetSpeed(s)
                        : 0;
                    list.Add(new EnemyThreat
                    {
                        Enemy = enemy,
                        EnemyIndex = ei,
                        Slot = s,
                        Speed = spd,
                        CardData = pcd,
                        Dice = dice,
                        RawThreat = threatVal,
                        TargetAlly = pcd.target,
                        TargetAllySlot = pcd.targetSlotOrder,
                        IsMassAttack = isMass,
                        IsMassSummation = isSum,
                        IsRanged = isRanged,
                        HasUnopposedBonus = hasUnopposedBonus,
                        WolfHealsOnHit = wolfHealsOnHit,
                        WolfGainsStrengthOnClashWin = wolfGainsStrengthOnWin,
                        IsReverseScale = isReverseScale,
                        IsCryingPenalty = isCryingPenalty,
                        Mechanics = mechanics,
                        SubTargets = pcd.subTargets
                    });
                }
            }
            return list;
        }

        private static BattleUnitModel FindFirstTargetableEnemy(BattleUnitModel ally, List<BattleUnitModel> enemies)
        {
            if (enemies == null) return null;
            for (int i = 0; i < enemies.Count; i++)
            {
                var e = enemies[i];
                if (e != null && !e.IsKnockout() && e.IsTargetable(ally))
                    return e;
            }
            return null;
        }

        private static EnemyThreat FindThreat(List<EnemyThreat> threats, int enemyIdx, int slot)
        {
            for (int i = 0; i < threats.Count; i++)
            {
                var t = threats[i];
                if (t.EnemyIndex == enemyIdx && t.Slot == slot)
                    return t;
            }
            return null;
        }

        private static BattleUnitModel FindFairyQueen(List<BattleUnitModel> enemies)
        {
            if (enemies == null || enemies.Count <= 1)
                return null;
            BattleUnitModel queen = null;
            int bestHp = 29;
            for (int i = 0; i < enemies.Count; i++)
            {
                var e = enemies[i];
                if (e != null && !e.IsKnockout() && e.MaxHp > bestHp)
                {
                    bestHp = e.MaxHp;
                    queen = e;
                }
            }
            return queen;
        }

        private static void FindIncomingMassThreats(
            List<EnemyThreat> threats,
            BattleUnitModel ally,
            int allySlot,
            List<EnemyThreat> outList)
        {
            outList.Clear();
            for (int i = 0; i < threats.Count; i++)
            {
                var t = threats[i];
                if (!t.IsMassAttack) continue;
                if (t.TargetAlly == ally && t.TargetAllySlot == allySlot)
                {
                    outList.Add(t);
                    continue;
                }
                if (t.SubTargets != null)
                {
                    for (int j = 0; j < t.SubTargets.Count; j++)
                    {
                        var st = t.SubTargets[j];
                        if (st.target == ally && st.targetSlotOrder == allySlot)
                        {
                            outList.Add(t);
                            break;
                        }
                    }
                }
            }
        }

        private static bool UnitHasPassive<T>(BattleUnitModel u) where T : PassiveAbilityBase
        {
            var plist = u?.passiveDetail?.PassiveList;
            if (plist == null) return false;
            for (int i = 0; i < plist.Count; i++)
            {
                if (plist[i] is T)
                    return true;
            }
            return false;
        }

        private static BossCombatContext BuildBossCombatContext(
            int activeStageId,
            StageController scCtx,
            List<BattleUnitModel> enemies,
            BattleUnitModel redUnit,
            BattleUnitModel wolfUnit)
        {
            var ctx = new BossCombatContext
            {
                ActiveStageId = activeStageId,
                IsRedMistFight = activeStageId == 50009,
                IsLittleRedFight = activeStageId == 206001 || (redUnit != null && wolfUnit != null),
                IsSnowQueenFight = activeStageId == 210004,
                IsKingOfGreedFight = activeStageId == 205003,
                IsScarecrowFight = activeStageId == 207001,
                IsHodRealization = activeStageId == 203005 || (scCtx?.EnemyStageManager is EnemyTeamStageManager_HodFinalBattle),
                IsWoodsmanFight = activeStageId == 207002,
                IsBigBadWolfFight = activeStageId == 206002,
                IsPunishingBirdFight = activeStageId == 208002,
                IsJudgementBirdFight = activeStageId == 208003,
                IsWayBackHomeFight = activeStageId == 207003,
                IsXiaoFight = activeStageId == 50013,
                IsYanFight = activeStageId == 50014,
                IsPurpleTearFight = activeStageId == 50012,
                IsKeterRealization = scCtx?.EnemyStageManager is EnemyTeamStageManager_KeterFinal,
                IsBlackSilenceFight = scCtx?.EnemyStageManager is EnemyTeamStageManager_BlackSilence,
                IsCryingChildrenFight = scCtx?.EnemyStageManager is EnemyTeamStageManager_TheCrying,
                IsDistortedEnsembleFight = scCtx?.EnemyStageManager is EnemyTeamStageManager_TwistedReverberationBand
                    || scCtx?.EnemyStageManager is EnemyTeamStageManager_TwistedReverberationBand_Middle
            };

            if (enemies != null)
            {
                float lowestPrisonHp = float.MaxValue;
                float lowestRemnantHp = float.MaxValue;
                int lowestGuardianBp = int.MaxValue;
                bool hasGeburaRed = false;
                bool hasGeburaWolf = false;
                bool hasGeburaBigWolf = false;
                for (int i = 0; i < enemies.Count; i++)
                {
                    var e = enemies[i];
                    if (e == null || e.IsKnockout()) continue;
                    var plist = e.passiveDetail?.PassiveList;
                    if (plist != null)
                    {
                        for (int pi = 0; pi < plist.Count; pi++)
                        {
                            var p = plist[pi];
                            if (p is PassiveAbility_250022 || p is PassiveAbility_250422)
                                ctx.IsRedMistFight = true;
                            else if (p is PassiveAbility_1004011)
                                ctx.IsSnowQueenFight = true;
                            else if (p is PassiveAbility_503011 || p is PassiveAbility_503021
                                || p is PassiveAbility_505311 || p is PassiveAbility_505321 || p is PassiveAbility_505331)
                                ctx.IsKingOfGreedFight = true;
                            else if (p is PassiveAbility_701011 || p is PassiveAbility_705111)
                                ctx.IsScarecrowFight = true;
                            else if (p is PassiveAbility_702011)
                                ctx.IsWoodsmanFight = true;
                            else if (p is PassiveAbility_602011 p602)
                            {
                                ctx.IsBigBadWolfFight = true;
                                if (p602.unitEaten != null)
                                    ctx.BigBadWolfHasEaten = true;
                            }
                            else if (p is PassiveAbility_602021)
                                ctx.IsBigBadWolfFight = true;
                            else if (p is PassiveAbility_802011)
                            {
                                ctx.IsPunishingBirdFight = true;
                                ctx.PunishingBirdUnit = e;
                            }
                            else if (p is PassiveAbility_802021)
                                ctx.IsPunishingBirdFight = true;
                            else if (p is PassiveAbility_803011)
                                ctx.IsJudgementBirdFight = true;
                            else if (p is PassiveAbility_803021)
                            {
                                ctx.IsJudgementBirdFight = true;
                                ctx.RunawayBirdsAlive = true;
                            }
                            else if (p is PassiveAbility_703011 || p is PassiveAbility_703021 || p is PassiveAbility_703031)
                                ctx.IsWayBackHomeFight = true;
                            else if (p is PassiveAbility_150036 || p is PassiveAbility_150038 || p is PassiveAbility_150238)
                                ctx.IsXiaoFight = true;
                            else if (p is PassiveAbility_150051)
                                ctx.IsYanFight = true;
                            else if (p is PassiveAbility_250127 || p is PassiveAbility_250227)
                                ctx.IsPurpleTearFight = true;
                            else if (p is PassiveAbility_1309011 || p is PassiveAbility_1309021 || p is PassiveAbility_1309031)
                                ctx.IsPlutoFight = true;
                            else if (p is PassiveAbility_1302013)
                                ctx.IsEileenFight = true;
                            else if (p is PassiveAbility_1307011 || p is PassiveAbility_1307012)
                                ctx.IsJaeheonFight = true;
                            else if (p is PassiveAbility_1308011 || p is PassiveAbility_1308021)
                                ctx.IsElenaFight = true;
                            else if (p is PassiveAbility_1301011)
                                ctx.IsPhilipEnsembleFight = true;
                            else if (p is PassiveAbility_1306011)
                                ctx.IsTanyaEnsembleFight = true;
                            else if (p is PassiveAbility_1310011 || p is PassiveAbility_260005)
                                ctx.IsArgaliaFight = true;
                            else if (p is PassiveAbility_505500 pNihil)
                            {
                                ctx.IsJesterNihilFight = true;
                                ctx.NihilUnit = e;
                                ctx.NihilPhase = pNihil.CurPhase;
                            }
                            else if (p is PassiveAbility_505501)
                                ctx.IsJesterNihilFight = true;
                            else if (p is PassiveAbility_505511 || p is PassiveAbility_505521 || p is PassiveAbility_505531 || p is PassiveAbility_505541)
                            {
                                ctx.IsJesterNihilFight = true;
                                ctx.NihilStatuesAlive = true;
                            }
                            else if (p is PassiveAbility_605301)
                                ctx.IsMosbFinalFight = true;
                            else if (p is PassiveAbility_1005311 || p is PassiveAbility_1005312)
                                ctx.IsKeterPinocchioFight = true;
                            else if (p is PassiveAbility_1005511 || p is PassiveAbility_1005512)
                                ctx.IsKeterSilentGirlFight = true;
                            else if (p is PassiveAbility_601011 pr && _fiRedKnifeAtk != null)
                            {
                                if (_fiRedKnifeAtk.GetValue(pr) is int ka && ka >= 2)
                                    ctx.LittleRedMassImminent = true;
                            }
                            else if (p is PassiveAbility_601021 pw && _fiWolfHowl != null)
                            {
                                if (_fiWolfHowl.GetValue(pw) is int hw && hw >= 3)
                                    ctx.LittleRedMassImminent = true;
                            }
                        }
                    }
                    int eid = e.UnitData?.unitData?.EnemyUnitId?.id ?? 0;
                    if (eid == 9050402 || eid == 9050403 || eid == 9050401
                        || eid == 9050541 || eid == 9050542 || eid == 9050543)
                        ctx.IsServantOfWrathFight = true;
                    else if (eid == 9080101 || eid == 9080511)
                    {
                        ctx.IsBigBirdFight = true;
                        if (eid == 9080511)
                            ctx.IsBinahFinalFight = true;
                    }
                    else if (eid == 9070551)
                        ctx.IsWizardFight = true;
                    else if (eid == 9090201 || eid == 9090202)
                    {
                        ctx.IsPriceOfSilenceFight = true;
                        if (eid == 9090202)
                        {
                            ctx.AliveRemnantCount++;
                            if (e.hp < lowestRemnantHp)
                            {
                                lowestRemnantHp = e.hp;
                                ctx.LowestHpRemnant = e;
                            }
                        }
                    }
                    else if (eid == 9080511 || eid == 9080521 || eid == 9080531 || eid == 9080541 || eid == 9080512 || eid == 9080522 || eid == 9080532)
                        ctx.IsBinahFinalFight = true;
                    else if (eid == 9090511 || eid == 9090521 || eid == 9090512 || eid == 9090513 || eid == 9090514 || eid == 9090515)
                    {
                        ctx.IsHokmaFinalFight = true;
                        if (eid == 9090512 && !e.IsBreakLifeZero())
                        {
                            ctx.HokmaGuardiansUnbroken = true;
                            int gbp = e.breakDetail != null ? e.breakDetail.breakGauge : int.MaxValue;
                            if (gbp < lowestGuardianBp)
                            {
                                lowestGuardianBp = gbp;
                                ctx.HokmaLowestBpGuardian = e;
                            }
                        }
                    }
                    else if (eid == 9070541 || eid == 9070542 || eid == 9070401 || eid == 9070402)
                        ctx.IsOzmaFight = true;
                    else if (eid == 9080301)
                        ctx.IsJudgementBirdFight = true;
                    else if (eid == 9080302)
                    {
                        ctx.IsJudgementBirdFight = true;
                        ctx.RunawayBirdsAlive = true;
                    }
                    else if (eid == 9050531 || eid == 9050532 || eid == 9050533)
                        ctx.IsKingOfGreedFight = true;
                    else if (eid == 9070521)
                    {
                        ctx.IsChesedFinalLumberjack = true;
                        ctx.IsWoodsmanFight = true;
                    }
                    else if (eid == 9070531 || eid == 9070532 || eid == 9070533)
                        ctx.IsWayBackHomeFight = true;
                    else if (eid == 9060511)
                        hasGeburaRed = true;
                    else if (eid == 9060512)
                        hasGeburaWolf = true;
                    else if (eid == 9060521)
                        hasGeburaBigWolf = true;
                    else if (eid == 1309011 || eid == 1309021)
                        ctx.IsPlutoFight = true;
                    else if (eid == 1303011 || eid == 1303021)
                        ctx.IsGretaFight = true;
                    else if (eid == 1304011)
                        ctx.IsBremenFight = true;
                    else if (eid == 9100521 || eid == 9100522)
                        ctx.IsKeterHeartFight = true;
                    else if (eid == 1308011 || eid == 1308021)
                        ctx.IsElenaFight = true;
                    else if (eid == 1307011 || eid == 1307051)
                        ctx.IsJaeheonFight = true;
                    else if (eid == 60005 || eid == 60006 || eid == 60007 || eid == 60008 || eid == 60106 || eid == 60107)
                        ctx.IsBlackSilenceFight = true;
                    else if (eid == 1405011 || eid == 1405021 || eid == 1405031 || eid == 1405041 || eid == 1410012)
                        ctx.IsDistortedEnsembleFight = true;
                    if (eid == 9100402)
                    {
                        ctx.SnowQueenPrisonsAlive = true;
                        if (e.hp < lowestPrisonHp)
                        {
                            lowestPrisonHp = e.hp;
                            ctx.LowestHpIcePrison = e;
                        }
                    }
                }
                ctx.IsGeburaFinalRedHood = hasGeburaRed && hasGeburaWolf;
                if (hasGeburaBigWolf)
                {
                    var pAllies = BattleObjectManager.instance?.GetAliveList(Faction.Player);
                    if (pAllies != null)
                    {
                        for (int ai = 0; ai < pAllies.Count; ai++)
                        {
                            if (HasCustomBuf<PassiveAbility_602011.BattleUnitBuf_BigBadWolf_Eaten>(pAllies[ai]))
                            {
                                ctx.GeburaFinalWolfEaten = true;
                                break;
                            }
                        }
                    }
                }
                if (ctx.IsJesterNihilFight && ctx.NihilUnit != null)
                {
                    var nAllies = BattleObjectManager.instance?.GetAliveList(Faction.Player);
                    if (nAllies != null)
                    {
                        for (int ai = 0; ai < nAllies.Count; ai++)
                        {
                            if (IsAllyMatchingNihilPhase(nAllies[ai], ctx.NihilPhase))
                            {
                                ctx.NihilHasMatchingAlly = true;
                                break;
                            }
                        }
                    }
                }
            }
            return ctx;
        }

        private static bool TryGetQohState(
            List<BattleUnitModel> enemies,
            out BattleUnitModel qohUnit,
            out bool isHuman,
            out int hysteria,
            out int areaRound)
        {
            qohUnit = null;
            isHuman = false;
            hysteria = 0;
            areaRound = 0;
            if (enemies == null) return false;
            for (int i = 0; i < enemies.Count; i++)
            {
                var e = enemies[i];
                var plist = e?.passiveDetail?.PassiveList;
                if (plist == null) continue;
                PassiveAbility_501011 p11 = null;
                PassiveAbility_501013 p13 = null;
                for (int pi = 0; pi < plist.Count; pi++)
                {
                    if (plist[pi] is PassiveAbility_501011 a11) p11 = a11;
                    else if (plist[pi] is PassiveAbility_501013 a13) p13 = a13;
                }
                if (p11 != null)
                {
                    qohUnit = e;
                    isHuman = p11.CurrentForm == PassiveAbility_501011.Form.Human;
                    hysteria = _fiQohGauge != null && _fiQohGauge.GetValue(p11) is int g ? g : 0;
                    areaRound = p13 != null && _fiQohAreaRound != null && _fiQohAreaRound.GetValue(p13) is int r ? r : 0;
                    return true;
                }
            }
            return false;
        }

        private static bool TryGetKodState(
            List<BattleUnitModel> enemies,
            out BattleUnitModel kodUnit,
            out PassiveAbility_502011.Phase kodPhase,
            out BattleUnitModel blessedSword)
        {
            kodUnit = null;
            kodPhase = PassiveAbility_502011.Phase.Normal;
            blessedSword = null;
            if (enemies == null) return false;
            PassiveAbility_502011 kodPassive = null;
            for (int i = 0; i < enemies.Count; i++)
            {
                var e = enemies[i];
                var plist = e?.passiveDetail?.PassiveList;
                if (plist == null) continue;
                for (int pi = 0; pi < plist.Count; pi++)
                {
                    if (plist[pi] is PassiveAbility_502011 pk)
                    {
                        kodUnit = e;
                        kodPassive = pk;
                        kodPhase = pk.CurrentPhase;
                        break;
                    }
                }
                if (kodUnit != null) break;
            }
            if (kodUnit == null) return false;

            for (int i = 0; i < enemies.Count; i++)
            {
                var e = enemies[i];
                if (e == null || e == kodUnit || e.IsKnockout()) continue;
                var bufs = e.bufListDetail?.GetActivatedBufList();
                if (bufs == null) continue;
                for (int bi = 0; bi < bufs.Count; bi++)
                {
                    if (bufs[bi] is BattleUnitBuf_KnightOfDespair_Blessing && !bufs[bi].IsDestroyed())
                    {
                        blessedSword = e;
                        break;
                    }
                }
                if (blessedSword != null) break;
            }
            if (blessedSword == null && kodPassive != null && _fiKodBlessedSword != null)
            {
                var fb = _fiKodBlessedSword.GetValue(kodPassive) as BattleUnitModel;
                if (fb != null && !fb.IsKnockout())
                    blessedSword = fb;
            }
            return true;
        }

        private static bool TryGetRedHoodState(
            List<BattleUnitModel> enemies,
            out BattleUnitModel redUnit,
            out BattleUnitModel wolfUnit,
            out bool redPermanentRage,
            out bool redTempBerserk)
        {
            redUnit = null;
            wolfUnit = null;
            redPermanentRage = false;
            redTempBerserk = false;
            if (enemies == null) return false;
            for (int i = 0; i < enemies.Count; i++)
            {
                var e = enemies[i];
                var plist = e?.passiveDetail?.PassiveList;
                if (plist == null) continue;
                for (int pi = 0; pi < plist.Count; pi++)
                {
                    if (plist[pi] is PassiveAbility_601011 pr)
                    {
                        redUnit = e;
                        redPermanentRage = pr.IsLibrarianKilledWolf;
                        redTempBerserk = pr.IsBerserkMode;
                    }
                    else if (plist[pi] is PassiveAbility_605111)
                    {
                        redUnit = e;
                        redPermanentRage = HasCustomBuf<BattleUnitBuf_RedHoodFinal_Rage>(e);
                        redTempBerserk = HasCustomBuf<BattleUnitBuf_RedHoodFinal_Berserk>(e);
                    }
                    else if (plist[pi] is PassiveAbility_601021 || plist[pi] is PassiveAbility_605121)
                    {
                        wolfUnit = e;
                    }
                }
            }
            return redUnit != null && wolfUnit != null;
        }

        private static string FormatRoundStateLine(
            int round,
            List<BattleUnitModel> enemies,
            List<BattleUnitModel> allies,
            BattleUnitModel qohUnit,
            bool qohIsHuman,
            int qohHysteria,
            BattleUnitModel kodUnit,
            PassiveAbility_502011.Phase kodPhase,
            BattleUnitModel blessedSword)
        {
            string villainName = null;
            if (qohUnit != null && allies != null)
            {
                for (int i = 0; i < allies.Count; i++)
                {
                    if (allies[i] != null && IsQueenVillain(allies[i]))
                    {
                        villainName = allies[i].UnitData?.unitData?.name ?? ("Ally" + i);
                        break;
                    }
                }
            }
            var eParts = new List<string>(enemies.Count);
            for (int i = 0; i < enemies.Count; i++)
            {
                var e = enemies[i];
                if (e == null) continue;
                string eName = e.UnitData?.unitData?.name ?? ("Enemy" + i);
                int bp = e.breakDetail != null ? e.breakDetail.breakGauge : 0;
                int maxBp = e.breakDetail != null ? e.breakDetail.GetDefaultBreakGauge() : 0;
                string extra = "";
                if (e == qohUnit)
                {
                    extra = " Hysteria=" + qohHysteria + " Form=" + (qohIsHuman ? "Human" : "Snake")
                        + (villainName != null ? " Villain=" + villainName : "");
                }
                else if (e == kodUnit)
                {
                    extra = " Phase=" + kodPhase;
                }
                else if (e == blessedSword)
                {
                    extra = " [BLESSED]";
                }
                eParts.Add(eName + "(" + (int)Math.Round(e.hp) + "/" + e.MaxHp + ",BP " + bp + "/" + maxBp + extra + ")");
            }
            var aParts = new List<string>(allies.Count);
            for (int i = 0; i < allies.Count; i++)
            {
                var a = allies[i];
                if (a == null) continue;
                string aName = a.UnitData?.unitData?.name ?? ("Ally" + i);
                int bp = a.breakDetail != null ? a.breakDetail.breakGauge : 0;
                int maxBp = a.breakDetail != null ? a.breakDetail.GetDefaultBreakGauge() : 0;
                int light = a.cardSlotDetail != null ? a.cardSlotDetail.PlayPoint - a.cardSlotDetail.ReservedPlayPoint : 0;
                int handCnt = a.allyCardDetail?.GetHand()?.Count ?? 0;
                aParts.Add(aName + "(" + (int)Math.Round(a.hp) + "/" + a.MaxHp + ",BP " + bp + "/" + maxBp + ",L=" + light + ",H=" + handCnt + ")");
            }
            return "Round " + round + " State: Enemies=[" + string.Join(", ", eParts)
                + "] | Allies=[" + string.Join(", ", aParts) + "]";
        }

        private static bool IsQueenVillain(BattleUnitModel ally)
        {
            var bufs = ally?.bufListDetail?.GetActivatedBufList();
            if (bufs == null) return false;
            for (int i = 0; i < bufs.Count; i++)
            {
                var b = bufs[i];
                if (b is BattleUnitBuf_QueenOfHatred_Sign || b is BattleUnitBuf_QueenOfHatred_Sign2)
                    return true;
            }
            return false;
        }

        private static int CountOtherInterceptors(
            List<AllyPlanState> allStates,
            AllyPlanState currentState,
            int currentSlot,
            EnemyThreat threat)
        {
            if (allStates == null || threat == null || threat.Enemy == null)
                return 0;
            int count = 0;
            for (int aj = 0; aj < allStates.Count; aj++)
            {
                var st = allStates[aj];
                var other = st.Ally;
                if (st != currentState && st.MinPlayableCost > st.SimLight)
                    continue;
                for (int kIdx = 0; kIdx < st.OpenSlots.Count; kIdx++)
                {
                    int k = st.OpenSlots[kIdx];
                    if (st == currentState && k == currentSlot)
                        continue;
                    bool targetingOther = threat.TargetAlly == other && threat.TargetAllySlot == k;
                    bool canRedirect = threat.Speed < 999
                        && other.GetSpeed(k) > threat.Speed
                        && other.CanChangeAttackTarget(threat.Enemy, k, threat.Slot)
                        && threat.Enemy.AllowTargetChanging(other, threat.Slot);
                    if (targetingOther || canRedirect)
                        count++;
                }
            }
            return count;
        }

        private static float ScoreOneSidedMove(
            BattleUnitModel ally,
            List<DiceBehaviour> dice,
            BattleUnitModel enemy,
            bool invHp,
            bool invBp,
            bool isRedMistEgoActive,
            BattleUnitModel qohUnit,
            int qohHysteria,
            bool allyIsQohVillain,
            out float avgHpDmg,
            out float avgBpDmg)
        {
            var est = EstimateUnopposedDamage(ally, dice, enemy);
            avgHpDmg = invHp ? 0f : est.hpDmg;
            avgBpDmg = invBp ? 0f : est.bpDmg;
            float s = avgHpDmg * 1.15f + avgBpDmg * 0.70f;

            if (qohUnit != null && enemy == qohUnit && qohHysteria >= 40 && enemy.hp > 25f && !enemy.IsBreakLifeZero())
            {
                if (allyIsQohVillain)
                    s -= qohHysteria >= 65 ? 95f : 65f;
                else if (qohHysteria >= 70)
                    s += 10f;
            }

            s -= EstimateEnemyCounterRisk(ally, dice, enemy, isRedMistEgoActive);

            return s;
        }

        private static float ScoreMove(
            BattleUnitModel ally,
            int allySlot,
            int mySpeed,
            BattleDiceCardModel card,
            int cardXmlId,
            bool isEgo,
            BattleUnitModel enemy,
            int enemyIdx,
            int enemySlot,
            EnemyThreat threat,
            List<EnemyThreat> threats,
            List<EnemyThreat> incomingMassList,
            bool isClash,
            bool isMass,
            Dictionary<string, InterceptInfo> intercepted,
            Dictionary<int, float> queuedDmg,
            int otherInterceptors,
            int simLight,
            int remainingOpenDice,
            bool hasCheaperCard,
            int handCount,
            bool allyHasKogFragment,
            int allyWisdomCount,
            int allyGiftCount,
            bool allyHasGiftHeartBuf,
            List<BattleUnitModel> enemies,
            BossCombatContext bossCtx,
            bool repeatedForTeddy,
            BattleUnitModel fairyQueen,
            BattleUnitModel qohUnit,
            int qohHysteria,
            bool allyIsQohVillain,
            BattleUnitModel kodUnit,
            PassiveAbility_502011.Phase kodPhase,
            BattleUnitModel blessedSword,
            BattleUnitModel redUnit,
            BattleUnitModel wolfUnit,
            bool redPermanentRage,
            bool holdLastMassAnswer,
            out bool effectiveIsClash,
            out float effectiveWinRatio,
            out float effectiveAllWinOrDrawProb,
            out float expectedHpDmg)
        {
            var dice = card.GetBehaviourList();
            int cost = card.GetCost();
            var spec = card.GetSpec();
            bool exhaust = card.IsExhaustOnUse();
            bool myRanged = spec != null && spec.Ranged == CardRange.Far;
            bool hasIncomingMass = incomingMassList != null && incomingMassList.Count > 0;
            int enemyCardId = threat?.CardData?.card?.GetID()?.id ?? 0;
            int enemyUnitId = enemy.UnitData?.unitData?.EnemyUnitId?.id ?? 0;
            bool isRedMistEgoActive = bossCtx != null && bossCtx.IsRedMistFight && UnitHasPassive<PassiveAbility_250422>(enemy);
            int extraFoeClashMod = (bossCtx != null && bossCtx.IsScarecrowFight
                && ((enemyCardId == 901901 && cardXmlId != 901902) || (enemyCardId == 9907115 && cardXmlId != 9907125))) ? 4 : 0;
            if (bossCtx != null && bossCtx.IsWoodsmanFight && UnitHasPassive<PassiveAbility_702012>(enemy))
                extraFoeClashMod += Math.Max(0, simLight - cost);
            if (bossCtx != null && bossCtx.IsPunishingBirdFight && UnitHasPassive<PassiveAbility_802021>(enemy) && threat != null && threat.Speed > mySpeed)
                extraFoeClashMod += 2;
            if (bossCtx != null && bossCtx.IsWayBackHomeFight
                && (enemyUnitId == 9070303 || UnitHasPassive<PassiveAbility_703031>(enemy))
                && HasCustomBuf<BattleUnitBuf_WayBackHome_Target>(ally))
                extraFoeClashMod += 5;
            bool clashNullifiesPower = CardNullifiesPower(card) || CardNullifiesPower(threat?.CardData?.card)
                || ally.IsNullifyPower() || enemy.IsNullifyPower();

            bool invHp = enemy.IsInvincibleHp(ally) || enemy.IsImmuneDmg() || (enemy.IsImmortal() && enemy.hp <= 1f);
            // Xiao Wave 1 (PassiveAbility_150036): clamps HP at 100 until Miris dies.
            if (bossCtx != null && bossCtx.IsXiaoFight && UnitHasPassive<PassiveAbility_150036>(enemy) && enemy.hp <= 100f)
                invHp = true;
            // Red Mist phase 1 clamps HP at 350 until E.G.O. awakens (PassiveAbility_250022).
            bool redMistHpClamped = bossCtx != null && bossCtx.IsRedMistFight
                && UnitHasPassive<PassiveAbility_250022>(enemy)
                && !UnitHasPassive<PassiveAbility_250422>(enemy)
                && enemy.UnitData?.floorBattleData != null
                && enemy.UnitData.floorBattleData.param2 <= 0
                && enemy.hp <= 350f;
            if (redMistHpClamped)
                invHp = true;
            bool invBp = enemy.IsInvincibleBp(ally);
            float priorQueued = (queuedDmg != null && queuedDmg.TryGetValue(enemyIdx, out float qd)) ? qd : 0f;
            float estRemainingHp = enemy.hp - priorQueued;
            bool incapacitatedYanHand = UnitHasPassive<PassiveAbility_150139>(enemy) && (enemy.hp <= 30f || enemy.IsBreakLifeZero());
            bool alreadyDoomed = incapacitatedYanHand || (!invHp && (enemy.IsImmortal() ? estRemainingHp <= 1f : estRemainingHp <= 0f));

            var myMechanics = InspectCardMechanics(card);

            float score = 0f;
            float avgHpDmg = 0f;
            float avgBpDmg = 0f;
            int myDiceCount = dice != null ? dice.Count : 0;
            int myActiveDiceCount = 0;
            if (dice != null)
            {
                for (int i = 0; i < dice.Count; i++)
                {
                    if (dice[i].Type != BehaviourType.Standby) myActiveDiceCount++;
                }
            }
            effectiveIsClash = false;
            effectiveWinRatio = 0.5f;
            effectiveAllWinOrDrawProb = 1f;
            expectedHpDmg = 0f;

            if (isMass && enemies != null)
            {
                for (int i = 0; i < enemies.Count; i++)
                {
                    var e = enemies[i];
                    if (e == null || e.IsKnockout() || !e.IsTargetable(ally)) continue;
                    var est = EstimateUnopposedDamage(ally, dice, e);
                    if (!e.IsInvincibleHp(ally) && !e.IsImmuneDmg() && !(e.IsImmortal() && e.hp <= 1f))
                        avgHpDmg += est.hpDmg * 0.85f;
                    if (!e.IsInvincibleBp(ally))
                        avgBpDmg += est.bpDmg * 0.85f;
                }
                score += avgHpDmg * 1.3f + avgBpDmg * 0.7f + (isEgo ? 16f : 10f);
                if (isEgo && (enemies.Count >= 2 || enemy.MaxHp >= 200))
                    score += 28f;
            }
            else if (isClash && threat != null)
            {
                string key = enemyIdx + ":" + enemySlot;
                bool alreadyIntercepted = intercepted.TryGetValue(key, out var existingIntercept);
                if (!alreadyIntercepted)
                {
                    var clash = EvaluateClash(ally, dice, myRanged, enemy, threat.Dice, threat.IsRanged, mySpeed, threat.Speed, extraFoeClashMod, clashNullifiesPower);
                    effectiveIsClash = true;
                    effectiveWinRatio = clash.winRatio;
                    effectiveAllWinOrDrawProb = clash.allWinOrDrawProb;
                    avgHpDmg = invHp ? 0f : clash.expectedHpDmg;
                    avgBpDmg = invBp ? 0f : clash.expectedBpDmg;
                    score += clash.netValue;

                    // Intercepting an unopposed incoming enemy attack saves our team from taking RawThreat
                    float clashSaveBonus = threat.RawThreat * (0.80f + 0.90f * clash.winRatio);
                    if (threat.IsRanged)
                        clashSaveBonus *= 1.25f;
                    if (threat.HasUnopposedBonus)
                        clashSaveBonus += 12f;
                    if (otherInterceptors == 0)
                        clashSaveBonus += 18f + threat.RawThreat * 0.45f;
                    score += clashSaveBonus;
                    if (threat.TargetAlly != null)
                    {
                        if (threat.TargetAlly.IsBreakLifeZero() || threat.TargetAlly.turnState == BattleUnitTurnState.BREAK)
                            score += 16f;
                        else if (threat.TargetAlly.MaxHp > 0 && threat.TargetAlly.hp < threat.TargetAlly.MaxHp * 0.5f)
                            score += 10f;
                    }
                    if (cost >= 4 && remainingOpenDice > 1 && otherInterceptors > 0 && threat.TargetAlly != ally)
                        score -= 14f;

                    if (threat.TargetAlly == ally && threat.TargetAllySlot == allySlot)
                        score += 14f;

                    if (qohUnit != null && enemy == qohUnit && qohHysteria >= 40 && enemy.hp > 25f && !enemy.IsBreakLifeZero() && allyIsQohVillain)
                    {
                        if (clash.winRatio >= 0.65f && threat.RawThreat < 22f && ally.MaxHp > 0 && ally.hp > ally.MaxHp * 0.45f)
                            score -= 75f;
                        else if (!threat.IsMassAttack && threat.RawThreat <= 10f
                            && ally.MaxHp > 0 && ally.hp > ally.MaxHp * 0.65f
                            && !ally.IsBreakLifeZero()
                            && ally.breakDetail != null
                            && ally.breakDetail.breakGauge > ally.breakDetail.GetDefaultBreakGauge() * 0.55f)
                        {
                            score += 18f;
                        }
                    }
                }
                else if (mySpeed > existingIntercept.Speed)
                {
                    // Faster die strictly steals the clash in LoR; rescue only if the existing clash is losing (or Fatal sweep is unsafe)
                    var clash = EvaluateClash(ally, dice, myRanged, enemy, threat.Dice, threat.IsRanged, mySpeed, threat.Speed, extraFoeClashMod, clashNullifiesPower);
                    effectiveIsClash = true;
                    effectiveWinRatio = clash.winRatio;
                    effectiveAllWinOrDrawProb = clash.allWinOrDrawProb;
                    avgHpDmg = invHp ? 0f : clash.expectedHpDmg;
                    avgBpDmg = invBp ? 0f : clash.expectedBpDmg;
                    score += clash.netValue;
                    bool rescueFatal = kodUnit != null && kodPhase == PassiveAbility_502011.Phase.Fatal
                        && existingIntercept.AllWinOrDrawProb < 0.65f
                        && clash.allWinOrDrawProb > existingIntercept.AllWinOrDrawProb + 0.25f;
                    bool rescueGeneral = existingIntercept.WinRatio < 0.45f && clash.winRatio > existingIntercept.WinRatio + 0.25f;
                    if (rescueFatal)
                        score += 20f + threat.RawThreat * (clash.allWinOrDrawProb - existingIntercept.AllWinOrDrawProb);
                    else if (rescueGeneral)
                        score += threat.RawThreat * (clash.winRatio - existingIntercept.WinRatio) * 0.9f;
                    else
                        score -= 18f;
                }
                else
                {
                    score += ScoreOneSidedMove(
                        ally, dice, enemy, invHp, invBp, isRedMistEgoActive,
                        qohUnit, qohHysteria, allyIsQohVillain, out avgHpDmg, out avgBpDmg) - 3f;
                }
            }
            else
            {
                score += ScoreOneSidedMove(
                    ally, dice, enemy, invHp, invBp, isRedMistEgoActive,
                    qohUnit, qohHysteria, allyIsQohVillain, out avgHpDmg, out avgBpDmg);
            }

            // Defend this slot properly if enemy Mass Attacks are aimed at (ally, allySlot)
            if (hasIncomingMass)
            {
                // FarArea/FarAreaEach cards cannot defend against Mass Attacks in BattleFarAreaPlayManager
                if (isMass)
                    return HardVetoScore;
                for (int mi = 0; mi < incomingMassList.Count; mi++)
                {
                    var mThreat = incomingMassList[mi];
                    if (mThreat.Dice != null && mThreat.Dice.Count > 0)
                        score += EvaluateMassDefense(ally, dice, mThreat);
                }
            }

            if (!isMass && dice != null)
            {
                score += EvaluatePlayerStandbyValue(ally, dice, threats, intercepted);
            }

            if (invHp && invBp)
            {
                if (!effectiveIsClash && !hasIncomingMass)
                    return HardVetoScore;
                bool targetEndangered = threat?.TargetAlly != null
                    && (threat.TargetAlly.IsBreakLifeZero()
                        || threat.TargetAlly.turnState == BattleUnitTurnState.BREAK
                        || (threat.TargetAlly.MaxHp > 0 && threat.TargetAlly.hp < threat.TargetAlly.MaxHp * 0.4f));
                if (!targetEndangered)
                    score -= 45f;
            }
            if (incapacitatedYanHand)
            {
                score -= 90f;
            }
            if (HasCustomBuf<BattleUnitBuf_Greta_Meat_Librarian>(enemy))
            {
                if (!enemy.IsBreakLifeZero())
                {
                    score += avgBpDmg * 1.1f;
                    int curBreak = enemy.breakDetail != null ? enemy.breakDetail.breakGauge : 0;
                    if (!invHp && avgHpDmg >= estRemainingHp && (invBp || avgBpDmg < curBreak))
                        score -= 140f;
                }
                else if (!invHp && !alreadyDoomed)
                {
                    score += 55f;
                }
            }
            if (threat != null && threat.IsReverseScale)
            {
                // PassiveAbility_150238 toggles NullifyPower on alternating scenes:
                // Odd scenes: IsNullifyPower() is true NOW -> next scene has ACTIVE Power (NEVER feed +4/+4 unless breaking/killing!).
                // Even scenes: IsNullifyPower() is false NOW -> next scene has NullifyPower ACTIVE (safe to break Scale!).
                if (!enemy.IsNullifyPower())
                {
                    bool scaleAlreadyWon = intercepted != null
                        && intercepted.TryGetValue(enemyIdx + ":" + enemySlot, out var scaleInt)
                        && scaleInt.WinRatio >= 0.65f;
                    if (effectiveIsClash && !scaleAlreadyWon)
                        score += effectiveWinRatio >= 0.65f ? 110f : (effectiveWinRatio >= 0.50f ? 65f : -40f);
                    else if (effectiveIsClash && scaleAlreadyWon)
                        score -= 90f;
                }
                else
                {
                    int curBreak = enemy.breakDetail != null ? enemy.breakDetail.breakGauge : 0;
                    bool breaksXiaoNow = !enemy.IsBreakLifeZero() && curBreak > 0 && (70f + avgBpDmg) >= curBreak;
                    bool killsXiaoNow = !invHp && !alreadyDoomed && avgHpDmg >= estRemainingHp && estRemainingHp > 0f;
                    if ((breaksXiaoNow || killsXiaoNow) && effectiveWinRatio >= 0.55f)
                        score += 90f;
                    else if (effectiveIsClash)
                        return HardVetoScore;
                }
            }
            if (!effectiveIsClash && !isMass && alreadyDoomed)
            {
                score -= avgHpDmg * 1.10f + avgBpDmg * 0.65f + 18f;
            }

            // Focus fire: finish staggered / low-HP enemies (guarded for Fairy Festival)
            if (fairyQueen != null)
            {
                if (enemy == fairyQueen)
                    score += 22f;
                else
                    score -= (avgHpDmg >= enemy.hp * 0.7f && enemy.hp > 0f) ? 35f : 18f;
            }
            if (repeatedForTeddy)
                score -= 45f;
            if (kodUnit != null)
            {
                if (kodPhase == PassiveAbility_502011.Phase.Fatal && enemy != kodUnit)
                {
                    if (!effectiveIsClash)
                        return HardVetoScore;
                    if (effectiveAllWinOrDrawProb >= 0.65f)
                        score += 45f + 55f * effectiveAllWinOrDrawProb;
                    else if (effectiveAllWinOrDrawProb >= 0.35f)
                        score += (effectiveAllWinOrDrawProb - 0.50f) * 40f;
                    else
                        score -= otherInterceptors > 0 ? 95f : 75f;
                }
                else if (kodPhase == PassiveAbility_502011.Phase.AfterFatal && enemy == kodUnit)
                {
                    score += 80f;
                }
                else if ((kodPhase == PassiveAbility_502011.Phase.Normal || kodPhase == PassiveAbility_502011.Phase.Blessing) && blessedSword != null)
                {
                    if (enemy == blessedSword)
                    {
                        if (!invHp && !alreadyDoomed && blessedSword.hp > 1f)
                            score += estRemainingHp <= 35f ? 56f : 38f;
                    }
                    else if (enemy != kodUnit && !effectiveIsClash)
                        score -= 28f;
                }
            }
            bool redHuntActive = redUnit != null && wolfUnit != null && !wolfUnit.IsKnockout() && !redPermanentRage;
            if (redHuntActive)
            {
                if (isMass)
                {
                    return HardVetoScore;
                }
                else if (enemy == redUnit)
                {
                    if (!effectiveIsClash)
                        return HardVetoScore;
                    if (threat == null || threat.TargetAlly == null || threat.TargetAlly.faction != Faction.Player)
                        return HardVetoScore;
                    score -= avgHpDmg * 1.5f + 15f;
                    if (dice != null)
                    {
                        for (int di = 0; di < dice.Count; di++)
                        {
                            if (dice[di].Type == BehaviourType.Def)
                                score += 6f;
                        }
                    }
                }
                else if (enemy == wolfUnit)
                {
                    float wolfRemAfter = estRemainingHp - avgHpDmg;
                    if (estRemainingHp <= 35f || (avgHpDmg > 0f && wolfRemAfter <= 22f))
                    {
                        if (!effectiveIsClash)
                            return HardVetoScore;
                        if (avgHpDmg >= Math.Max(1f, estRemainingHp - 15f))
                            score -= 95f;
                    }
                    else
                    {
                        if (estRemainingHp <= 45f && HasBleedOrBurnSignal(card))
                            score -= 45f;
                        score += 28f;
                        if (!wolfUnit.IsBreakLifeZero())
                            score += 14f;
                        if (effectiveIsClash && threat != null)
                        {
                            if (threat.WolfHealsOnHit && effectiveWinRatio >= 0.55f)
                                score += 40f;
                            if (threat.WolfGainsStrengthOnClashWin && effectiveWinRatio < 0.50f)
                                score -= 28f;
                            if (threat.TargetAlly == redUnit && !threat.WolfHealsOnHit && effectiveWinRatio < 0.72f)
                                score -= 22f;
                        }
                    }
                }
                if (bossCtx != null && bossCtx.LittleRedMassImminent && !effectiveIsClash && !hasIncomingMass && (simLight - cost) < 3)
                {
                    score -= 26f;
                }
            }

            // Phase 1: Real Card/Die Mechanic Introspection (vanilla + workshop mods)
            if (myMechanics != CardMechanicFlags.None)
            {
                if ((myMechanics & CardMechanicFlags.DestroysDice) != 0)
                {
                    if (effectiveIsClash && threat != null)
                    {
                        int foeActive = CountActiveDice(threat.Dice);
                        bool isSingleDieNuke = foeActive <= 2 && (threat.RawThreat >= 14f || enemyCardId == 607007 || enemyCardId == 607002);
                        if (isSingleDieNuke)
                            score += 55f;
                        else if (threat.RawThreat >= 12f)
                            score += 22f;
                        else if (threat.RawThreat < 7f)
                            score -= 18f; // Save die-destruction for real nukes, not filler slots
                    }
                    else if (!isMass && !hasIncomingMass)
                    {
                        score -= 12f;
                    }
                }
                if ((myMechanics & CardMechanicFlags.CostSpikeOrLightDenial) != 0)
                {
                    bool nonShimmeringBoss = enemy.MaxHp >= 150
                        && enemy.cardSlotDetail != null
                        && enemy.cardSlotDetail.GetMaxPlayPoint() > 0
                        && !HasCustomBuf<BattleUnitBuf_Nihil>(enemy);
                    if (nonShimmeringBoss && (effectiveIsClash || !invHp))
                        score += (myMechanics & CardMechanicFlags.AppliesFairy) != 0 ? 22f : 16f;
                }
                if ((myMechanics & CardMechanicFlags.TeamDefenseOrMassCounter) != 0)
                {
                    bool dangerousMassOrBurst = false;
                    if (threats != null)
                    {
                        float totalTeamThreat = 0f;
                        for (int ti = 0; ti < threats.Count; ti++)
                        {
                            var th = threats[ti];
                            if (th == null) continue;
                            if (th.IsMassAttack) { dangerousMassOrBurst = true; break; }
                            totalTeamThreat += th.RawThreat;
                        }
                        if (totalTeamThreat >= 26f)
                            dangerousMassOrBurst = true;
                    }
                    if (dangerousMassOrBurst)
                        score += 36f;
                    else if (cost >= 3 && !effectiveIsClash)
                        score -= 22f; // Hold expensive team defense / shockwave for real burst or Mass Attack turns
                }
            }
            if (threat != null && (threat.Mechanics & CardMechanicFlags.LethalResetOrReflect) != 0 && effectiveIsClash)
            {
                bool allyLowHp = ally.MaxHp > 0 && ally.hp < ally.MaxHp * 0.45f;
                if (allyLowHp && effectiveWinRatio < 0.65f)
                    score -= 48f; // Never feed low-HP allies into Onrush / lethal reset / reflect nukes
            }
            if (bossCtx != null && bossCtx.IsCryingChildrenFight && threat != null && threat.IsCryingPenalty && effectiveIsClash)
            {
                score += effectiveWinRatio >= 0.45f ? 110f : 35f;
            }

            // Strictly ID-gated Boss Handlers (Ch.6 -> Endgame)
            if (bossCtx != null)
            {
                if (bossCtx.IsRedMistFight && (UnitHasPassive<PassiveAbility_250022>(enemy) || UnitHasPassive<PassiveAbility_250422>(enemy)))
                {
                    // Binah counter cards: 607201 (Lock), 607202 (Fairy), 607203 (Shockwave), 607204 (Pillar), 607205 (Chain).
                    // Keep legacy 608003/608004/608017 IDs too; never treat Fairy (607202) as Lock.
                    bool isBinahPillar = cardXmlId == 607204 || cardXmlId == 608003 || (myMechanics & CardMechanicFlags.DestroysDice) != 0;
                    bool isBinahLock = cardXmlId == 607201 || cardXmlId == 608004;
                    bool isBinahShockwave = cardXmlId == 607203 || cardXmlId == 608017 || (isMass && (myMechanics & CardMechanicFlags.TeamDefenseOrMassCounter) != 0);

                    if (isBinahShockwave)
                    {
                        bool kaliHorizontal = threats != null && threats.Exists(t => t != null && t.CardData?.card?.GetID()?.id == 607001);
                        score += (kaliHorizontal || hasIncomingMass) ? 160f : -28f;
                    }
                    if (isBinahLock && !invHp)
                    {
                        score += isRedMistEgoActive ? 65f : 38f;
                    }

                    if (effectiveIsClash)
                    {
                        if (enemyCardId == 607007 || enemyCardId == 607002 || enemyCardId == 607022)
                        {
                            if (isBinahPillar)
                                score += 160f;
                            bool hasStrongDef = HasDefenseDieAtLeast(dice, 10);
                            if (effectiveWinRatio >= 0.50f || hasStrongDef)
                            {
                                score += 40f;
                                if (threat?.TargetAlly != null && threat.TargetAlly.hp <= 45f)
                                    score += 30f;
                            }
                            else if (!isBinahPillar && enemyCardId == 607007)
                            {
                                // Avoid throwing weak cards into Onrush (grants Kali free kill/reset).
                                score -= 45f;
                            }
                        }
                        else if (enemyCardId == 607008)
                        {
                            score -= 45f;
                        }
                        else if (enemyCardId == 607003 || enemyCardId == 607004 || enemyCardId == 607005)
                        {
                            // Starve Kali's 8-damage threshold on Level Slash (607005), Upstanding Slash (607003), Spear (607004).
                            bool slashEndured = ally.GetResistHP(BehaviourDetail.Slash) == AtkResist.Endure
                                || ally.GetResistHP(BehaviourDetail.Slash) == AtkResist.Resist
                                || ally.GetResistHP(BehaviourDetail.Slash) == AtkResist.Immune;
                            bool hasBlock8 = HasDefenseDieAtLeast(dice, 8);
                            if (effectiveWinRatio >= 0.50f || hasBlock8)
                                score += slashEndured ? 38f : 22f;
                            else if (isBinahPillar)
                                score -= 24f;
                        }
                    }
                }

                if (bossCtx.IsSnowQueenFight && bossCtx.SnowQueenPrisonsAlive)
                {
                    if (enemyUnitId == 9100402)
                    {
                        int atkDiceCnt = CountAttackDice(dice);
                        if (effectiveIsClash && atkDiceCnt >= 2)
                            score += 80f;
                        else if (atkDiceCnt >= 2)
                            score += 35f;
                        if (enemy == bossCtx.LowestHpIcePrison)
                            score += 25f;
                    }
                    else if (UnitHasPassive<PassiveAbility_1004011>(enemy) && (cost >= 2 || CountAttackDice(dice) >= 2))
                    {
                        score -= 55f;
                    }
                }

                if (bossCtx.IsServantOfWrathFight)
                {
                    // Protect Servant of Wrath / Blind Rage NPCs (9050401 / 9050541):
                    // killing 9050541 while Hermit/Staves live wipes all librarians, and 30 dmg triggers Mass Attack 9905414.
                    if (enemyUnitId == 9050401 || enemyUnitId == 9050541)
                        return HardVetoScore;
                    if (enemyUnitId == 9050402 && !alreadyDoomed)
                        score += 65f;
                    else if ((enemyUnitId == 9050403 || enemyUnitId == 9050543) && !alreadyDoomed)
                        score += enemyUnitId == 9050543 ? 65f : 45f;
                    // Phase 2 Realization (205005): PassiveAbility_505421 clamps Hermit (9050542) at 30 HP against player attacks.
                    else if (enemyUnitId == 9050542)
                    {
                        if (!alreadyDoomed && (enemy.hp > 30f || !enemy.IsBreakLifeZero()))
                            score += 75f;
                        else if (enemy.hp <= 30f && enemy.IsBreakLifeZero() && !effectiveIsClash)
                            score -= 50f;
                    }
                    // Intercept Staves (9050543) and Hermit (9050542) attacks aimed at Blind Rage (9050541).
                    if ((enemyUnitId == 9050542 || enemyUnitId == 9050543)
                        && effectiveIsClash
                        && threat != null && threat.TargetAlly != null
                        && (threat.TargetAlly.UnitData?.unitData?.EnemyUnitId?.id ?? 0) == 9050541)
                    {
                        score += 90f;
                    }
                }

                if (bossCtx.IsBigBirdFight)
                {
                    bool allyCharmed = GetCustomBufStack<BattleUnitBuf_BigBird_Charm>(ally) > 0
                        || GetCustomBufStack<BattleUnitBuf_Final_BigBird_Charm>(ally) > 0;
                    // 902710 (Sleep / Lullaby from killing Eyeball Chick): staggers Big Bird & zeroes Salvation die power.
                    if (cardXmlId == 902710 && enemyUnitId == 9080101)
                    {
                        score += enemyCardId == 902702 ? 360f : 260f;
                    }
                    // 902709 (rescue intercept card granted when an ally is charmed)
                    if (cardXmlId == 902709 && enemyUnitId == 9080101)
                    {
                        score += enemyCardId == 902702 ? 220f : 120f;
                    }
                    if (cardXmlId == 902708 || cardXmlId == 9908131)
                    {
                        score += (enemyUnitId == 9080101 || enemyUnitId == 9080511) ? 260f : 60f;
                    }
                    if (enemyUnitId == 9080511 && effectiveIsClash)
                    {
                        bool targetIsCharmed = threat?.TargetAlly != null
                            && GetCustomBufStack<BattleUnitBuf_Final_BigBird_Charm>(threat.TargetAlly) > 0;
                        bool targetInDanger = targetIsCharmed
                            || (threat?.TargetAlly != null && (threat.TargetAlly.IsBreakLifeZero() || threat.TargetAlly.hp < 35f));
                        bool isSalvation = enemyCardId == 9908111 || enemyCardId == 9908114;
                        bool isBiteOff = enemyCardId == 9908113 && targetInDanger;
                        bool isBinahNullify = cardXmlId == 607204 || cardXmlId == 607201 || cardXmlId == 9908131;
                        if (isSalvation && isBinahNullify)
                            score += 560f;
                        else if (!allyCharmed && (isSalvation || isBiteOff || targetIsCharmed))
                            score += (effectiveWinRatio >= 0.65f || isBinahNullify) ? 480f : 260f;
                        else if (isSalvation && effectiveWinRatio >= 0.45f)
                            score += 120f;
                    }
                    if (IncomingMassHasCard(incomingMassList, 9908114))
                    {
                        score += 60f + ComputeCardAvgRoll(ally, card) * 12f; // Prefer highest-rolling cards to survive Darkness (ALL SUM).
                    }
                    if (allyCharmed && (enemyUnitId == 9080101 || enemyUnitId == 9080511))
                    {
                        score += (enemyCardId == 902702 || enemyCardId == 9908111 || enemyCardId == 9908114) ? 140f : 55f;
                    }
                    else if (threat != null && threat.TargetAlly != null
                        && (GetCustomBufStack<BattleUnitBuf_BigBird_Charm>(threat.TargetAlly) > 0
                            || GetCustomBufStack<BattleUnitBuf_Final_BigBird_Charm>(threat.TargetAlly) > 0)
                        && effectiveIsClash && effectiveWinRatio >= 0.45f)
                    {
                        score += 90f;
                    }
                    else if (enemyUnitId == 9080102 && !alreadyDoomed)
                    {
                        // Prioritize killing Eyeball Chicks in 208001 to earn the 902710 Sleep gimmick card.
                        score += 45f;
                    }
                }

                if (bossCtx.IsPunishingBirdFight)
                {
                    bool smallBirdBaited = bossCtx.PunishingBirdIndex >= 0
                        && queuedDmg != null
                        && queuedDmg.TryGetValue(bossCtx.PunishingBirdIndex, out float sbq)
                        && sbq > 0f;
                    if (cardXmlId == 980224)
                    {
                        if (effectiveIsClash && enemy == bossCtx.PunishingBirdUnit && enemyCardId == 980212)
                            return 600f;
                        return HardVetoScore;
                    }
                    if (isMass && bossCtx.PunishingBirdUnit != null)
                        return HardVetoScore;
                    if (enemy == bossCtx.PunishingBirdUnit)
                    {
                        // Never kill Punishing Bird (PassiveAbility_802011.OnDie kills all librarians).
                        if (enemy.hp <= 45f || (!invHp && avgHpDmg >= estRemainingHp))
                            return HardVetoScore;
                        // Never clash Punishing Bird with Attack dice (+50 Power retaliation + instant stagger).
                        if (effectiveIsClash && CountAttackDice(dice) > 0)
                            return HardVetoScore;
                        if (!effectiveIsClash)
                        {
                            if (!bossCtx.PunishingBirdKeepersAlive
                                && AllyHoldsSmallBirdLockAnyZone(ally)
                                && !ally.IsBreakLifeZero()
                                && !bossCtx.PunishingBirdEnraged
                                && !smallBirdBaited
                                && CountAttackDice(dice) > 0)
                            {
                                bool isFarCard = card.GetSpec() != null && card.GetSpec().Ranged == CardRange.Far;
                                bool hasLockInHand = AllyHoldsSmallBirdLock(ally);
                                // Avoid 0-HP-damage Degraded Pillar baits that fail to trigger Punishment! (#980212) via OnTakeDamageByAttack.
                                float dmgBias = avgHpDmg * 6f + (avgHpDmg >= 3f ? 25f : -60f) - (cardXmlId == 607204 ? 120f : 0f);
                                score += (hasLockInHand ? 160f : 110f) - cost * 15f + dmgBias
                                    + (isFarCard ? -40f : 50f)
                                    + (ally == bossCtx.AllyHoldingSmallBirdEvade ? 30f : 0f)
                                    - (ally.hp <= 20f && AllyTargetedByPunishingBird(ally, bossCtx.PunishingBirdUnit, threats) ? 60f : 0f);
                            }
                            else
                            {
                                return HardVetoScore;
                            }
                        }
                    }
                    else if (UnitHasPassive<PassiveAbility_802021>(enemy) && !alreadyDoomed)
                    {
                        bool isFarCard = card.GetSpec() != null && card.GetSpec().Ranged == CardRange.Far;
                        bool hasHealthyMeleeAlly = false;
                        if (isFarCard && enemies != null && BattleObjectManager.instance != null)
                        {
                            var kAllies = BattleObjectManager.instance.GetAliveList(Faction.Player);
                            if (kAllies != null)
                            {
                                for (int kai = 0; kai < kAllies.Count; kai++)
                                {
                                    var ka = kAllies[kai];
                                    if (ka != null && ka != ally && !ka.IsKnockout() && !ka.IsBreakLifeZero() && (ka.Book?.GetBookClassInfoId()?.id ?? 0) != 8)
                                    {
                                        hasHealthyMeleeAlly = true;
                                        break;
                                    }
                                }
                            }
                        }
                        if (hasHealthyMeleeAlly && (enemy.hp <= 40f || estRemainingHp <= 40f || (!invHp && avgHpDmg >= estRemainingHp - 15f)))
                            score -= 220f;
                        if (effectiveIsClash && enemyCardId == 980221)
                        {
                            if (effectiveWinRatio >= 0.45f)
                                score += 140f;
                            else if (effectiveWinRatio < 0.4f)
                                score -= 20f;
                            else
                                score += 85f;
                        }
                        else
                        {
                            score += 85f;
                        }
                        bool isLowestKeeper = true;
                        if (enemies != null)
                        {
                            for (int ki = 0; ki < enemies.Count; ki++)
                            {
                                var ke = enemies[ki];
                                if (ke != null && !ke.IsKnockout() && ke != enemy
                                    && UnitHasPassive<PassiveAbility_802021>(ke) && ke.hp < enemy.hp)
                                {
                                    isLowestKeeper = false;
                                    break;
                                }
                            }
                        }
                        if (isLowestKeeper && !(effectiveIsClash && enemyCardId == 980221 && effectiveWinRatio < 0.4f))
                            score += 110f;
                        // Protect staggered teammates or anyone carrying Forest Keeper's Lock (980224) in hand/deck/discard so no Lock is ever lost.
                        if (effectiveIsClash && threat?.TargetAlly != null && effectiveWinRatio >= 0.45f)
                        {
                            bool protectTarget = threat.TargetAlly.IsBreakLifeZero()
                                || AllyHoldsSmallBirdLockAnyZone(threat.TargetAlly);
                            if (protectTarget)
                                score += 160f;
                        }
                    }
                }

                if (bossCtx.IsJudgementBirdFight)
                {
                    // Standalone Judgement Bird (208003): burst Judgement Bird (200 HP) directly before R3 Ceaseless Judgement;
                    // damaging Runaway Birds (9080302) triggers Piercing Shriek next round and they die automatically when Judgement Bird dies.
                    if (isMass && bossCtx.RunawayBirdsAlive)
                        return HardVetoScore;
                    if (enemyUnitId == 9080301 || UnitHasPassive<PassiveAbility_803011>(enemy))
                    {
                        int allySin = GetCustomBufStack<BattleUnitBuf_LongBird_Sin>(ally);
                        if (effectiveIsClash && enemyCardId == 980311 && allySin >= 5)
                            score -= 220f;
                        else if (!alreadyDoomed)
                        {
                            score += 280f + avgHpDmg * 10f + avgBpDmg * 2f;
                            if (Singleton<StageController>.Instance != null && Singleton<StageController>.Instance.RoundTurn <= 2 && !enemy.IsBreakLifeZero() && avgHpDmg < 6f)
                                score -= 45f;
                        }
                    }
                    else if (enemyUnitId == 9080302 || UnitHasPassive<PassiveAbility_803021>(enemy))
                    {
                        int atkCount = CountAttackDice(dice);
                        if (atkCount > 0)
                            score -= (effectiveIsClash && threat?.TargetAlly != null && threat.TargetAlly.IsBreakLifeZero()) ? 40f : 240f;
                        else if (effectiveIsClash)
                            score += 20f;
                    }
                }

                if (bossCtx.IsGeburaFinalRedHood)
                {
                    // Never kill Crimson Scar (9060511) while Wolf lives (instant party wipe),
                    // and never deal the killing blow to Wolf (9060512) so Crimson Scar does not enter Rage.
                    // Account for cumulative queued damage in the same round so burst turns never overshoot Wolf's HP.
                    bool incomingScarMass = IncomingMassHasCard(incomingMassList, 9906105)
                        || IncomingMassHasCard(incomingMassList, 9906106)
                        || IncomingMassHasCard(incomingMassList, 9906114);
                    int atkCount = CountAttackDice(dice);
                    if (enemyUnitId == 9060511)
                    {
                        if (atkCount > 0 && (enemy.hp <= 75f || avgHpDmg >= estRemainingHp - 20f))
                            return HardVetoScore;
                        if (incomingScarMass)
                            score += atkCount == 0 ? 110f : 35f;
                        else
                            score -= 120f;
                    }
                    if (enemyUnitId == 9060512)
                    {
                        int wolfBurn = enemy.bufListDetail != null ? GetStack(enemy, KeywordBuf.Burn) : 0;
                        int wolfBleed = enemy.bufListDetail != null ? GetStack(enemy, KeywordBuf.Bleeding) : 0;
                        float wolfDot = wolfBurn + wolfBleed * 0.5f;
                        float queuedWolfDmg = 0f;
                        int wolfIdx = enemies != null ? enemies.IndexOf(enemy) : -1;
                        if (wolfIdx >= 0 && queuedDmg != null && queuedDmg.TryGetValue(wolfIdx, out float qwd))
                            queuedWolfDmg = qwd;
                        float wolfAfter = enemy.hp - queuedWolfDmg * 1.35f - wolfDot;
                        bool targetsScar = effectiveIsClash && (threat?.TargetAlly?.UnitData?.unitData?.EnemyUnitId?.id ?? 0) == 9060511;
                        bool wouldKillWolf = wolfAfter <= 55f || (wolfAfter - avgHpDmg * 1.35f) <= 35f || enemy.hp <= 55f;
                        if (wouldKillWolf)
                        {
                            // Keep Crimson Scar alive by allowing pure defense or non-lethal redirects when Wolf targets her.
                            if (atkCount > 0 && !(targetsScar && avgHpDmg * 1.25f < enemy.hp - 25f))
                                return HardVetoScore;
                            if (targetsScar)
                                score += atkCount == 0 ? 220f : 150f;
                            else if (incomingScarMass)
                                score += 90f;
                        }
                        else if (enemy.hp <= 150f && HasBleedOrBurnSignal(card) && !targetsScar)
                        {
                            score -= 180f;
                        }
                        else if (targetsScar)
                        {
                            score += atkCount == 0 ? 180f : 130f;
                        }
                    }
                }

                if (bossCtx.GeburaFinalWolfEaten && enemyUnitId == 9060521 && !enemy.IsBreakLifeZero())
                {
                    score += 120f + avgBpDmg * 2.5f;
                }

                if (bossCtx.IsChesedFinalLumberjack)
                {
                    // PassiveAbility_705211 grants Logging +Power equal to target's unspent Light; spend down to 0 without negative scores causing passes.
                    int remLight = Math.Max(0, simLight - cost);
                    score += cost * 38f + (remLight == 0 ? 110f : 0f);

                    if (enemyUnitId == 9070522 && !effectiveIsClash && !alreadyDoomed)
                        score += 65f;
                    if (effectiveIsClash && enemyUnitId == 9070521 && effectiveWinRatio >= 0.40f)
                        score += 180f + (threat?.TargetAlly != null ? 60f : 0f);
                    if (effectiveIsClash && enemyUnitId == 9070521 && enemyCardId == 9907215)
                    {
                        bool targetingTree = (threat?.TargetAlly?.UnitData?.unitData?.EnemyUnitId?.id ?? 0) == 9070522;
                        if (effectiveWinRatio >= 0.30f)
                            score += (targetingTree ? 400f : 280f) + effectiveWinRatio * 180f;
                        else if (effectiveWinRatio < 0.25f)
                            score -= 100f;
                    }
                }

                if (bossCtx.IsWayBackHomeFight)
                {
                    if (enemyUnitId == 9070301 || enemyUnitId == 9070533 || UnitHasPassive<PassiveAbility_703011>(enemy))
                        return HardVetoScore;
                    if (enemyUnitId == 9070303 || enemyUnitId == 9070532 || UnitHasPassive<PassiveAbility_703031>(enemy))
                    {
                        bool catImmune = enemy.GetResistHP(BehaviourDetail.Slash) == AtkResist.Immune
                            && enemy.GetResistBP(BehaviourDetail.Slash) == AtkResist.Immune;
                        if (catImmune)
                        {
                            if (!effectiveIsClash && !isMass)
                                return HardVetoScore;
                            if (effectiveIsClash && !HasCustomBuf<BattleUnitBuf_WayBackHome_Target>(ally) && effectiveWinRatio >= 0.45f)
                            {
                                bool heavyCatAtk = enemyCardId == 970332 || enemyCardId == 970333 || enemyCardId == 970334;
                                score += heavyCatAtk ? 75f : 45f;
                            }
                        }
                        else if (!alreadyDoomed)
                        {
                            score += 95f;
                        }
                    }
                    else if (enemyUnitId == 9070302 || enemyUnitId == 9070531 || UnitHasPassive<PassiveAbility_703021>(enemy))
                    {
                        // Friends! Let's Go Home~! (970322) causes instant party wipe if <2 clashes are won/drawn.
                        if (enemyCardId == 970322 && effectiveIsClash)
                            score += 300f + effectiveWinRatio * 200f + effectiveAllWinOrDrawProb * 280f;
                        if (IncomingMassHasCard(incomingMassList, 970323))
                            score += 160f;
                        if (!alreadyDoomed)
                            score += enemy.IsBreakLifeZero() ? 115f : 55f;
                    }
                }

                if (bossCtx.IsXiaoFight && UnitHasPassive<PassiveAbility_150037>(enemy) && !alreadyDoomed)
                {
                    score += 45f;
                    // On active-Power turns (even scenes), winning clashes prevents massive BurnSpread stacks.
                    if (effectiveIsClash && !enemy.IsNullifyPower() && threat != null && !threat.IsReverseScale)
                        score += effectiveWinRatio >= 0.60f ? 40f : (effectiveWinRatio < 0.35f ? -30f : 0f);
                }

                if (bossCtx.IsWizardFight)
                {
                    if (cardXmlId == 9907631)
                        score += 180f;
                    if (enemyUnitId == 9070551 && !alreadyDoomed)
                        score += 40f;
                }

                if (bossCtx.IsPriceOfSilenceFight)
                {
                    // Always focus-fire LowestHpRemnant (9090202) until doomed so Hokma kills >= 1 Remnant
                    // every round (reaches 12 kills by Scene 12 and minimizes KillOverheadAlly drain).
                    if (enemyUnitId == 9090202)
                    {
                        int burnStacks = enemy.bufListDetail != null ? GetStack(enemy, KeywordBuf.Burn) : 0;
                        int bleedStacks = enemy.bufListDetail != null ? GetStack(enemy, KeywordBuf.Bleeding) : 0;
                        float dotDoom = burnStacks + bleedStacks * 0.5f;
                        bool remnantDoomedOrLow = (estRemainingHp - dotDoom) <= 0f || estRemainingHp <= 10f;
                        // PassiveAbility_902021 copies every slotted card at OnStartBattle onto surviving Remnants.
                        // Never feed 3+ cost nukes onto a Remnant already doomed by queued dmg/DoT or finishable by cheap cards.
                        if (cost >= 3 && (alreadyDoomed || remnantDoomedOrLow))
                            return HardVetoScore;
                        if (cost >= 4 && (bossCtx.AliveRemnantCount >= 2 || estRemainingHp > avgHpDmg))
                            score -= 120f;
                    }
                    if (enemyUnitId == 9090202 && !alreadyDoomed)
                    {
                        bool isLowest = enemy == bossCtx.LowestHpRemnant;
                        bool urgentKill = bossCtx.AliveRemnantCount >= 2;
                        float hpRatio = enemy.MaxHp > 0 ? Math.Max(0f, Math.Min(1f, enemy.hp / (float)enemy.MaxHp)) : 1f;
                        if (isLowest)
                        {
                            score += urgentKill
                                ? (190f + (1f - hpRatio) * 90f + avgHpDmg * 2.0f)
                                : (120f + (1f - hpRatio) * 55f + avgHpDmg * 1.4f);
                        }
                        else if (enemy.IsBreakLifeZero() || estRemainingHp <= 25f)
                        {
                            score += 95f + avgHpDmg * 1.2f;
                        }
                        else
                        {
                            score += urgentKill ? -35f : 5f;
                        }
                        // Respect +3 Power buffs from PassiveAbility_902021 without starving the LowestHpRemnant kill.
                        if (HasCustomBuf<BattleUnitBuf_Silence_OneSide>(enemy))
                            score += effectiveIsClash ? (isLowest ? 80f : 20f) : (isLowest ? -25f : -20f);
                        else if (HasCustomBuf<BattleUnitBuf_Silence_Parrying>(enemy))
                        {
                            int enemyCardCost = threat?.CardData?.card?.GetCost() ?? 0;
                            bool allyLowBp = ally.breakDetail != null && ally.breakDetail.breakGauge <= 25;
                            if (enemyCardCost >= 2 || allyLowBp)
                                score += effectiveIsClash ? (effectiveWinRatio >= 0.45f ? 30f : -10f) : -15f;
                            else
                                score += effectiveIsClash ? -22f : 15f;
                        }
                    }
                    else if (enemyUnitId == 9090201 && !alreadyDoomed)
                    {
                        bool bossKillable = enemy.hp <= 65f || GetCustomBufStack<BattleUnitBuf_Silence_TimeOut>(enemy) > 0 || bossCtx.AliveRemnantCount == 0;
                        score += bossKillable ? (340f + avgHpDmg * 4f) : (enemy.IsBreakLifeZero() ? 160f : 95f);
                    }
                }

                if (bossCtx.IsBinahFinalFight)
                {
                    if (isMass && enemies != null)
                    {
                        for (int bi = 0; bi < enemies.Count; bi++)
                        {
                            var be = enemies[bi];
                            if (be != null && !be.IsKnockout() && !be.IsBreakLifeZero()
                                && (be.UnitData?.unitData?.EnemyUnitId?.id ?? 0) == 9080521)
                                return HardVetoScore; // Avoid waking Beak's PUNISHMENT!! (#9908214) with Mass Attacks.
                        }
                    }
                    bool keepersHaveVigil = false;
                    BattleUnitModel lowestActiveKeeper = null;
                    float lowestKeeperHp = float.MaxValue;
                    bool beakInAnger = false;
                    if (enemies != null)
                    {
                        for (int ki = 0; ki < enemies.Count; ki++)
                        {
                            var ke = enemies[ki];
                            if (ke == null || ke.IsKnockout()) continue;
                            int keId = ke.UnitData?.unitData?.EnemyUnitId?.id ?? 0;
                            if (keId == 9080522 && ke.IsTargetable(ally))
                            {
                                if (HasCustomBuf<BattleUnitBuf_SmallBird_Vigil_Final>(ke))
                                    keepersHaveVigil = true;
                                if (!ke.IsBreakLifeZero() && ke.hp < lowestKeeperHp)
                                {
                                    lowestKeeperHp = ke.hp;
                                    lowestActiveKeeper = ke;
                                }
                            }
                            else if (keId == 9080521 && threats != null)
                            {
                                for (int ti = 0; ti < threats.Count; ti++)
                                {
                                    var t = threats[ti];
                                    int tcid = t?.CardData?.card?.GetID()?.id ?? 0;
                                    if (t != null && t.Enemy == ke && (tcid == 9908213 || tcid == 9908214))
                                    {
                                        beakInAnger = true;
                                        break;
                                    }
                                }
                            }
                        }
                    }
                    if (enemyUnitId == 9080521)
                    {
                        // PassiveAbility_805211 grants Beak +50 Power in Attack-vs-Attack clashes; burst unopposed when safe.
                        bool beakAtkCard = enemyCardId == 9908211 || enemyCardId == 9908213 || enemyCardId == 9908214;
                        if (effectiveIsClash && CountAttackDice(dice) > 0 && beakAtkCard)
                            return HardVetoScore;
                        else if (effectiveIsClash && CountAttackDice(dice) == 0 && (enemyCardId == 9908213 || enemyCardId == 9908214)
                            && threat?.TargetAlly != null && threat.TargetAlly.hp < threat.TargetAlly.MaxHp * 0.6f)
                        {
                            score += 180f;
                        }
                        else if (!effectiveIsClash && !alreadyDoomed)
                        {
                            if (keepersHaveVigil && !beakInAnger)
                                score -= 120f; // Avoid feeding +Strength to Keepers while SmallBird_Vigil_Final is active.
                            else
                            {
                                score += 260f + avgHpDmg * 2.5f + avgBpDmg * (beakInAnger ? 4.0f : 2.5f);
                                if (enemy.hp <= 100f || enemy.IsBreakLifeZero())
                                    score += 120f;
                            }
                        }
                    }
                    else if (enemyUnitId == 9080522)
                    {
                        // Immortal Keepers revive after 3 turns; neutralize them while SmallBird_Vigil_Final is up.
                        bool keeperAtkCard = enemyCardId == 9908221 || enemyCardId == 9908222 || enemyCardId == 9908223;
                        if (effectiveIsClash && keeperAtkCard && effectiveWinRatio >= 0.45f)
                        {
                            score += keepersHaveVigil ? 160f : 95f;
                            if (threat?.TargetAlly != null
                                && (threat.TargetAlly.IsBreakLifeZero() || threat.TargetAlly.hp < threat.TargetAlly.MaxHp * 0.5f))
                            {
                                score += 85f;
                            }
                        }
                        else if (!effectiveIsClash)
                        {
                            if (keepersHaveVigil && !alreadyDoomed && enemy == lowestActiveKeeper)
                                score += 120f;
                            else
                                score -= 140f;
                        }
                    }
                    else if ((enemyUnitId == 9080512 || enemyUnitId == 9080532) && !alreadyDoomed)
                    {
                        if (enemyUnitId == 9080532)
                        {
                            // Phase 3 Runaway Birds trigger Piercing Shriek when damaged; burst Justitia (9080531) directly.
                            int atkCount = CountAttackDice(dice);
                            if (atkCount > 0)
                                score -= (effectiveIsClash && threat?.TargetAlly != null && threat.TargetAlly.IsBreakLifeZero()) ? 40f : 220f;
                            else if (effectiveIsClash)
                                score += 20f;
                        }
                        else
                        {
                            score += 65f;
                            if (enemies != null)
                            {
                                bool isLowest = true;
                                for (int ki = 0; ki < enemies.Count; ki++)
                                {
                                    var ke = enemies[ki];
                                    int keId = ke?.UnitData?.unitData?.EnemyUnitId?.id ?? 0;
                                    if (ke != null && !ke.IsKnockout() && ke != enemy && keId == enemyUnitId && ke.hp < enemy.hp)
                                    {
                                        isLowest = false;
                                        break;
                                    }
                                }
                                if (isLowest)
                                    score += 85f;
                            }
                        }
                    }
                    else if (enemyUnitId == 9080531)
                    {
                        bool finalRunawayAlive = false;
                        if (enemies != null)
                        {
                            for (int ri = 0; ri < enemies.Count; ri++)
                            {
                                var re = enemies[ri];
                                if (re != null && !re.IsKnockout() && (re.UnitData?.unitData?.EnemyUnitId?.id ?? 0) == 9080532)
                                {
                                    finalRunawayAlive = true;
                                    break;
                                }
                            }
                        }
                        if (isMass && finalRunawayAlive)
                            return HardVetoScore;
                        if (effectiveIsClash && enemyCardId == 9908311)
                        {
                            int allySin = GetCustomBufStack<BattleUnitBuf_LongBird_Sin_Final>(ally);
                            score += allySin >= 5 ? -200f : (allySin < 4 ? 140f : 0f);
                        }
                        else if (!alreadyDoomed)
                            score += 280f + avgHpDmg * 8f + avgBpDmg * 2f;
                    }
                    else if (enemyUnitId == 9080541 && !alreadyDoomed)
                    {
                        // PassiveAbility_805512: Twilight is HP-Immune until Eggs crack via stagger (BP damage).
                        score += 90f + avgBpDmg * 5.0f;
                        if (effectiveIsClash && (enemyCardId == 9908522 || enemyCardId == 9908516 || enemyCardId == 9908531) && effectiveWinRatio >= 0.35f)
                            score += 180f + effectiveWinRatio * 100f;
                        else if (effectiveIsClash && (cardXmlId == 607204 || cardXmlId == 607201 || cardXmlId == 607202))
                            score += 95f;
                    }
                }

                if (bossCtx.IsHokmaFinalFight)
                {
                    if (cardXmlId == 9909999)
                    {
                        if (enemyUnitId == 9090521)
                            return 700f;
                        return HardVetoScore;
                    }
                    var tAlly = threat?.TargetAlly;
                    if (effectiveIsClash && tAlly != null)
                    {
                        if (tAlly.UnitData?.unitData != null
                            && tAlly.UnitData.unitData.isSephirah && tAlly.hp < tAlly.MaxHp * 0.7f)
                        {
                            score += 110f;
                        }
                        if (tAlly.IsBreakLifeZero() || tAlly.hp < tAlly.MaxHp * 0.55f
                            || (tAlly.breakDetail != null && tAlly.breakDetail.breakGauge < 20))
                        {
                            score += 140f;
                        }
                    }
                    bool isImmortalApostle = enemyUnitId == 9090512 || enemyUnitId == 9090514 || enemyUnitId == 9090515;
                    if ((isImmortalApostle && (enemy.IsBreakLifeZero() || enemy.hp <= 1f) && !effectiveIsClash)
                        || (enemyUnitId == 9090513 && enemy.hp <= 1f && !effectiveIsClash))
                    {
                        score -= 150f;
                    }
                    else if (enemyUnitId == 9090512 && !enemy.IsBreakLifeZero())
                    {
                        int gBreak = enemy.breakDetail != null ? enemy.breakDetail.breakGauge : 999;
                        if (hasIncomingMass)
                            score += 90f; // Keep Mass Attack defense competitive against I am thy Saviour (#9909113).
                        else
                        {
                            int gIdx = enemies != null ? enemies.IndexOf(enemy) : -1;
                            float qg = (gIdx >= 0 && queuedDmg != null && queuedDmg.TryGetValue(gIdx, out float qgv)) ? qgv : 0f;
                            // queuedDmg tracks HP damage (reduced by Guard resistance), so shift fire after ~28 HP dmg queued.
                            float gThreshold = Math.Min(28f, gBreak * 0.7f);
                            bool gCovered = qg >= gThreshold;
                            if (!gCovered)
                            {
                                if (!effectiveIsClash || effectiveWinRatio >= 0.35f)
                                    score += 280f + avgBpDmg * 3.0f + (gBreak <= 40 ? 120f : 0f)
                                        + (enemy == bossCtx.HokmaLowestBpGuardian ? 140f : 0f);
                                else
                                    score += 30f; // Avoid wasting losing clashes on Guardian Apostle.
                            }
                            else
                            {
                                score -= 110f; // Shift fire to the other Guardian Apostle so both stagger together.
                            }
                        }
                    }
                    else if (enemyUnitId == 9090521)
                    {
                        // PassiveAbility_9055121: 9909112 (Rise and Serve Me) is scripted Phase 4 transition — do not waste clashes on it.
                        if (effectiveIsClash && enemyCardId == 9909113 && effectiveWinRatio >= 0.45f)
                            score += 220f;
                        if (!bossCtx.HokmaGuardiansUnbroken || enemy.IsBreakLifeZero())
                            score += 420f + avgHpDmg * 6f + avgBpDmg * 2f;
                    }
                    else if ((enemyUnitId == 9090513 || enemyUnitId == 9090514 || enemyUnitId == 9090515)
                        && !enemy.IsBreakLifeZero() && !alreadyDoomed && !bossCtx.HokmaGuardiansUnbroken)
                    {
                        score += 50f;
                    }
                }

                if (bossCtx.IsOzmaFight)
                {
                    bool allyHasOblivion = HasCustomBuf<BattleUnitBuf_Ozma_Oblivion>(ally);
                    bool realJackAlive = false;
                    if (enemies != null)
                    {
                        for (int oi = 0; oi < enemies.Count; oi++)
                        {
                            var oe = enemies[oi];
                            int oeId = oe?.UnitData?.unitData?.EnemyUnitId?.id ?? 0;
                            if (oe == null || oe.IsKnockout() || (oeId != 9070402 && oeId != 9070542)) continue;
                            var oplist = oe.passiveDetail?.PassiveList;
                            if (oplist == null) continue;
                            for (int pi = 0; pi < oplist.Count; pi++)
                            {
                                if ((oplist[pi] is PassiveAbility_705421 p705a && !p705a.IsTransformed && p705a.IsRealPumpkin)
                                    || (oplist[pi] is PassiveAbility_704021 p704a && !p704a.IsTransformed && p704a.IsRealPumpkin))
                                {
                                    realJackAlive = true;
                                    break;
                                }
                            }
                            if (realJackAlive) break;
                        }
                    }

                    bool isOzmaJack = enemyUnitId == 9070542 || enemyUnitId == 9070402;
                    if (isOzmaJack)
                    {
                        bool isRealPumpkin = false;
                        bool isTransformed = false;
                        var plist = enemy.passiveDetail?.PassiveList;
                        if (plist != null)
                        {
                            for (int pi = 0; pi < plist.Count; pi++)
                            {
                                if (plist[pi] is PassiveAbility_705421 p705)
                                {
                                    isRealPumpkin = p705.IsRealPumpkin;
                                    isTransformed = p705.IsTransformed;
                                    break;
                                }
                                if (plist[pi] is PassiveAbility_704021 p704)
                                {
                                    isRealPumpkin = p704.IsRealPumpkin;
                                    isTransformed = p704.IsTransformed;
                                    break;
                                }
                            }
                        }
                        if (!isTransformed && isRealPumpkin)
                        {
                            if (!allyHasOblivion)
                                return HardVetoScore;
                            score += 400f;
                        }
                        else if (allyHasOblivion && realJackAlive)
                        {
                            return HardVetoScore;
                        }
                        else if (!alreadyDoomed)
                        {
                            score += 40f;
                        }
                        if (!allyHasOblivion && effectiveIsClash && threat?.TargetAlly != null
                            && HasCustomBuf<BattleUnitBuf_Ozma_Oblivion>(threat.TargetAlly)
                            && !( !isTransformed && isRealPumpkin ))
                        {
                            bool targetLowBp = threat.TargetAlly.breakDetail != null && threat.TargetAlly.breakDetail.breakGauge <= 25;
                            score += 120f + 220f * effectiveWinRatio + (targetLowBp ? 60f : 0f);
                        }
                    }
                    else if (enemyUnitId == 9070541 || enemyUnitId == 9070401)
                    {
                        if (allyHasOblivion && realJackAlive)
                            return HardVetoScore;
                        if (!allyHasOblivion && effectiveIsClash && threat?.TargetAlly != null
                            && HasCustomBuf<BattleUnitBuf_Ozma_Oblivion>(threat.TargetAlly))
                        {
                            bool targetLowBp = threat.TargetAlly.breakDetail != null && threat.TargetAlly.breakDetail.breakGauge <= 25;
                            score += 100f + 190f * effectiveWinRatio + (targetLowBp ? 50f : 0f);
                        }
                        if (!alreadyDoomed)
                            score += 50f;
                    }
                }

                if (bossCtx.IsKingOfGreedFight)
                {
                    if (cardXmlId == 902522)
                    {
                        if (!IncomingMassHasCard(incomingMassList, 902505))
                            return HardVetoScore;
                        return 240f;
                    }
                    if (cardXmlId == 9905322 || cardXmlId == 9905323)
                    {
                        if (!IncomingMassHasCard(incomingMassList, 9905305))
                            return HardVetoScore;
                        return 260f;
                    }
                    if (enemyUnitId == 9050533 && !alreadyDoomed)
                    {
                        score += 180f + avgHpDmg * 2.0f;
                    }
                    if (cardXmlId == 902523)
                    {
                        if (!effectiveIsClash || enemyCardId != 902515)
                            return HardVetoScore;
                        return 260f;
                    }
                    if (UnitHasPassive<PassiveAbility_503031>(enemy))
                    {
                        if (alreadyDoomed)
                            return HardVetoScore;
                        score += allyHasKogFragment ? -45f : 70f;
                    }
                }

                if (bossCtx.IsMosbFinalFight)
                {
                    if ((enemyUnitId == 9060534 || enemyUnitId == 9060535) && !alreadyDoomed)
                    {
                        // Kill Melted Corpses before Mountain of Smiling Bodies eats them (PassiveAbility_605301 heals 30% HP on ally kill).
                        score += enemy.hp <= 45f ? 150f : 90f;
                    }
                    else if (effectiveIsClash && effectiveWinRatio >= 0.35f)
                    {
                        if (enemyCardId == 9906301 || enemyCardId == 9906302)
                            score += 240f + effectiveWinRatio * 120f;
                        else if (enemyCardId == 9906305)
                            score += 150f;
                    }
                }

                // Tiphereth Realization Phase 2: Knight of Despair — stagger blessed sword, stick 3 Fatal swords via clash, then burst targetable knight.
                if (bossCtx.HasFatalDespairSwords && isMass)
                    return HardVetoScore;
                if (effectiveIsClash && (enemyCardId == 9905215 || enemyCardId == 9905216 || enemyCardId == 9905217))
                {
                    score += 180f + effectiveWinRatio * 120f;
                }
                if (enemy.bufListDetail?.GetActivatedBuf(KeywordBuf.KnightOfDespairBlessing) != null
                    && !enemy.IsBreakLifeZero() && !alreadyDoomed)
                {
                    score += 95f;
                }
                if (enemyUnitId == 9050521 && !alreadyDoomed)
                {
                    score += 140f;
                }

                if (bossCtx.IsJesterNihilFight)
                {
                    bool isStatue = UnitHasPassive<PassiveAbility_505511>(enemy)
                        || UnitHasPassive<PassiveAbility_505521>(enemy)
                        || UnitHasPassive<PassiveAbility_505531>(enemy)
                        || UnitHasPassive<PassiveAbility_505541>(enemy);
                    if (bossCtx.NihilStatuesAlive)
                    {
                        if (isStatue && alreadyDoomed)
                            return HardVetoScore;
                        if (isStatue)
                            score += 110f; // Fast-break all 4 Magical Girl statues cleanly
                        else if (enemy == bossCtx.NihilUnit && !effectiveIsClash)
                            score -= 60f;
                    }
                    else if (bossCtx.NihilUnit != null)
                    {
                        bool allyMatchesPhase = IsAllyMatchingNihilPhase(ally, bossCtx.NihilPhase);
                        if (enemy == bossCtx.NihilUnit)
                        {
                            if (allyMatchesPhase && bossCtx.NihilPhase != PassiveAbility_505500.Phase.NIHIL)
                                score += 55f;
                            else if (!allyMatchesPhase && effectiveIsClash && bossCtx.NihilPhase != PassiveAbility_505500.Phase.GREED && bossCtx.NihilHasMatchingAlly)
                            {
                                // Never feed -5 Power clashes into Nihil's HATRED Arcana Slave counter or DESPAIR phase.
                                if (bossCtx.NihilPhase == PassiveAbility_505500.Phase.HATRED)
                                    score -= 220f;
                                else if (bossCtx.NihilPhase == PassiveAbility_505500.Phase.DESPAIR)
                                    score -= 140f;
                                else
                                    score -= 60f;
                            }
                        }
                        else if (enemyUnitId == 9050556 && !alreadyDoomed)
                        {
                            // Sword without an Owner during DESPAIR: let non-Justice allies handle them cleanly.
                            score += allyMatchesPhase ? -40f : 65f;
                        }

                        if (bossCtx.NihilPhase == PassiveAbility_505500.Phase.GREED)
                        {
                            // Ensure every ally negates The Road of Gold (9905535) so Nihil takes 50 dmg instead of healing 20.
                            if (cardXmlId == 9905536)
                                return IncomingMassHasCard(incomingMassList, 9905535) ? 520f : HardVetoScore;
                            if (IncomingMassHasCard(incomingMassList, 9905535))
                                score += 160f;
                            else if (enemy == bossCtx.NihilUnit && effectiveIsClash && effectiveWinRatio >= 0.45f)
                                score += 75f;
                        }
                        else if (bossCtx.NihilPhase == PassiveAbility_505500.Phase.HATRED)
                        {
                            // Magical Girl of Love (505611) using Arcana Slave! (9905615) immediately advances HATRED -> DESPAIR (-50 HP).
                            if (cardXmlId == 9905615 && UnitHasPassive<PassiveAbility_505611>(ally))
                                score += cost <= 0 ? 450f : 320f;
                        }
                        else if (bossCtx.NihilPhase == PassiveAbility_505500.Phase.DESPAIR)
                        {
                            // Lose/draw every die on Nihil's 3 pages (9905521, 9905522, 9905523) to lock them out via ForbidDraw.
                            if (enemy == bossCtx.NihilUnit && (enemyCardId == 9905521 || enemyCardId == 9905522 || enemyCardId == 9905523))
                            {
                                if (effectiveIsClash)
                                    score += allyMatchesPhase ? 120f : 45f;
                            }
                        }
                        else if (bossCtx.NihilPhase == PassiveAbility_505500.Phase.WRATH)
                        {
                            // WRATH is the ONLY phase where Nihil can be Staggered (isInvincibleBp == false).
                            if (enemy == bossCtx.NihilUnit && !alreadyDoomed)
                                score += enemy.IsBreakLifeZero() ? 120f : 55f;
                        }
                    }

                    if (enemyCardId == 9905501 && effectiveIsClash && effectiveWinRatio >= 0.45f)
                        score += 95f;
                }

                if (bossCtx.IsPhilipEnsembleFight && !alreadyDoomed)
                {
                    if (enemyUnitId == 1301021)
                        score += 45f; // Clear Crying Children adds.
                    else if (enemyUnitId == 1301011 && (enemy.IsBreakLifeZero() || enemy.hp <= 150f))
                        score += 90f + avgHpDmg * 2.5f;
                }

                if (bossCtx.IsTanyaEnsembleFight && (enemyCardId == 703601 || enemyCardId == 703602 || enemyCardId == 703603) && effectiveIsClash)
                {
                    score += effectiveWinRatio >= 0.50f ? 55f : -35f;
                }

                if (bossCtx.IsArgaliaFight && effectiveIsClash && threat != null)
                {
                    var vib = ally.bufListDetail?.GetActivatedBuf(KeywordBuf.Vibrate);
                    bool resonanceRisk = (vib != null && Math.Abs(threat.Speed - vib.stack) <= 1)
                        || (vib != null && vib.stack >= 4 && GetCustomBufStack<BattleUnitBuf_argaliaResonanceControl>(enemy) > 0);
                    if (resonanceRisk)
                        score += effectiveWinRatio >= 0.55f ? 40f : -45f;
                }

                if (bossCtx.IsScarecrowFight)
                {
                    if (cardXmlId == 901902 || cardXmlId == 9907125)
                    {
                        bool isHarvestBig = enemyCardId == 9907115 || enemyCardId == 901901;
                        bool isWisdomClash = enemyCardId == 9907124 || enemyCardId == 9907123;
                        if (!effectiveIsClash || (!isHarvestBig && !isWisdomClash))
                            return HardVetoScore;
                        // Save Wisdom for Harvest (9907115/901901); never let 5 allies burn Wisdom on one slot in R1.
                        bool slotAlreadyIntercepted = intercepted != null && intercepted.ContainsKey(enemyIdx + ":" + enemySlot);
                        if (slotAlreadyIntercepted)
                            return HardVetoScore;
                        if (isHarvestBig)
                            return 360f;
                        if (allyWisdomCount < 2)
                            return HardVetoScore;
                        return 220f;
                    }
                    if (enemyUnitId == 9070511 && !alreadyDoomed)
                        score += 140f + avgHpDmg * 3f; // Focus-fire Harvest directly instead of grinding Scarecrow adds.
                    if (effectiveIsClash && (enemyCardId == 901904 || enemyCardId == 901905 || enemyCardId == 9907124 || enemyCardId == 9907123)
                        && allyWisdomCount == 0 && effectiveWinRatio >= 0.60f)
                    {
                        score += 55f;
                    }
                }

                if (bossCtx.IsHodRealization)
                {
                    if (cardXmlId == 9903451 || cardXmlId == 9903452 || cardXmlId == 902451 || cardXmlId == 902452)
                    {
                        score += (allyGiftCount >= 2 || allyHasGiftHeartBuf) ? 110f : 65f;
                    }
                    if (enemyUnitId == 9030542 && enemyCardId == 9903423 && (effectiveIsClash || !alreadyDoomed))
                    {
                        score += 55f;
                    }
                    if (UnitHasPassive<PassiveAbility_305511>(enemy) && enemyCardId == 9903514 && (!effectiveIsClash || effectiveWinRatio < 0.60f))
                    {
                        score -= 95f;
                    }
                    if (IncomingMassHasCard(incomingMassList, 9903516))
                    {
                        score += 24f;
                    }
                    if ((UnitHasPassive<PassiveAbility_305526>(enemy) || enemyUnitId == 9030557) && !alreadyDoomed)
                    {
                        score += 55f;
                    }
                    if ((UnitHasPassive<PassiveAbility_305524>(enemy) || enemyUnitId == 9030555) && !alreadyDoomed)
                    {
                        score += 25f;
                    }
                }

                if (bossCtx.IsWoodsmanFight)
                {
                    int remLight = Math.Max(0, simLight - cost);
                    if (remLight == 0)
                        score += 28f;
                    else if (remainingOpenDice <= 1)
                        score -= 14f * remLight;

                    bool isWoodsman = UnitHasPassive<PassiveAbility_702011>(enemy) || UnitHasPassive<PassiveAbility_702012>(enemy);
                    if (isWoodsman)
                    {
                        int warmStacks = GetCustomBufStack<BattleUnitBuf_Lumberjack_WarmHeart>(enemy)
                            + GetCustomBufStack<BattleUnitBuf_Lumberjack_WarmHeart_Final>(enemy);
                        if (warmStacks == 0 && !invHp && !alreadyDoomed)
                            score += 35f;
                    }
                    else
                    {
                        if (!invHp && avgHpDmg >= estRemainingHp && estRemainingHp > 0f)
                            score += 35f;
                        else if (!invHp && estRemainingHp <= 45f)
                            score -= 50f;
                    }
                }

                if (bossCtx.IsBigBadWolfFight)
                {
                    if (effectiveIsClash && enemyCardId == 902303)
                        score += effectiveWinRatio >= 0.55f ? 75f : -40f;
                    if (IncomingMassHasCard(incomingMassList, 902315))
                        score += 28f;
                    if (bossCtx.BigBadWolfHasEaten && (UnitHasPassive<PassiveAbility_602011>(enemy) || UnitHasPassive<PassiveAbility_602021>(enemy)) && !invHp)
                        score += 45f + avgHpDmg * 0.5f;
                }

                if (bossCtx.IsYanFight)
                {
                    if (effectiveIsClash && (enemyCardId == 611031 || enemyCardId == 611033 || enemyCardId == 611034 || enemyCardId == 611036))
                        score += effectiveWinRatio >= 0.55f ? 45f : -15f;
                    bool isHand = UnitHasPassive<PassiveAbility_150039>(enemy) || UnitHasPassive<PassiveAbility_150139>(enemy);
                    if (isHand)
                    {
                        if (enemy.hp <= 30f || enemy.IsBreakLifeZero())
                            score -= 80f; // Immortal hands auto-stun at <= 30 HP; don't waste actions on them.
                        else if (!alreadyDoomed && enemy.hp > 45f)
                            score += 22f;
                    }
                    else if (UnitHasPassive<PassiveAbility_150051>(enemy) && !alreadyDoomed)
                    {
                        score += 65f + avgHpDmg * 2.0f;
                    }
                }

                // Pluto (Hokma Ensemble): all 5 Unfair Contracts verified from decomp
                if (bossCtx.IsPlutoFight)
                {
                    var allyBufs = ally.bufListDetail?.GetActivatedBufList();
                    if (allyBufs != null)
                    {
                        for (int bi = 0; bi < allyBufs.Count; bi++)
                        {
                            var b = allyBufs[bi];
                            if (b is BattleUnitBuf_Pluto_Contracted_1 && cost == b.stack)
                                score -= 250f; // Liberty: playing forbidden cost deals 25% MaxHp
                            else if (b is BattleUnitBuf_Pluto_Contracted_2 && cost == b.stack)
                                score += 38f;  // Amplification: +3 Power on matching cost
                            else if (b is BattleUnitBuf_Pluto_Contracted_3)
                                score += effectiveIsClash ? 30f : (!isMass ? -85f : 0f); // Swiftness: penalize one-sided
                            else if (b is BattleUnitBuf_Pluto_Contracted_4 && (spec == null || spec.Ranged != CardRange.Instance) && CountAttackDice(dice) > 1)
                                score -= 260f; // Might: >1 Attack die causes instant round-end Stagger
                            else if (b is BattleUnitBuf_Pluto_Contracted_5)
                            {
                                int remLight = Math.Max(0, simLight - cost);
                                score += remLight == 0 ? 55f : -18f * remLight; // Light: 10% MaxHp * remaining Light
                            }
                        }
                    }
                    if (enemyUnitId == 1309021 && !alreadyDoomed)
                        score += 48f; // Shadow clones / barrier links before Pluto
                    else if (HasCustomBuf<BattleUnitBuf_Pluto_Barrier>(enemy) && !alreadyDoomed)
                        score += 32f;
                }

                if (bossCtx.IsEileenFight && !alreadyDoomed)
                {
                    // Focus Gear Worshippers while Eileen is shielded, then burst Eileen.
                    bool isEileen = UnitHasPassive<PassiveAbility_1302013>(enemy);
                    if (!isEileen)
                        score += 35f;
                    else if (enemy.IsBreakLifeZero())
                        score += 65f;
                }

                if (bossCtx.IsGretaFight)
                {
                    if (enemyUnitId == 1303021 && !enemy.IsBreakLifeZero())
                    {
                        score += 220f + avgBpDmg * 9f; // Fresh Meat sacks take 0 HP dmg from players and MUST stagger (BP=40) to save librarian.
                    }
                    else if (enemyUnitId == 1303011 && !alreadyDoomed)
                    {
                        if (effectiveIsClash && (enemyCardId == 703319 || enemyCardId == 703310) && effectiveWinRatio >= 0.45f)
                            score += 220f;
                        else
                        {
                            score += avgBpDmg * 3f; // Staggering Greta deals 100 HP damage (PassiveAbility_1303011).
                            if (enemy.breakDetail != null && enemy.breakDetail.breakGauge <= 120)
                                score += 95f + avgBpDmg * 4f;
                            if (GetStack(enemy, KeywordBuf.Resistance) > 0 && (HasBleedOrBurnSignal(card) || CountAttackDice(dice) >= 2))
                                score += 45f; // Strip Resistance quickly so Bleed amplifies damage.
                        }
                    }
                }

                if (bossCtx.IsBremenFight && !alreadyDoomed)
                {
                    if (enemyUnitId == 1304011)
                    {
                        if (enemy.IsBreakLifeZero())
                            score += 260f + avgHpDmg * 4f;
                        else if (enemy.breakDetail != null && enemy.breakDetail.breakGauge <= 25 && (!effectiveIsClash || effectiveWinRatio >= 0.40f))
                            score += 240f + avgBpDmg * 5f; // Pop head stagger immediately (PassiveAbility_1304012).
                        else
                        {
                            score += 35f + avgBpDmg * 2f;
                            if (effectiveIsClash && (enemyCardId == 703414 || enemyCardId == 703411 || enemyCardId == 703413) && effectiveWinRatio >= 0.45f)
                                score += 95f;
                        }
                    }
                    else if (enemy.hp <= 115f)
                    {
                        score += (enemy.hp <= 60f ? 150f : 95f) + avgHpDmg * 2f; // Clear fragile Puppets/Worshippers quickly.
                    }
                }

                if (bossCtx.IsJaeheonFight && !alreadyDoomed)
                {
                    bool puppetImmortal = GetStack(enemy, KeywordBuf.JaeheonPuppetThread) > 0 && enemy.hp <= 25f;
                    BattleUnitModel jaeheonUnit = null;
                    if (enemies != null)
                    {
                        for (int ji = 0; ji < enemies.Count; ji++)
                        {
                            if ((enemies[ji]?.UnitData?.unitData?.EnemyUnitId?.id ?? 0) == 1307011 && !enemies[ji].IsKnockout())
                            {
                                jaeheonUnit = enemies[ji];
                                break;
                            }
                        }
                    }
                    bool finishJaeheon = jaeheonUnit != null && jaeheonUnit.hp <= 150f;
                    if (puppetImmortal && !effectiveIsClash)
                        score -= 140f;
                    else if (enemyUnitId == 1307051)
                    {
                        if (effectiveIsClash && effectiveWinRatio <= 0.05f && finishJaeheon)
                            score -= 90f;
                        else if (!puppetImmortal && !finishJaeheon)
                            score += 45f;
                    }
                    else if (enemyUnitId == 1307011)
                        score += finishJaeheon ? (160f + avgHpDmg * 3f) : 90f;
                }

                if (bossCtx.IsElenaFight)
                {
                    if (enemyUnitId == 1308021 && !alreadyDoomed)
                        score += 175f + avgBpDmg * 2.5f + ((enemy.breakDetail != null && enemy.breakDetail.breakGauge <= 120) ? 90f : 0f); // Vermilion Cross focus drops Circulation (703803)
                    if (effectiveIsClash && (enemyCardId == 703803 || enemyCardId == 703804 || enemyCardId == 703805))
                        score += effectiveWinRatio >= 0.35f ? 140f : 40f; // Redirect/clash Circulation, Inject & Bloodspreading
                }

                if (bossCtx.IsKeterRealization)
                {
                    if (isEgo && card.XmlData != null && card.XmlData.IsPersonal())
                        score += 95f; // Advance PassiveAbility_1005015 Angela E.G.O. counter
                }

                if (bossCtx.IsKeterHeartFight && !alreadyDoomed)
                {
                    int aliveLungs = 0;
                    float bestLungRem = float.MaxValue;
                    BattleUnitModel bestLung = null;
                    if (enemies != null)
                    {
                        for (int li = 0; li < enemies.Count; li++)
                        {
                            var le = enemies[li];
                            if (le == null || le.IsKnockout() || (le.UnitData?.unitData?.EnemyUnitId?.id ?? 0) != 9100522)
                                continue;
                            aliveLungs++;
                            if (le.IsBreakLifeZero()) continue;
                            float lq = (queuedDmg != null && queuedDmg.TryGetValue(li, out float lqv)) ? lqv : 0f;
                            float lrem = le.hp - lq;
                            if (lrem > 0f && lrem < bestLungRem)
                            {
                                bestLungRem = lrem;
                                bestLung = le;
                            }
                        }
                    }
                    if (isMass && aliveLungs >= 3)
                        score += 120f; // Soften all 4 Lungs evenly instead of leaving 2 alive with FerventBeats.
                    if (enemyUnitId == 9100522 && !enemy.IsBreakLifeZero())
                    {
                        bool isBestLung = enemy == bestLung;
                        // PassiveAbility_1005221 gives surviving Lungs FerventBeats (+4 Str/End/Prot) when aliveLungs <= 2.
                        float lungUrgency = aliveLungs <= 2 ? 220f : 140f;
                        score += (isBestLung ? lungUrgency : (aliveLungs <= 2 ? 120f : 40f)) + avgHpDmg * 2f;
                    }
                    else if (enemyUnitId == 9100521 && effectiveIsClash && (enemyCardId == 9910204 || enemyCardId == 9910203))
                    {
                        score += 110f + effectiveWinRatio * 90f;
                    }
                }

                if (bossCtx.IsKeterPinocchioFight)
                {
                    if (cardXmlId == 9910301 || cardXmlId == 9910303)
                        score += 180f; // Lie Detection / Removing Error
                }

                if (bossCtx.IsKeterSilentGirlFight)
                {
                    if (cardXmlId == 9910505)
                    {
                        if (cost <= 0)
                            return 450f; // Dispose Guilt only once cost-reduced to 0 by killing adds
                        return HardVetoScore;
                    }
                    if (UnitHasPassive<PassiveAbility_1005511>(enemy))
                        return HardVetoScore;
                    if (effectiveIsClash && threat?.TargetAlly != null
                        && threat.TargetAlly.UnitData?.unitData != null
                        && threat.TargetAlly.UnitData.unitData.isSephirah
                        && threat.TargetAlly.hp < threat.TargetAlly.MaxHp * 0.7f)
                    {
                        score += 120f; // Protect Angela from getting burst down in R7.
                    }
                    if ((enemyUnitId == 9100554 || enemyUnitId == 9100555) && !alreadyDoomed)
                    {
                        float bestAddRem = float.MaxValue;
                        BattleUnitModel bestAdd = null;
                        if (enemies != null)
                        {
                            for (int si = 0; si < enemies.Count; si++)
                            {
                                var se = enemies[si];
                                int seid = se?.UnitData?.unitData?.EnemyUnitId?.id ?? 0;
                                if (se != null && !se.IsKnockout() && (seid == 9100554 || seid == 9100555))
                                {
                                    float sq = (queuedDmg != null && queuedDmg.TryGetValue(si, out float sqv)) ? sqv : 0f;
                                    float srem = se.hp - sq;
                                    if (srem > 0f && srem < bestAddRem)
                                    {
                                        bestAddRem = srem;
                                        bestAdd = se;
                                    }
                                }
                            }
                        }
                        bool isBestAdd = enemy == bestAdd;
                        score += (isBestAdd ? 160f : 40f) + (estRemainingHp <= 45f ? 140f : 0f) + avgHpDmg * 2f;
                    }
                }

                if (bossCtx.IsBlackSilenceFight && !alreadyDoomed)
                {
                    if (effectiveIsClash && (enemyCardId == 705201 || enemyCardId == 705211))
                        score += 260f + effectiveWinRatio * 120f; // Redirect Dark/Ashen Bond to gain BlackEnergy/WhiteEnergy.
                    if (effectiveIsClash && effectiveWinRatio >= 0.40f
                        && ((enemyUnitId == 60007 && HasCustomBuf<BattleUnitBuf_BlackEnergy>(ally))
                            || (enemyUnitId == 60107 && HasCustomBuf<BattleUnitBuf_WhiteEnergy>(ally))))
                        score += 180f + effectiveWinRatio * 90f; // Winning clashes breaks SpiritLink stacks.
                    if (enemyUnitId == 60107)
                        score += 50f; // Angelica duo focus in Phase 3
                }

                if (bossCtx.IsDistortedEnsembleFight && !alreadyDoomed)
                {
                    if (enemyUnitId == 1402011)
                        score += 140f; // Distorted Wave 1 focus: Eileen -> Bremen -> Philip -> Greta.
                    else if (enemyUnitId == 1404011)
                        score += 95f;
                    else if (enemyUnitId == 1401011)
                        score += 65f;
                    else if (enemyUnitId == 1403011)
                        score += 30f;
                    else if (enemyUnitId == 1405041 || enemyUnitId == 1405021 || enemyUnitId == 1405031)
                        score += 35f; // Oswald adds before lethal wipe
                }
            }

            bool skipDamageFocus = redHuntActive && (enemy == redUnit || (enemy == wolfUnit && (estRemainingHp <= 35f || estRemainingHp - avgHpDmg <= 22f)));
            if (!skipDamageFocus && !invHp && !alreadyDoomed && (enemy.IsBreakLifeZero() || enemy.turnState == BattleUnitTurnState.BREAK))
                score += 18f + avgHpDmg * 0.6f;
            if (!skipDamageFocus && !invHp && !alreadyDoomed && avgHpDmg >= estRemainingHp && estRemainingHp > 0f)
                score += 30f;

            // E.G.O. bonus when clashing heavy threats or bursting staggered enemies
            if (isEgo && !isMass)
            {
                score += 10f;
                if ((effectiveIsClash && threat != null && threat.RawThreat >= 14f) || enemy.IsBreakLifeZero())
                    score += 18f;
            }

            // Charge & Smoke stack guardrails
            score += GetResourcePenalty(ally, card);

            // Economy & multi-die Light discipline
            float avgRoll = GetAverageOffensiveRoll(ally, dice);
            if (myDiceCount == 0)
                score += (effectiveIsClash || hasIncomingMass) ? -40f : 6f;
            else if (myActiveDiceCount == 0 && (effectiveIsClash || hasIncomingMass))
                score -= 35f;

            bool lethalOrStagger = (!invHp && !alreadyDoomed && avgHpDmg >= estRemainingHp && estRemainingHp > 0f)
                || (!invBp && enemy.breakDetail != null && enemy.breakDetail.breakGauge > 0 && avgBpDmg >= enemy.breakDetail.breakGauge);

            if (IsAllLightCostCard(card, cardXmlId))
            {
                if (remainingOpenDice > 1 && hasCheaperCard && !hasIncomingMass && !lethalOrStagger)
                    return HardVetoScore;
                if (hasCheaperCard && !effectiveIsClash && !hasIncomingMass && !lethalOrStagger)
                    return HardVetoScore;
                if (!invHp && estRemainingHp > 0f && estRemainingHp <= 25f && !effectiveIsClash)
                    return HardVetoScore;
                if (effectiveIsClash && threat != null && threat.RawThreat < 14f && !lethalOrStagger)
                    score -= 45f;
            }

            if (holdLastMassAnswer && !lethalOrStagger && GetCardDiceSum(ally, dice) >= 13f)
                score -= 16f;

            if (!hasIncomingMass)
            {
                if (handCount <= 2 && HasDrawSignal(card))
                    score += 14f;
                if (simLight <= 2 && cost <= 1 && HasLightSignal(card))
                    score += 12f;
            }

            if (cost == 0)
            {
                if (!effectiveIsClash && !hasIncomingMass && (simLight <= 2 || handCount <= 3))
                    score += 8f;
                else if (effectiveIsClash && avgRoll < 4.5f && threat != null && threat.RawThreat > 6f)
                    score -= 10f;
            }
            else
            {
                if (!effectiveIsClash && avgHpDmg > Math.Max(1f, estRemainingHp) + 10f && cost >= 2)
                    score -= 4f;
                if (remainingOpenDice > 1 && simLight <= 3 && cost >= 3 && hasCheaperCard
                    && !hasIncomingMass && !lethalOrStagger)
                {
                    score -= cost >= simLight
                        ? (effectiveIsClash ? 28f : 32f)
                        : (effectiveIsClash ? 18f : 22f);
                }
                if (cost >= 3 && !effectiveIsClash && !isMass && alreadyDoomed)
                    score -= 22f + cost * 3f;
                else if (cost >= 4 && !effectiveIsClash && !isMass && estRemainingHp > 0f && estRemainingHp <= 25f && avgHpDmg > estRemainingHp * 1.8f)
                    score -= 16f + (cost - 3) * 4f;
                else if (cost >= 4 && !effectiveIsClash && simLight <= 4 && avgHpDmg < estRemainingHp)
                    score -= 12f;
                if (simLight <= 1)
                    score -= cost * 2f;
            }

            var cardScript = card.XmlData != null ? card.XmlData.Script : null;
            if (!string.IsNullOrEmpty(cardScript) && cardScript.Equals("gyeongmiRemake", StringComparison.OrdinalIgnoreCase))
                score -= 14f;
            if (IsSelfImmobilizeCard(card) && !ally.IsImmune(KeywordBuf.Stun))
            {
                bool endsFight = enemies != null && enemies.Count <= 1
                    && !invHp && !alreadyDoomed && avgHpDmg >= estRemainingHp && estRemainingHp > 0f;
                if (!endsFight)
                    score -= 36f;
            }

            if (exhaust && !isEgo && !myRanged)
                score -= 2.5f;

            if (spec != null && spec.affection == CardAffection.Team)
                score += 3f;

            expectedHpDmg = invHp ? 0f : avgHpDmg;
            return score;
        }

        private static bool IsAllLightCostCard(BattleDiceCardModel card, int cardXmlId)
        {
            if (cardXmlId == 611005)
                return true;
            var script = card?.XmlData?.Script;
            return !string.IsNullOrEmpty(script)
                && script.Equals("yanSword", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSelfImmobilizeCard(BattleDiceCardModel card)
        {
            if (card == null) return false;
            var idObj = card.GetID();
            if (idObj != null && idObj.id == 506004)
                return true;
            var script = card.XmlData != null ? card.XmlData.Script : null;
            if (string.IsNullOrEmpty(script)) return false;
            return script.Equals("warpOvercharge", StringComparison.OrdinalIgnoreCase)
                || script.Equals("selfstunwithabil", StringComparison.OrdinalIgnoreCase)
                || script.Equals("ozma_forgotten", StringComparison.OrdinalIgnoreCase);
        }

        private static float GetResourcePenalty(BattleUnitModel ally, BattleDiceCardModel card)
        {
            var script = card.XmlData != null ? card.XmlData.Script : null;
            if (string.IsNullOrEmpty(script))
                return 0f;
            string s = script.ToLowerInvariant();
            if (s.Contains("ripspace"))
            {
                int charge = GetStack(ally, KeywordBuf.WarpCharge);
                return charge >= 10 ? 8f : -40f;
            }
            if (s.Contains("charge") && (s.Contains("use") || s.Contains("spend") || s.Contains("leap") || s.Contains("energyconversion")))
            {
                int charge = GetStack(ally, KeywordBuf.WarpCharge);
                return charge >= 3 ? 4f : -20f;
            }
            if (s.Contains("smoke") && (s.Contains("use") || s.Contains("spend") || s.Contains("vapor") || s.Contains("loss")))
            {
                int smoke = GetStack(ally, KeywordBuf.Smoke);
                return smoke >= 3 ? 4f : -18f;
            }
            return 0f;
        }

        private static float GetCardDiceSum(BattleUnitModel ally, List<DiceBehaviour> dice)
        {
            if (dice == null || dice.Count == 0) return 0f;
            float sum = 0f;
            for (int i = 0; i < dice.Count; i++)
            {
                if (dice[i].Type == BehaviourType.Standby) continue;
                sum += Math.Max(0f, (dice[i].Min + dice[i].Dice) * 0.5f + GetDiePowerMod(ally, dice[i]));
            }
            return sum;
        }

        private static float EvaluateMassDefense(BattleUnitModel ally, List<DiceBehaviour> myDice, EnemyThreat mass)
        {
            if (myDice == null || myDice.Count == 0)
                return -20f;
            if (mass.IsMassSummation)
            {
                float mySum = GetCardDiceSum(ally, myDice);
                float foeSum = GetCardDiceSum(mass.Enemy, mass.Dice);
                if (mySum >= foeSum)
                    return 48f + Math.Min(20f, (mySum - foeSum) * 2.0f);
                float ratio = Math.Max(0f, Math.Min(1f, mySum / Math.Max(1f, foeSum)));
                return -45f + ratio * 45f;
            }
            var activeMy = new List<DiceBehaviour>(myDice.Count);
            for (int i = 0; i < myDice.Count; i++)
            {
                if (myDice[i].Type != BehaviourType.Standby) activeMy.Add(myDice[i]);
            }
            if (activeMy.Count == 0)
                return -20f;
            var activeFoe = new List<DiceBehaviour>(mass.Dice.Count);
            for (int i = 0; i < mass.Dice.Count; i++)
            {
                if (mass.Dice[i].Type != BehaviourType.Standby) activeFoe.Add(mass.Dice[i]);
            }
            float total = 0f;
            int n = Math.Min(activeMy.Count, activeFoe.Count);
            for (int i = 0; i < n; i++)
            {
                float m = (activeMy[i].Min + activeMy[i].Dice) * 0.5f + GetDiePowerMod(ally, activeMy[i]);
                float f = (activeFoe[i].Min + activeFoe[i].Dice) * 0.5f + GetDiePowerMod(mass.Enemy, activeFoe[i]);
                float diff = m - f;
                total += diff >= 0f
                    ? 14f + Math.Min(6f, diff * 1.5f)
                    : -10f + Math.Max(-10f, diff * 1.2f);
            }
            for (int i = activeMy.Count; i < activeFoe.Count; i++)
            {
                float f = (activeFoe[i].Min + activeFoe[i].Dice) * 0.5f + GetDiePowerMod(mass.Enemy, activeFoe[i]);
                total -= Math.Max(10f, f * 1.1f);
            }
            return total;
        }

        private static float EvaluatePlayerStandbyValue(
            BattleUnitModel ally,
            List<DiceBehaviour> dice,
            List<EnemyThreat> threats,
            Dictionary<string, InterceptInfo> intercepted)
        {
            if (dice == null) return 0f;
            int incomingAtMe = 0;
            int uninterceptedAtMe = 0;
            if (threats != null)
            {
                for (int ti = 0; ti < threats.Count; ti++)
                {
                    var thr = threats[ti];
                    if (thr == null || thr.IsMassAttack || thr.TargetAlly != ally) continue;
                    incomingAtMe++;
                    string key = thr.EnemyIndex + ":" + thr.Slot;
                    if (intercepted == null || !intercepted.ContainsKey(key))
                        uninterceptedAtMe++;
                }
            }
            float val = 0f;
            for (int i = 0; i < dice.Count; i++)
            {
                var d = dice[i];
                if (d.Type != BehaviourType.Standby) continue;
                float avg = Math.Max(0f, (d.Min + d.Dice) * 0.5f + GetDiePowerMod(ally, d));
                val += uninterceptedAtMe > 0
                    ? (avg * 0.95f + 4f)
                    : (incomingAtMe > 0 ? (avg * 0.55f + 2f) : (avg * 0.25f));
            }
            return Math.Min(28f, val);
        }

        private static bool HasScriptToken(BattleDiceCardModel card, params string[] tokens)
        {
            if (card == null) return false;
            string cs = card.XmlData?.Script;
            if (!string.IsNullOrEmpty(cs))
            {
                for (int i = 0; i < tokens.Length; i++)
                {
                    if (cs.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                        return true;
                }
            }
            var dice = card.GetBehaviourList();
            if (dice != null)
            {
                for (int d = 0; d < dice.Count; d++)
                {
                    string ds = dice[d].Script;
                    if (string.IsNullOrEmpty(ds)) continue;
                    for (int i = 0; i < tokens.Length; i++)
                    {
                        if (ds.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                            return true;
                    }
                }
            }
            return false;
        }

        private static bool HasDrawSignal(BattleDiceCardModel card)
        {
            return HasScriptToken(card, "draw", "multislash", "prescript", "will", "unlock");
        }

        private static bool HasLightSignal(BattleDiceCardModel card)
        {
            return HasScriptToken(card, "energy", "light", "unlock", "multislash", "prescript", "extract");
        }

        private static bool HasBleedOrBurnSignal(BattleDiceCardModel card)
        {
            return HasScriptToken(card, "bleed", "burn");
        }

        private static int CountActiveDice(List<DiceBehaviour> dice)
        {
            if (dice == null) return 0;
            int cnt = 0;
            for (int i = 0; i < dice.Count; i++)
            {
                if (dice[i].Type != BehaviourType.Standby) cnt++;
            }
            return cnt;
        }

        private static string GetRequiredNihilSkin(PassiveAbility_505500.Phase phase)
        {
            switch (phase)
            {
                case PassiveAbility_505500.Phase.GREED: return "Nihil_GreedLibrarian";
                case PassiveAbility_505500.Phase.HATRED: return "Nihil_HatredLibrarian";
                case PassiveAbility_505500.Phase.DESPAIR: return "Nihil_DespairLibrarian";
                case PassiveAbility_505500.Phase.WRATH: return "Nihil_WrathLibrarian";
                default: return string.Empty;
            }
        }

        private static bool IsAllyMatchingNihilPhase(BattleUnitModel ally, PassiveAbility_505500.Phase phase)
        {
            if (ally == null) return false;
            switch (phase)
            {
                case PassiveAbility_505500.Phase.GREED: return UnitHasPassive<PassiveAbility_505631>(ally);
                case PassiveAbility_505500.Phase.HATRED: return UnitHasPassive<PassiveAbility_505611>(ally);
                case PassiveAbility_505500.Phase.DESPAIR: return UnitHasPassive<PassiveAbility_505621>(ally);
                case PassiveAbility_505500.Phase.WRATH: return UnitHasPassive<PassiveAbility_505641>(ally);
                default: return false;
            }
        }

        private static bool HasDefenseDieAtLeast(List<DiceBehaviour> dice, int minAvg)
        {
            if (dice == null) return false;
            for (int i = 0; i < dice.Count; i++)
            {
                var d = dice[i];
                if (d.Type == BehaviourType.Def && (d.Min + d.Dice) * 0.5f >= minAvg)
                    return true;
            }
            return false;
        }

        private static int CountAttackDice(List<DiceBehaviour> dice)
        {
            if (dice == null) return 0;
            int cnt = 0;
            for (int i = 0; i < dice.Count; i++)
            {
                if (dice[i].Type == BehaviourType.Atk) cnt++;
            }
            return cnt;
        }

        private static bool IncomingMassHasCard(List<EnemyThreat> list, int cardId)
        {
            if (list == null) return false;
            for (int i = 0; i < list.Count; i++)
            {
                int id = list[i].CardData?.card?.GetID()?.id ?? 0;
                if (id == cardId) return true;
            }
            return false;
        }

        private static void AddCardXmlStandbyDice(int cardId, List<DiceBehaviour> outList)
        {
            if (cardId <= 0 || ItemXmlDataList.instance == null) return;
            var xml = ItemXmlDataList.instance.GetCardItem(cardId, false);
            var list = xml?.DiceBehaviourList;
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
                outList.Add(list[i]);
        }

        private static List<DiceBehaviour> CollectPredictedEnemyCounters(BattleUnitModel enemy)
        {
            var enemyCounters = new List<DiceBehaviour>();
            var keepQueue = enemy.cardSlotDetail?.keepCard?.cardBehaviorQueue;
            if (keepQueue != null)
            {
                foreach (var b in keepQueue)
                {
                    if (b?.behaviourInCard != null)
                        enemyCounters.Add(b.behaviourInCard);
                }
            }
            var ary = enemy.cardSlotDetail?.cardAry;
            if (ary != null)
            {
                for (int s = 0; s < ary.Count; s++)
                {
                    var pcd = ary[s];
                    if (pcd == null || pcd.card == null) continue;
                    var fDice = pcd.GetDiceBehaviourXmlList();
                    if (fDice == null) continue;
                    for (int di = 0; di < fDice.Count; di++)
                    {
                        if (fDice[di].Type == BehaviourType.Standby)
                            enemyCounters.Add(fDice[di]);
                    }
                }
            }
            var plist = enemy.passiveDetail?.PassiveList;
            if (plist != null)
            {
                for (int pi = 0; pi < plist.Count; pi++)
                {
                    var p = plist[pi];
                    if (p is PassiveAbility_250222)
                        AddCardXmlStandbyDice(607101, enemyCounters);
                    else if (p is PassiveAbility_170002)
                        AddCardXmlStandbyDice(705001, enemyCounters);
                    else if (p is PassiveAbility_240101)
                        AddCardXmlStandbyDice(1100000, enemyCounters);
                    else if (p is PassiveAbility_240025)
                        AddCardXmlStandbyDice(1110000, enemyCounters);
                    else if (p is PassiveAbility_1302012 p13 && _fiCounterEvasionId != null)
                    {
                        if (_fiCounterEvasionId.GetValue(p13) is int cid && cid > 0)
                            AddCardXmlStandbyDice(cid, enemyCounters);
                    }
                }
            }
            return enemyCounters;
        }

        private static float EstimateEnemyCounterRisk(BattleUnitModel ally, List<DiceBehaviour> myDice, BattleUnitModel enemy, bool isRedMistEgoActive)
        {
            if (enemy == null || myDice == null || enemy.IsBreakLifeZero() || enemy.turnState == BattleUnitTurnState.BREAK)
                return 0f;

            var myAtk = new List<DiceBehaviour>();
            for (int i = 0; i < myDice.Count && myAtk.Count < 3; i++)
            {
                if (myDice[i].Type == BehaviourType.Atk)
                    myAtk.Add(myDice[i]);
            }
            if (myAtk.Count == 0)
                return 0f;

            var enemyCounters = CollectPredictedEnemyCounters(enemy);
            if (enemyCounters.Count == 0)
                return 0f;

            float penalty = 0f;
            float dmgRateAlly = ally.GetDamageRate();
            float recycleScale = Math.Min(3, myAtk.Count) * 0.75f;
            for (int ci = 0; ci < enemyCounters.Count; ci++)
            {
                var fd = enemyCounters[ci];
                int fMod = (int)Math.Round(GetDiePowerMod(enemy, fd));
                float fAvg = Math.Max(1f, (fd.Min + fd.Dice) * 0.5f + fMod);
                float winSum = 0f;
                for (int ai = 0; ai < myAtk.Count; ai++)
                {
                    var ad = myAtk[ai];
                    int aMod = (int)Math.Round(GetAttackPowerMod(ally, ad.Detail));
                    ComputeRollOdds(ad.Min + aMod, ad.Dice + aMod, fd.Min + fMod, fd.Dice + fMod, out float wp, out _);
                    winSum += wp;
                }
                float avgWinProb = winSum / myAtk.Count;
                if (avgWinProb < 0.55f)
                {
                    if (fd.Detail == BehaviourDetail.Guard || fd.Detail == BehaviourDetail.Evasion)
                        penalty += (1f - avgWinProb) * (fAvg * 0.55f + 3f);
                    else
                        penalty += (1f - avgWinProb) * (fAvg * ResistMult(ally.GetResistHP(fd.Detail)) * dmgRateAlly * 0.85f + 4f) * recycleScale;
                }
            }
            if (isRedMistEgoActive || enemyCounters.Count >= 2 || HasCustomBuf<BattleUnitBuf_purpleDefense>(enemy))
                penalty *= enemyCounters.Count >= 2 ? 1.45f : 1.75f;
            return penalty;
        }

        private struct DamageEst
        {
            public float hpDmg;
            public float bpDmg;
        }

        private struct ClashEst
        {
            public float netValue;
            public float winRatio;
            public float allWinOrDrawProb;
            public float expectedHpDmg;
            public float expectedBpDmg;
        }

        private static void ComputeRollOdds(int mMin, int mMax, int fMin, int fMax, out float winProb, out float winOrDrawProb)
        {
            int aMin = Math.Max(1, mMin);
            int aMax = Math.Max(aMin, mMax);
            int bMin = Math.Max(1, fMin);
            int bMax = Math.Max(bMin, fMax);
            long total = (long)(aMax - aMin + 1) * (bMax - bMin + 1);
            long wins = 0;
            long draws = 0;
            long bLen = bMax - bMin + 1;
            for (int m = aMin; m <= aMax; m++)
            {
                if (m > bMax)
                {
                    wins += bLen;
                }
                else if (m >= bMin)
                {
                    wins += m - bMin;
                    draws += 1;
                }
            }
            winProb = (float)wins / total;
            winOrDrawProb = (float)(wins + draws) / total;
        }

        private static DamageEst EstimateUnopposedDamage(BattleUnitModel attacker, List<DiceBehaviour> dice, BattleUnitModel target)
        {
            var res = new DamageEst();
            if (dice == null) return res;
            float dmgRate = target.GetDamageRate();
            float brkRate = target.GetBreakDamageRate();
            for (int i = 0; i < dice.Count; i++)
            {
                var d = dice[i];
                if (d.Type != BehaviourType.Atk) continue;
                float avg = (d.Min + d.Dice) * 0.5f + GetAttackPowerMod(attacker, d.Detail);
                if (avg < 0f) avg = 0f;
                res.hpDmg += avg * ResistMult(target.GetResistHP(d.Detail)) * dmgRate;
                res.bpDmg += avg * ResistMult(target.GetResistBP(d.Detail)) * brkRate;
            }
            return res;
        }

        private static ClashEst EvaluateClash(
            BattleUnitModel ally,
            List<DiceBehaviour> myDice,
            bool myRanged,
            BattleUnitModel enemy,
            List<DiceBehaviour> foeDice,
            bool foeRanged,
            int mySpeed = 0,
            int foeSpeed = 0,
            int extraFoeMod = 0,
            bool nullifyPower = false)
        {
            var est = new ClashEst();
            int mCount = myDice != null ? myDice.Count : 0;
            int fCount = foeDice != null ? foeDice.Count : 0;
            if (mCount == 0 && fCount == 0)
            {
                est.winRatio = 0.5f;
                est.allWinOrDrawProb = 1f;
                return est;
            }

            int wins = 0;
            int totalClashes = 0;
            float sweepProb = 1f;
            bool hadEnemyAtk = false;
            float dmgRateEnemy = enemy.GetDamageRate();
            float brkRateEnemy = enemy.GetBreakDamageRate();
            float dmgRateAlly = ally.GetDamageRate();

            int mi = 0;
            int fi = 0;
            while (true)
            {
                while (mi < mCount && myDice[mi].Type == BehaviourType.Standby) mi++;
                while (fi < fCount && foeDice[fi].Type == BehaviourType.Standby) fi++;
                bool hasMy = mi < mCount;
                bool hasFoe = fi < fCount;
                if (!hasMy && !hasFoe) break;

                if (hasMy && hasFoe)
                {
                    var md = myDice[mi];
                    var fd = foeDice[fi];
                    int mMod = nullifyPower ? 0 : (int)Math.Round(GetDiePowerMod(ally, md, enemy, mySpeed, foeSpeed, 0, true));
                    int fMod = nullifyPower ? 0 : (int)Math.Round(GetDiePowerMod(enemy, fd, ally, foeSpeed, mySpeed, extraFoeMod, true));
                    float mAvg = Math.Max(1f, (md.Min + md.Dice) * 0.5f + mMod);
                    float fAvg = Math.Max(1f, (fd.Min + fd.Dice) * 0.5f + fMod);
                    ComputeRollOdds(md.Min + mMod, md.Dice + mMod, fd.Min + fMod, fd.Dice + fMod, out float winProb, out float winOrDrawProb);
                    if (fd.Type == BehaviourType.Atk)
                    {
                        hadEnemyAtk = true;
                        sweepProb *= winOrDrawProb;
                    }
                    totalClashes++;
                    if (mAvg >= fAvg) wins++;

                    // Melee Atk / Evade die winning a Ranged Atk die recycles to intercept the next Ranged die; Guard never recycles
                    if (!myRanged && foeRanged && fd.Type == BehaviourType.Atk && winProb >= 0.5f
                        && (md.Type == BehaviourType.Atk || (md.Type == BehaviourType.Def && md.Detail == BehaviourDetail.Evasion)))
                    {
                        float taken = fAvg * ResistMult(ally.GetResistHP(fd.Detail)) * dmgRateAlly;
                        est.netValue += md.Type == BehaviourType.Atk
                            ? (winProb * (taken * 0.85f + 3.5f) - (1f - winProb) * (taken * 0.55f + 3f))
                            : (winProb * (taken * 0.95f + 4f) - (1f - winProb) * (taken * 0.4f + 2f));
                        fi++;
                        continue;
                    }

                    if (md.Type == BehaviourType.Atk && fd.Type == BehaviourType.Atk)
                    {
                        float h = mAvg * ResistMult(enemy.GetResistHP(md.Detail)) * dmgRateEnemy;
                        float b = mAvg * ResistMult(enemy.GetResistBP(md.Detail)) * brkRateEnemy;
                        float taken = fAvg * ResistMult(ally.GetResistHP(fd.Detail)) * dmgRateAlly;
                        est.expectedHpDmg += winProb * h;
                        est.expectedBpDmg += winProb * b;
                        est.netValue += winProb * (h + b * 0.6f + taken * 0.45f + 4f) - (1f - winProb) * (taken * 0.55f + 3f);
                    }
                    else if (md.Type == BehaviourType.Atk && fd.Type == BehaviourType.Def)
                    {
                        if (fd.Detail == BehaviourDetail.Guard)
                        {
                            float chip = Math.Max(0f, mAvg - fAvg);
                            est.expectedHpDmg += winProb * chip * ResistMult(enemy.GetResistHP(md.Detail));
                            est.netValue += winProb * (chip + 2f) - (1f - winProb) * 3f;
                        }
                        else // Evasion
                        {
                            float h = mAvg * ResistMult(enemy.GetResistHP(md.Detail)) * dmgRateEnemy;
                            est.expectedHpDmg += winProb * h;
                            est.netValue += winProb * (h + 3f) - (1f - winProb) * 2.5f;
                        }
                    }
                    else if (md.Type == BehaviourType.Def && fd.Type == BehaviourType.Atk)
                    {
                        float mitigated = fAvg * ResistMult(ally.GetResistHP(fd.Detail)) * dmgRateAlly;
                        est.netValue += winProb * (mitigated * 0.95f + 4f) - (1f - winProb) * (mitigated * 0.4f + 2f);
                    }
                    mi++;
                    fi++;
                }
                else if (hasMy)
                {
                    var md = myDice[mi++];
                    if (md.Type == BehaviourType.Atk)
                    {
                        float mAvg = Math.Max(0f, (md.Min + md.Dice) * 0.5f + GetDiePowerMod(ally, md));
                        float h = mAvg * ResistMult(enemy.GetResistHP(md.Detail)) * dmgRateEnemy;
                        float b = mAvg * ResistMult(enemy.GetResistBP(md.Detail)) * brkRateEnemy;
                        est.expectedHpDmg += h;
                        est.expectedBpDmg += b;
                        est.netValue += h + b * 0.6f;
                    }
                }
                else
                {
                    var fd = foeDice[fi++];
                    if (fd.Type == BehaviourType.Atk)
                    {
                        hadEnemyAtk = true;
                        sweepProb = 0f;
                        float fAvg = Math.Max(0f, (fd.Min + fd.Dice) * 0.5f + GetDiePowerMod(enemy, fd));
                        float taken = fAvg * ResistMult(ally.GetResistHP(fd.Detail)) * dmgRateAlly;
                        est.netValue -= taken * 0.6f;
                    }
                }
            }

            est.winRatio = totalClashes > 0 ? (float)wins / totalClashes : 0.5f;
            est.allWinOrDrawProb = hadEnemyAtk ? sweepProb : 1f;
            return est;
        }

        private static float GetAverageOffensiveRoll(BattleUnitModel unit, List<DiceBehaviour> dice)
        {
            if (dice == null || dice.Count == 0) return 0f;
            float activeSum = 0f;
            int activeCount = 0;
            float allSum = 0f;
            for (int i = 0; i < dice.Count; i++)
            {
                float r = (dice[i].Min + dice[i].Dice) * 0.5f + GetDiePowerMod(unit, dice[i]);
                allSum += r;
                if (dice[i].Type != BehaviourType.Standby)
                {
                    activeSum += r;
                    activeCount++;
                }
            }
            return activeCount > 0 ? activeSum / activeCount : allSum / dice.Count;
        }

        private static bool CardNullifiesPower(BattleDiceCardModel card)
        {
            return HasScriptToken(card, "nullifyPower", "disablePower");
        }

        private static bool HasCustomBuf<T>(BattleUnitModel unit) where T : BattleUnitBuf
        {
            return GetCustomBufStack<T>(unit) > 0;
        }

        private static int GetCustomBufStack<T>(BattleUnitModel unit) where T : BattleUnitBuf
        {
            var list = unit?.bufListDetail?.GetActivatedBufList();
            if (list == null) return 0;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is T b && !b.IsDestroyed())
                    return Math.Max(1, b.stack);
            }
            return 0;
        }

        private static float GetUnitContextPowerMod(BattleUnitModel unit, BattleUnitModel opponent, int mySpeed, int foeSpeed, bool isClash = false)
        {
            if (unit == null || unit.IsNullifyPower())
                return 0f;
            float mod = 0f;
            var plist = unit.passiveDetail?.PassiveList;
            if (plist != null)
            {
                bool hasSpeedProwess = false;
                bool hasRedMistEgo = false;
                bool hasXiaoPower = false;
                for (int i = 0; i < plist.Count; i++)
                {
                    var p = plist[i];
                    if (p is PassiveAbility_250422)
                        hasRedMistEgo = true;
                    else if (p is PassiveAbility_250024 || p is PassiveAbility_180104)
                        hasSpeedProwess = true;
                    else if (p is PassiveAbility_150138)
                        hasXiaoPower = true;
                }
                if (hasRedMistEgo)
                    mod += 2f;
                if (hasXiaoPower)
                    mod += 1f;
                if (hasSpeedProwess && opponent != null && mySpeed > foeSpeed)
                    mod += Math.Min(5, (mySpeed - foeSpeed) / 2);
            }
            // Price of Silence Remnant buffs (+3 Power strictly on unopposed OR strictly on clash).
            if (!isClash && HasCustomBuf<BattleUnitBuf_Silence_OneSide>(unit))
                mod += 3f;
            else if (isClash && HasCustomBuf<BattleUnitBuf_Silence_Parrying>(unit))
                mod += 3f;

            // Jester of Nihil (PassiveAbility_505500): -5 Power on any librarian whose skin doesn't match the active phase.
            if (opponent != null && unit.faction == Faction.Player)
            {
                var oppPlist = opponent.passiveDetail?.PassiveList;
                if (oppPlist != null)
                {
                    for (int i = 0; i < oppPlist.Count; i++)
                    {
                        if (oppPlist[i] is PassiveAbility_505500 pNihil)
                        {
                            string reqSkin = GetRequiredNihilSkin(pNihil.CurPhase);
                            string mySkin = unit.view != null ? unit.view.GetCurrentSkinInfo()?.skinName : null;
                            if (mySkin != reqSkin)
                                mod -= 5f;
                            break;
                        }
                    }
                }
            }

            int warmHeart = GetCustomBufStack<BattleUnitBuf_Lumberjack_WarmHeart>(unit)
                + GetCustomBufStack<BattleUnitBuf_Lumberjack_WarmHeart_Final>(unit);
            if (warmHeart > 0)
                mod += warmHeart * 0.5f;
            if (unit.IsHalfPower() && mod > 0f)
                mod *= 0.5f;
            return mod;
        }

        private static float GetDiePowerMod(
            BattleUnitModel unit,
            DiceBehaviour d,
            BattleUnitModel opponent = null,
            int mySpeed = 0,
            int foeSpeed = 0,
            int extraMod = 0,
            bool isClash = false)
        {
            if (unit == null || unit.IsNullifyPower())
                return 0f;
            float baseMod;
            if (d.Type == BehaviourType.Def || d.Type == BehaviourType.Standby && (d.Detail == BehaviourDetail.Guard || d.Detail == BehaviourDetail.Evasion))
            {
                baseMod = GetDefensePowerMod(unit);
            }
            else
            {
                baseMod = GetAttackPowerMod(unit, d.Detail);
            }
            float ctx = GetUnitContextPowerMod(unit, opponent, mySpeed, foeSpeed, isClash) + extraMod;
            if (unit.IsHalfPower() && extraMod > 0)
                ctx -= extraMod * 0.5f;
            return baseMod + ctx;
        }

        private static float GetAttackPowerMod(BattleUnitModel u, BehaviourDetail detail)
        {
            if (u == null || u.bufListDetail == null) return 0f;
            if (u.IsNullifyPower())
                return 0f;

            int mod = GetStack(u, KeywordBuf.Strength) - GetStack(u, KeywordBuf.Weak);
            mod += GetStack(u, KeywordBuf.AllPowerUp);
            if (detail == BehaviourDetail.Slash)
            {
                mod += GetStack(u, KeywordBuf.SlashPowerUp);
                if (HasCustomBuf<BattleUnitBuf_purpleSlash>(u)) mod += 2;
            }
            else if (detail == BehaviourDetail.Penetrate)
            {
                mod += GetStack(u, KeywordBuf.PenetratePowerUp);
                if (HasCustomBuf<BattleUnitBuf_purplePenetrate>(u)) mod += 2;
            }
            else if (detail == BehaviourDetail.Hit)
            {
                mod += GetStack(u, KeywordBuf.HitPowerUp);
                if (HasCustomBuf<BattleUnitBuf_purpleHit>(u)) mod += 2;
            }

            if (GetStack(u, KeywordBuf.Paralysis) > 0)
                mod -= 2;
            return u.IsHalfPower() && mod > 0 ? mod * 0.5f : mod;
        }

        private static float GetDefensePowerMod(BattleUnitModel u)
        {
            if (u == null || u.bufListDetail == null) return 0f;
            if (u.IsNullifyPower())
                return 0f;

            int mod = GetStack(u, KeywordBuf.Endurance) - GetStack(u, KeywordBuf.Disarm);
            mod += GetStack(u, KeywordBuf.AllPowerUp) + GetStack(u, KeywordBuf.DefensePowerUp);
            if (HasCustomBuf<BattleUnitBuf_purpleDefense>(u))
                mod += 2;
            if (GetStack(u, KeywordBuf.Paralysis) > 0)
                mod -= 2;
            return u.IsHalfPower() && mod > 0 ? mod * 0.5f : mod;
        }

        private static int GetStack(BattleUnitModel u, KeywordBuf bufType)
        {
            var buf = u.bufListDetail.GetActivatedBuf(bufType);
            return buf != null ? buf.stack : 0;
        }

        private static float ResistMult(AtkResist r)
        {
            switch (r)
            {
                case AtkResist.Weak: return 2.0f;
                case AtkResist.Vulnerable: return 1.5f;
                case AtkResist.Normal: return 1.0f;
                case AtkResist.Endure: return 0.5f;
                case AtkResist.Resist: return 0.25f;
                case AtkResist.Immune: return 0.0f;
                default: return 1.0f;
            }
        }

        private static bool IsBattleInputBlocked()
        {
            if (UI.UIPopupWindowManager.Instance != null && UI.UIPopupWindowManager.Instance.AllCheckOpen())
                return true;
            var ui = BattleManagerUI.Instance;
            return ui != null && ui.ui_battleStory != null && ui.ui_battleStory.isRunning;
        }

        private static void RefreshBattleUi()
        {
            var ui = BattleManagerUI.Instance;
            if (ui == null) return;
            try
            {
                ui.ui_TargetArrow?.UpdateTargetList();
                ui.ui_emotionInfoBar?.UpdateCardsStateUI();
                ui.ui_unitInformationPlayer?.ReleaseSelectedCard();
                ui.ui_unitInformationPlayer?.CloseUnitInformation(true, -1);
                if (ui.ui_unitCardsInHand != null)
                {
                    ui.ui_unitCardsInHand.OnPointerOverInSpeedDice = null;
                    ui.ui_unitCardsInHand.SetToDefault();
                }
                BattleUIInputController.Instance?.ResetCharacterCursor(false, true);
            }
            catch (Exception ex)
            {
                AutoBattleLog.Write("RefreshBattleUi warning: " + ex.Message);
            }
        }

        // === X-RAY DIAGNOSTIC LOGGING HELPERS (zero behavior impact) ===

        private static void SafeLog(string msg)
        {
            try { AutoBattleLog.Write(msg); } catch { }
        }

        private void TryLogBattleStartLoadout(StageController sc)
        {
            try
            {
                var bom = BattleObjectManager.instance;
                if (sc == null || bom == null) return;
                var allies = bom.GetAliveList(Faction.Player);
                if (allies == null || allies.Count == 0) return;
                _loadoutLoggedForBattle = true;

                var stageModel = sc.GetStageModel();
                int stageId = stageModel?.ClassInfo?.id != null ? stageModel.ClassInfo.id.id : 0;
                string stageName = stageModel?.ClassInfo?.stageName ?? "";
                int floorEmo = 0;
                try
                {
                    var fm = sc.GetCurrentStageFloorModel();
                    if (fm?.team != null) floorEmo = fm.team.emotionLevel;
                }
                catch { }
                SafeLog("[XRAY-LOADOUT] Stage=" + stageId + "(" + stageName + ") Wave=" + sc.CurrentWave + " Floor=" + sc.CurrentFloor + " FloorEmo=" + floorEmo + " Allies=" + allies.Count);

                for (int i = 0; i < allies.Count; i++)
                {
                    var a = allies[i];
                    if (a == null) continue;
                    string aName = a.UnitData?.unitData?.name ?? ("Ally" + i);
                    var book = a.UnitData?.unitData?.bookItem;
                    int bookId = book?.ClassInfo?.id != null ? book.ClassInfo.id.id : 0;
                    string bookName = book?.Name ?? "";
                    int bp = a.breakDetail != null ? a.breakDetail.breakGauge : 0;
                    int maxBp = a.breakDetail != null ? a.breakDetail.GetDefaultBreakGauge() : 0;
                    int emo = a.emotionDetail != null ? a.emotionDetail.EmotionLevel : 0;

                    var passives = new List<string>();
                    var plist = a.passiveDetail?.PassiveList;
                    if (plist != null)
                    {
                        for (int pi = 0; pi < plist.Count; pi++)
                        {
                            var p = plist[pi];
                            if (p == null) continue;
                            string pname = !string.IsNullOrEmpty(p.name) ? p.name : p.GetType().Name;
                            int pid = p.id != null ? p.id.id : 0;
                            passives.Add(pname + "#" + pid);
                        }
                    }

                    var deckMap = new Dictionary<string, int>();
                    var deckList = a.allyCardDetail?.GetAllDeck();
                    if (deckList != null)
                    {
                        for (int di = 0; di < deckList.Count; di++)
                        {
                            var dc = deckList[di];
                            if (dc == null) continue;
                            string key = dc.GetName() + "(c" + dc.GetCost() + ",#" + (dc.GetID() != null ? dc.GetID().id : 0) + ")";
                            deckMap.TryGetValue(key, out int cnt);
                            deckMap[key] = cnt + 1;
                        }
                    }
                    var deckParts = new List<string>(deckMap.Count);
                    foreach (var kv in deckMap)
                        deckParts.Add(kv.Value > 1 ? kv.Value + "x " + kv.Key : kv.Key);

                    SafeLog(
                        "[XRAY-UNIT] " + aName
                        + " | KP=" + bookName + "(#" + bookId + ")"
                        + " | HP=" + (int)Math.Round(a.hp) + "/" + a.MaxHp
                        + " BP=" + bp + "/" + maxBp
                        + " Emo=" + emo
                        + " | Passives=[" + string.Join(", ", passives) + "]"
                        + " | Deck=[" + string.Join(", ", deckParts) + "]");
                }
            }
            catch (Exception ex)
            {
                SafeLog("[XRAY-LOADOUT-ERR] " + ex.Message);
            }
        }

        private static string FormatUnitBuffs(BattleUnitModel u)
        {
            try
            {
                var bufs = u?.bufListDetail?.GetActivatedBufList();
                if (bufs == null || bufs.Count == 0) return "";
                var parts = new List<string>();
                for (int i = 0; i < bufs.Count; i++)
                {
                    var b = bufs[i];
                    if (b == null || b.IsDestroyed()) continue;
                    string label = b.bufType != KeywordBuf.None ? b.bufType.ToString() : b.GetType().Name.Replace("BattleUnitBuf_", "");
                    if (b.stack > 0) parts.Add(label + ":" + b.stack);
                    else parts.Add(label);
                }
                return parts.Count > 0 ? " bufs={" + string.Join(",", parts) + "}" : "";
            }
            catch { return ""; }
        }

        private static void LogPerSceneSnapshot(int round, List<BattleUnitModel> enemies, List<BattleUnitModel> allies, List<EnemyThreat> threats)
        {
            try
            {
                var aParts = new List<string>(allies.Count);
                for (int i = 0; i < allies.Count; i++)
                {
                    var a = allies[i];
                    if (a == null) continue;
                    string name = a.UnitData?.unitData?.name ?? ("Ally" + i);
                    int bp = a.breakDetail != null ? a.breakDetail.breakGauge : 0;
                    int maxBp = a.breakDetail != null ? a.breakDetail.GetDefaultBreakGauge() : 0;
                    int light = a.cardSlotDetail != null ? a.cardSlotDetail.PlayPoint - a.cardSlotDetail.ReservedPlayPoint : 0;
                    int hand = a.allyCardDetail?.GetHand()?.Count ?? 0;
                    int emo = a.emotionDetail != null ? a.emotionDetail.EmotionLevel : 0;
                    int spdCnt = a.speedDiceResult != null ? a.speedDiceResult.Count : 0;
                    aParts.Add(name + "(" + (int)Math.Round(a.hp) + "/" + a.MaxHp + " BP=" + bp + "/" + maxBp + " L=" + light + " H=" + hand + " E=" + emo + " D=" + spdCnt + FormatUnitBuffs(a) + ")");
                }
                var eParts = new List<string>(enemies.Count);
                for (int i = 0; i < enemies.Count; i++)
                {
                    var e = enemies[i];
                    if (e == null) continue;
                    string name = e.UnitData?.unitData?.name ?? ("Enemy" + i);
                    int bp = e.breakDetail != null ? e.breakDetail.breakGauge : 0;
                    int maxBp = e.breakDetail != null ? e.breakDetail.GetDefaultBreakGauge() : 0;
                    int emo = e.emotionDetail != null ? e.emotionDetail.EmotionLevel : 0;
                    int spdCnt = e.speedDiceResult != null ? e.speedDiceResult.Count : 0;
                    eParts.Add(name + "(" + (int)Math.Round(e.hp) + "/" + e.MaxHp + " BP=" + bp + "/" + maxBp + " E=" + emo + " D=" + spdCnt + FormatUnitBuffs(e) + ")");
                }
                SafeLog("[XRAY-STATE] R" + round + " Allies=[" + string.Join(" ; ", aParts) + "] | Enemies=[" + string.Join(" ; ", eParts) + "]");

                if (threats != null && threats.Count > 0)
                {
                    var qParts = new List<string>(threats.Count);
                    for (int ti = 0; ti < threats.Count; ti++)
                    {
                        var th = threats[ti];
                        if (th == null || th.CardData?.card == null) continue;
                        string eName = th.Enemy?.UnitData?.unitData?.name ?? ("E" + th.EnemyIndex);
                        string cName = th.CardData.card.GetName();
                        int cid = th.CardData.card.GetID() != null ? th.CardData.card.GetID().id : 0;
                        int cost = th.CardData.card.GetCost();
                        string tName = th.IsMassAttack
                            ? (th.IsMassSummation ? "ALL(SUM)" : "ALL(IND)")
                            : ((th.TargetAlly?.UnitData?.unitData?.name ?? "None") + "[s" + th.TargetAllySlot + "]");
                        qParts.Add(eName + "[s" + th.Slot + " spd=" + th.Speed + "]->" + cName + "(#" + cid + ",c" + cost + ")->" + tName);
                    }
                    SafeLog("[XRAY-ENEMY-Q] R" + round + " " + string.Join(" | ", qParts));
                }
            }
            catch (Exception ex)
            {
                SafeLog("[XRAY-STATE-ERR] " + ex.Message);
            }
        }

        private static float ComputeCardAvgRoll(BattleUnitModel ally, BattleDiceCardModel card)
        {
            try
            {
                var dice = card?.GetBehaviourList();
                if (dice == null || dice.Count == 0) return 0f;
                float sum = 0f;
                int count = 0;
                for (int i = 0; i < dice.Count; i++)
                {
                    var d = dice[i];
                    if (d == null || d.Type == BehaviourType.Standby) continue;
                    sum += Math.Max(0f, (d.Min + d.Dice) * 0.5f + GetDiePowerMod(ally, d));
                    count++;
                }
                return count > 0 ? sum / count : 0f;
            }
            catch { return 0f; }
        }

        private void CaptureRoundSnapshot()
        {
            try
            {
                var bom = BattleObjectManager.instance;
                if (bom == null) return;
                _roundStartSnaps.Clear();
                var list = bom.GetList();
                if (list == null) return;
                for (int i = 0; i < list.Count; i++)
                {
                    var u = list[i];
                    if (u == null || u.IsKnockout()) continue;
                    _roundStartSnaps[u.index] = new UnitRoundSnap
                    {
                        Name = u.UnitData?.unitData?.name ?? ("U" + u.index),
                        IsAlly = u.faction == Faction.Player,
                        Hp = (int)Math.Round(u.hp),
                        MaxHp = u.MaxHp,
                        Bp = u.breakDetail != null ? u.breakDetail.breakGauge : 0,
                        MaxBp = u.breakDetail != null ? u.breakDetail.GetDefaultBreakGauge() : 0
                    };
                }
                _roundSnapCaptured = true;
            }
            catch { }
        }

        private void LogEndOfSceneSummary(int round)
        {
            try
            {
                var bom = BattleObjectManager.instance;
                if (bom == null || _roundStartSnaps.Count == 0) return;
                var list = bom.GetList();
                var byIdx = new Dictionary<int, BattleUnitModel>();
                if (list != null)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (list[i] != null) byIdx[list[i].index] = list[i];
                    }
                }
                var parts = new List<string>();
                foreach (var kv in _roundStartSnaps)
                {
                    var pre = kv.Value;
                    if (!byIdx.TryGetValue(kv.Key, out var u) || u == null)
                    {
                        parts.Add((pre.IsAlly ? "A:" : "E:") + pre.Name + "(DEAD)");
                        continue;
                    }
                    int curHp = (int)Math.Round(u.hp);
                    int curBp = u.breakDetail != null ? u.breakDetail.breakGauge : 0;
                    int dHp = curHp - pre.Hp;
                    int dBp = curBp - pre.Bp;
                    string tag = u.IsKnockout() ? " DEAD" : (u.IsBreakLifeZero() ? " STAG" : "");
                    if (dHp != 0 || dBp != 0 || tag.Length > 0)
                        parts.Add((pre.IsAlly ? "A:" : "E:") + pre.Name + "(dHP=" + (dHp >= 0 ? "+" : "") + dHp + ",dBP=" + (dBp >= 0 ? "+" : "") + dBp + ",HP=" + curHp + "/" + pre.MaxHp + tag + ")");
                }
                SafeLog("[XRAY-END] R" + round + " parries=" + _roundParryCount + " oneSided=" + _roundOneSideCount + " | " + (parts.Count > 0 ? string.Join(" ; ", parts) : "no hp/bp changes"));
            }
            catch (Exception ex)
            {
                SafeLog("[XRAY-END-ERR] " + ex.Message);
            }
        }
    }
}
