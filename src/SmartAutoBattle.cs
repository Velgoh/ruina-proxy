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
                    if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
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
        private bool _fullAuto = true;
        private bool _autoAbno = true;

        private int _lastStageId = -1;
        private int _lastWaveSeen = -1;
        private SephirahType _lastFloorSeen = (SephirahType)(-1);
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

        private FieldInfo _fiIsEgo;
        private FieldInfo _fiNeedUnit;
        private static readonly FieldInfo _fiQohGauge =
            typeof(PassiveAbility_501011).GetField("_currentGauge", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo _fiQohAreaRound =
            typeof(PassiveAbility_501013).GetField("_currentRound", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo _fiKodBlessedSword =
            typeof(PassiveAbility_502011).GetField("_blessedSword", BindingFlags.Instance | BindingFlags.NonPublic);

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

        private void Update()
        {
            if (!BridgeHost.IsInActiveBattle())
            {
                if (_lastStageId != -1)
                    AutoBattleLog.Write("Battle exited -> returned to Hub/UI");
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
                ResetBattleContext(curStageId, curWave, curFloor);
                AutoBattleLog.Write("Battle context -> Stage=" + curStageId + " Wave=" + curWave + " Floor=" + curFloor);
            }

            if (sc.RoundTurn != _lastRoundSeen)
            {
                _lastRoundSeen = sc.RoundTurn;
                _plannedThisRound = false;
                _errorsInRound = 0;
            }

            if (sc.Phase != _lastPhaseSeen)
            {
                _lastPhaseSeen = sc.Phase;
                _phaseEnteredAt = Time.unscaledTime;
                if (sc.Phase != StageController.StagePhase.ApplyLibrarianCardPhase)
                    _plannedThisRound = false;
                AutoBattleLog.Write(
                    "Phase -> Round=" + sc.RoundTurn
                    + " State=" + sc.State
                    + " Phase=" + sc.Phase
                    + " (auto=" + (_fullAuto ? "ON" : "OFF") + ")");
            }

            try
            {
                if (HandleLevelUpPopup())
                    return;

                if (!_fullAuto || IsBattleInputBlocked())
                    return;

                if (sc.Phase == StageController.StagePhase.RoundStartPhase_UI ||
                    sc.Phase == StageController.StagePhase.RoundStartPhase_System)
                {
                    float minWait = sc.Phase == StageController.StagePhase.RoundStartPhase_UI ? 0.20f : 0.25f;
                    if (Time.unscaledTime - _phaseEnteredAt >= minWait &&
                        Time.unscaledTime - _lastActionAt >= 0.40f)
                    {
                        _lastActionAt = Time.unscaledTime;
                        sc.CheckInput(true);
                    }
                    return;
                }

                if (sc.Phase == StageController.StagePhase.ApplyLibrarianCardPhase)
                {
                    if (!_plannedThisRound && Time.unscaledTime - _phaseEnteredAt >= 0.25f)
                    {
                        PlanAndSlotCards(false);
                        _plannedThisRound = true;
                        _readyToStartAt = Time.unscaledTime + 0.35f;
                    }
                    else if (_plannedThisRound &&
                             Time.unscaledTime >= _readyToStartAt &&
                             Time.unscaledTime - _lastActionAt >= 0.45f)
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
            _lastRoundSeen = -1;
            _lastPhaseSeen = (StageController.StagePhase)(-1);
            _plannedThisRound = false;
            _readyToStartAt = 0f;
            _lastActionAt = 0f;
            _errorsInRound = 0;
            _lastErrorRound = -1;
            _levelUpWasOpen = false;
            _lastPlayedCardIdByUnit.Clear();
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
                if (BattleObjectManager.instance != null)
                {
                    var allies = BattleObjectManager.instance.GetAliveList(Faction.Player);
                    for (int i = 0; i < allies.Count; i++)
                    {
                        var a = allies[i];
                        if (a == null) continue;
                        float score = a.hp + (a.breakDetail != null ? a.breakDetail.breakGauge : 0);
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
                    AutoBattleLog.Write("LevelUpUI picked target unit: " + (bestAlly.UnitData?.unitData?.name ?? "Ally"));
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
                for (int i = 0; i < lvlUi.egoSlotList.Length; i++)
                {
                    var slot = lvlUi.egoSlotList[i];
                    if (slot != null && slot.gameObject.activeInHierarchy && (slot.CardModel != null || slot.EgoXmlData != null))
                    {
                        float s = ScoreEgoOffer(slot.CardModel);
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
                    return true;
                }
                return true;
            }

            if (lvlUi.candidates != null)
            {
                EmotionPassiveCardUI bestCard = null;
                int bestScore = int.MinValue;
                for (int i = 0; i < lvlUi.candidates.Length; i++)
                {
                    var cand = lvlUi.candidates[i];
                    if (cand == null || !cand.gameObject.activeInHierarchy || cand.Card == null)
                        continue;
                    int score = cand.Card.State == MentalState.Positive ? 120 : 10;
                    if (cand.Card.TargetType == EmotionTargetType.All)
                        score += 18;
                    score -= GetEmotionCardRiskPenalty(cand.Card);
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
            if (!string.IsNullOrEmpty(script))
            {
                string ls = script.ToLowerInvariant();
                if (ls.Contains("team") || ls.Contains("heal") || ls.Contains("recover") || ls.Contains("draw") || ls.Contains("all"))
                    score += 8f;
            }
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

            if (HasScript(scripts, "heart_rush", "burnninggirl2", "danggocreature3", "galaxychild2")
                || cname.Contains("Fervent") || cname.Contains("Heart_Rush") || cname.Contains("Matchlight"))
            {
                return 200;
            }

            if (card.State != MentalState.Positive)
            {
                if (HasScript(scripts,
                        "doki", "fairy3", "galaxychild", "redshoes3", "singingmachine",
                        "bloodbath3", "blackswan2", "latitia3", "kingofgreed3", "bluestar2",
                        "murderer", "clownofnihil1")
                    || cname.Contains("Violence") || cname.Contains("RedShoes")
                    || cname.Contains("SingingMachine") || cname.Contains("Teddy")
                    || cname.Contains("BlackSwan") || cname.Contains("Nihil"))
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
            int roundNum = scCtx != null ? scCtx.RoundTurn : 0;
            string roundStateLine = FormatRoundStateLine(roundNum, enemies, allies, qohUnit, qohIsHuman, qohHysteria, kodUnit, kodPhase, blessedSword);

            var logMoves = new List<string>();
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
                BattleUnitModel instantTarget = FindFirstTargetableEnemy(ally, enemies);

                if (instantTarget != null)
                {
                    for (int ci = 0; ci < allCandidates.Count; ci++)
                    {
                        var cand = allCandidates[ci].Card;
                        var cSpec = cand.GetSpec();
                        if (cSpec == null || cSpec.Ranged != CardRange.Instance)
                            continue;
                        if (usedCards.Contains(cand) || sharedUsedFloorEgo.Contains(cand)
                            || cand.GetCost() > simLight || !ally.CheckCardAvailableForPlayer(cand))
                            continue;
                        if (GetResourcePenalty(ally, cand) < -5f)
                            continue;
                        ally.cardOrder = 0;
                        ally.cardSlotDetail.AddCard(cand, instantTarget, 0, false);
                        usedCards.Add(cand);
                        if (cand.XmlData != null && cand.XmlData.IsFloorEgo())
                            sharedUsedFloorEgo.Add(cand);
                        simLight = Math.Max(0, ally.cardSlotDetail.PlayPoint - ally.cardSlotDetail.ReservedPlayPoint);
                        logMoves.Add(allyName + "[Instant]=" + cand.GetName() + "(c" + cand.GetCost() + ")");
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
                    FixedTargets = ally.GetFixedTargets(),
                    OpenSlots = openSlots,
                    PrevCardId = _lastPlayedCardIdByUnit.TryGetValue(ally.index, out int prevId) ? prevId : -1
                });
            }

            // Pass 2: Global best-move-first across all remaining open librarian Speed Dice
            while (true)
            {
                for (int si = 0; si < allyStates.Count; si++)
                    allyStates[si].MinPlayableCost = allyStates[si].OpenSlots.Count > 0 ? GetMinPlayableCost(allyStates[si], sharedUsedFloorEgo) : int.MaxValue;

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
                float bestScore = -50f;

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
                        EnemyThreat incomingMass = FindIncomingMassThreat(threats, ally, sIdx);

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
                            bool repeatedForTeddy = avoidRepeatCard && cardXmlId != 0 && (cardXmlId == st.PrevCardId || st.UsedCardXmlIds.Contains(cardXmlId));
                            bool isMass = spec != null && (spec.Ranged == CardRange.FarArea || spec.Ranged == CardRange.FarAreaEach);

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
                                        bool canRedirect = mySpeed > threat.Speed
                                            && ally.CanChangeAttackTarget(enemy, sIdx, eSlot)
                                            && enemy.AllowTargetChanging(ally, eSlot);
                                        isClash = targetingMeHere || canRedirect;
                                        if (isClash)
                                            otherInterceptorsByKey.TryGetValue(ei + ":" + eSlot, out otherInterceptors);
                                    }

                                    float score = ScoreMove(
                                        ally, sIdx, mySpeed, card, cand.IsEgo, enemy, ei, eSlot,
                                        threat, threats, incomingMass, isClash, isMass, intercepted, queuedDmg,
                                        otherInterceptors, st.SimLight, remainingOpenDice, hasCheaperCard,
                                        st.HandCount, enemies,
                                        repeatedForTeddy, fairyQueen, qohActiveHuman, qohHysteria, st.IsQohVillain,
                                        kodUnit, kodPhase, blessedSword,
                                        redUnit, wolfUnit, redPermanentRage,
                                        holdLastMassAnswer, out bool effectiveIsClash, out float winRatio, out float sweepProb, out float expectedHpDmg);

                                    if (score > bestScore)
                                    {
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
                                    }
                                }
                            }
                        }
                    }
                }

                if (bestState == null || bestCard == null || bestTarget == null)
                    break;

                bestState.Ally.cardOrder = bestSlotIdx;
                int finalTargetSlot = bestState.Ally.ChangeTargetSlot(bestCard, bestTarget, bestSlotIdx, bestTargetSlot, bestState.Ally.TeamKill());
                bestState.Ally.cardSlotDetail.AddCard(bestCard, bestTarget, finalTargetSlot, false);
                bestState.SimLight = Math.Max(0, bestState.Ally.cardSlotDetail.PlayPoint - bestState.Ally.cardSlotDetail.ReservedPlayPoint);
                bestState.UsedCards.Add(bestCard);
                if (bestCard.XmlData != null && bestCard.XmlData.IsFloorEgo())
                    sharedUsedFloorEgo.Add(bestCard);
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
            }

            RefreshBattleUi();

            var sc = StageController.Instance;
            int round = sc != null ? sc.RoundTurn : 0;
            if (!triggeredByHotkey || logMoves.Count > 0)
                AutoBattleLog.Write(roundStateLine);
            AutoBattleLog.Write(
                "Round " + round + (triggeredByHotkey ? " [F7]" : " [Auto]") + ": "
                + (logMoves.Count > 0 ? string.Join(" | ", logMoves) : "no legal moves"));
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
                    var cardScript = pcd.card.XmlData?.Script;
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

        private static EnemyThreat FindIncomingMassThreat(List<EnemyThreat> threats, BattleUnitModel ally, int allySlot)
        {
            for (int i = 0; i < threats.Count; i++)
            {
                var t = threats[i];
                if (!t.IsMassAttack) continue;
                if (t.TargetAlly == ally && t.TargetAllySlot == allySlot)
                    return t;
                if (t.SubTargets != null)
                {
                    for (int j = 0; j < t.SubTargets.Count; j++)
                    {
                        var st = t.SubTargets[j];
                        if (st.target == ally && st.targetSlotOrder == allySlot)
                            return t;
                    }
                }
            }
            return null;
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
                    else if (plist[pi] is PassiveAbility_601021)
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
                aParts.Add(aName + "(" + (int)Math.Round(a.hp) + "/" + a.MaxHp + ",BP " + bp + "/" + maxBp + ",L=" + light + ")");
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
                    bool canRedirect = other.GetSpeed(k) > threat.Speed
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

            if (qohUnit != null && enemy == qohUnit && qohHysteria >= 65 && enemy.hp > 25f && !enemy.IsBreakLifeZero())
            {
                if (allyIsQohVillain)
                    s -= qohHysteria >= 80 ? 70f : 45f;
                else if (qohHysteria >= 70)
                    s += 10f;
            }

            s -= EstimateEnemyCounterRisk(ally, dice, enemy);

            return s;
        }

        private static float ScoreMove(
            BattleUnitModel ally,
            int allySlot,
            int mySpeed,
            BattleDiceCardModel card,
            bool isEgo,
            BattleUnitModel enemy,
            int enemyIdx,
            int enemySlot,
            EnemyThreat threat,
            List<EnemyThreat> threats,
            EnemyThreat incomingMass,
            bool isClash,
            bool isMass,
            Dictionary<string, InterceptInfo> intercepted,
            Dictionary<int, float> queuedDmg,
            int otherInterceptors,
            int simLight,
            int remainingOpenDice,
            bool hasCheaperCard,
            int handCount,
            List<BattleUnitModel> enemies,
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

            bool invHp = enemy.IsInvincibleHp(ally) || enemy.IsImmuneDmg() || (enemy.IsImmortal() && enemy.hp <= 1f);
            bool invBp = enemy.IsInvincibleBp(ally);
            float priorQueued = (queuedDmg != null && queuedDmg.TryGetValue(enemyIdx, out float qd)) ? qd : 0f;
            float estRemainingHp = enemy.hp - priorQueued;
            bool alreadyDoomed = !invHp && (enemy.IsImmortal() ? estRemainingHp <= 1f : estRemainingHp <= 0f);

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
            }
            else if (isClash && threat != null)
            {
                string key = enemyIdx + ":" + enemySlot;
                bool alreadyIntercepted = intercepted.TryGetValue(key, out var existingIntercept);
                if (!alreadyIntercepted)
                {
                    var clash = EvaluateClash(ally, dice, myRanged, enemy, threat.Dice, threat.IsRanged);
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

                    if (qohUnit != null && enemy == qohUnit && qohHysteria >= 65 && enemy.hp > 25f && !enemy.IsBreakLifeZero() && allyIsQohVillain)
                    {
                        if (clash.winRatio >= 0.65f && threat.RawThreat < 14f)
                            score -= 15f;
                        else if (!threat.IsMassAttack && threat.RawThreat <= 10f
                            && ally.MaxHp > 0 && ally.hp > ally.MaxHp * 0.65f
                            && !ally.IsBreakLifeZero()
                            && ally.breakDetail != null
                            && ally.breakDetail.breakGauge > ally.breakDetail.GetDefaultBreakGauge() * 0.55f)
                        {
                            score += 8f;
                        }
                    }
                }
                else if (mySpeed > existingIntercept.Speed)
                {
                    // Faster die strictly steals the clash in LoR; rescue only if the existing clash is losing (or Fatal sweep is unsafe)
                    var clash = EvaluateClash(ally, dice, myRanged, enemy, threat.Dice, threat.IsRanged);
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
                        ally, dice, enemy, invHp, invBp,
                        qohUnit, qohHysteria, allyIsQohVillain, out avgHpDmg, out avgBpDmg) - 3f;
                }
            }
            else
            {
                score += ScoreOneSidedMove(
                    ally, dice, enemy, invHp, invBp,
                    qohUnit, qohHysteria, allyIsQohVillain, out avgHpDmg, out avgBpDmg);
            }

            // Defend this slot properly if an enemy Mass Attack is aimed at (ally, allySlot)
            if (incomingMass != null && incomingMass.Dice != null && incomingMass.Dice.Count > 0)
            {
                score += EvaluateMassDefense(ally, dice, incomingMass);
            }

            if (!isMass && dice != null)
            {
                score += EvaluatePlayerStandbyValue(ally, dice, threats, intercepted);
            }

            if (invHp && invBp)
            {
                score -= effectiveIsClash ? 40f : 65f;
            }
            if (threat != null && threat.IsReverseScale)
            {
                if (!enemy.IsNullifyPower())
                {
                    if (effectiveIsClash)
                        score -= effectiveWinRatio >= 0.45f ? 90f : 45f;
                }
                else if (effectiveIsClash && effectiveWinRatio >= 0.55f)
                {
                    score += 18f;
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
                        return -60f;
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
                    score -= 180f;
                }
                else if (enemy == redUnit)
                {
                    if (!effectiveIsClash)
                        return -200f;
                    if (threat == null || threat.TargetAlly == null || threat.TargetAlly.faction != Faction.Player)
                        return -200f;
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
                    if (estRemainingHp <= 25f || (avgHpDmg > 0f && wolfRemAfter <= 15f))
                    {
                        if (!effectiveIsClash)
                            return -160f;
                        if (avgHpDmg >= Math.Max(1f, estRemainingHp - 10f))
                            score -= 95f;
                    }
                    else
                    {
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
            }
            bool skipDamageFocus = redHuntActive && (enemy == redUnit || (enemy == wolfUnit && (estRemainingHp <= 25f || estRemainingHp - avgHpDmg <= 15f)));
            if (!skipDamageFocus && !invHp && !alreadyDoomed && (enemy.IsBreakLifeZero() || enemy.turnState == BattleUnitTurnState.BREAK))
                score += 18f + avgHpDmg * 0.6f;
            if (!skipDamageFocus && !invHp && !alreadyDoomed && avgHpDmg >= estRemainingHp && estRemainingHp > 0f)
                score += 30f;

            // E.G.O. bonus when facing multiple enemies or high-HP targets
            if (isEgo && !isMass)
                score += 10f;

            // Charge & Smoke stack guardrails
            score += GetResourcePenalty(ally, card);

            // Economy & multi-die Light discipline
            float avgRoll = GetAverageOffensiveRoll(ally, dice);
            if (myDiceCount == 0)
                score += effectiveIsClash ? -40f : 6f;
            else if (myActiveDiceCount == 0 && effectiveIsClash)
                score -= 35f;

            bool lethalOrStagger = (!invHp && !alreadyDoomed && avgHpDmg >= estRemainingHp && estRemainingHp > 0f)
                || (!invBp && enemy.breakDetail != null && enemy.breakDetail.breakGauge > 0 && avgBpDmg >= enemy.breakDetail.breakGauge);

            if (holdLastMassAnswer && !lethalOrStagger && GetCardDiceSum(ally, dice) >= 13f)
                score -= 16f;

            if (cost == 0)
            {
                if (!effectiveIsClash && (simLight <= 2 || handCount <= 3))
                    score += 8f;
                else if (effectiveIsClash && avgRoll < 4.5f && threat != null && threat.RawThreat > 6f)
                    score -= 10f;
            }
            else
            {
                if (!effectiveIsClash && avgHpDmg > Math.Max(1f, estRemainingHp) + 10f && cost >= 2)
                    score -= 4f;
                if (remainingOpenDice > 1 && simLight <= 3 && cost >= 3 && hasCheaperCard
                    && incomingMass == null && !lethalOrStagger)
                {
                    score -= cost >= simLight
                        ? (effectiveIsClash ? 28f : 32f)
                        : (effectiveIsClash ? 18f : 22f);
                }
                if (cost >= 4 && !effectiveIsClash && simLight <= 4 && (alreadyDoomed || avgHpDmg < estRemainingHp))
                    score -= 12f;
                if (simLight <= 1)
                    score -= cost * 2f;
            }

            var cardScript = card.XmlData != null ? card.XmlData.Script : null;
            if (!string.IsNullOrEmpty(cardScript) && cardScript.Equals("gyeongmiRemake", StringComparison.OrdinalIgnoreCase))
                score -= 14f;

            if (exhaust && !isEgo && !myRanged)
                score -= 2.5f;

            if (spec != null && spec.affection == CardAffection.Team)
                score += 3f;

            expectedHpDmg = invHp ? 0f : avgHpDmg;
            return score;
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
                    return 36f + Math.Min(12f, (mySum - foeSum) * 2.5f);
                return -18f + (mySum / Math.Max(1f, foeSum)) * 22f;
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
            if (activeMy.Count < activeFoe.Count)
                total -= (activeFoe.Count - activeMy.Count) * 8f;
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

        private static float EstimateEnemyCounterRisk(BattleUnitModel ally, List<DiceBehaviour> myDice, BattleUnitModel enemy)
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
            if (enemyCounters.Count == 0)
                return 0f;

            float penalty = 0f;
            float dmgRateAlly = ally.GetDamageRate();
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
                        penalty += (1f - avgWinProb) * (fAvg * ResistMult(ally.GetResistHP(fd.Detail)) * dmgRateAlly * 0.85f + 4f);
                }
            }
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
            bool foeRanged)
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
                    int mMod = (int)Math.Round(GetDiePowerMod(ally, md));
                    int fMod = (int)Math.Round(GetDiePowerMod(enemy, fd));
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

        private static float GetDiePowerMod(BattleUnitModel unit, DiceBehaviour d)
        {
            if (unit == null || unit.IsNullifyPower())
                return 0f;
            if (d.Type == BehaviourType.Def || d.Type == BehaviourType.Standby && (d.Detail == BehaviourDetail.Guard || d.Detail == BehaviourDetail.Evasion))
            {
                return GetDefensePowerMod(unit);
            }
            return GetAttackPowerMod(unit, d.Detail);
        }

        private static float GetAttackPowerMod(BattleUnitModel u, BehaviourDetail detail)
        {
            if (u == null || u.bufListDetail == null) return 0f;
            if (u.IsNullifyPower())
                return 0f;

            int mod = GetStack(u, KeywordBuf.Strength) - GetStack(u, KeywordBuf.Weak);
            mod += GetStack(u, KeywordBuf.AllPowerUp);
            if (detail == BehaviourDetail.Slash)
                mod += GetStack(u, KeywordBuf.SlashPowerUp);
            else if (detail == BehaviourDetail.Penetrate)
                mod += GetStack(u, KeywordBuf.PenetratePowerUp);
            else if (detail == BehaviourDetail.Hit)
                mod += GetStack(u, KeywordBuf.HitPowerUp);

            if (GetStack(u, KeywordBuf.Paralysis) > 0)
                mod -= 2;
            return mod;
        }

        private static float GetDefensePowerMod(BattleUnitModel u)
        {
            if (u == null || u.bufListDetail == null) return 0f;
            if (u.IsNullifyPower())
                return 0f;

            int mod = GetStack(u, KeywordBuf.Endurance) - GetStack(u, KeywordBuf.Disarm);
            mod += GetStack(u, KeywordBuf.AllPowerUp) + GetStack(u, KeywordBuf.DefensePowerUp);
            if (GetStack(u, KeywordBuf.Paralysis) > 0)
                mod -= 2;
            return mod;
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
    }
}
