using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using GameSave;
using HarmonyLib;
using Opening;
using Sound;
using StoryScene;
using UI;
using UI.Title;
using UnityEngine;

namespace RuinaCompanionBridge
{
    public class BenchRunner : MonoBehaviour
    {
        internal static bool IsActive { get; private set; }
        private static string _configPath;

        private enum State
        {
            Boot,
            WaitingContinue,
            ApplySquads,
            StartRun,
            InBattle,
            ResetBetweenRuns,
            Done
        }

        private State _state = State.Boot;
        private int _stageId;
        private int _totalRuns = 1;
        private int _currentRun;
        private float _timeScale = 20f;
        private float _runTimeoutSec = 240f;
        private string _resultPath;
        private string _applyPayloadPath;
        private int _benchFloorLevel;
        private bool _benchUnlockBinah;
        private bool _benchUnlockBlackSilence;
        private readonly List<KeyValuePair<int, int>> _benchGrantBooks = new List<KeyValuePair<int, int>>();
        private readonly List<KeyValuePair<int, int>> _benchGrantCards = new List<KeyValuePair<int, int>>();
        private readonly List<SephirahType> _floorOrder = new List<SephirahType>();

        private const float UiStateWatchdogSec = 25f;
        private const int SW_MINIMIZE = 6;
        private const int SW_SHOWMINNOACTIVE = 7;

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        private float _runStartRealtime;
        private float _stateEnteredRealtime;
        private float _nonBattleSinceRealtime = -1f;
        private float _lastMinimizeCheckRealtime = -10f;
        private float _resetAtRealtime;
        private float _lastActionRealtime;
        private float _lastEndSubmitRealtime;
        private bool _continueCalled;
        private bool _continueOk;
        private bool _continueFailed;
        private bool _sawBattleActive;

        private readonly List<string> _floorsUsed = new List<string>();
        private int _totalRounds;
        private int _lastRoundSeen = -1;
        private SephirahType _lastFloorSeen = (SephirahType)(-1);
        private int _lastWaveSeen = -1;
        private int _lastEnemyHp;
        private bool _lastWaveLogged;

        internal static bool TryInitFromEnv()
        {
            if (IsActive) return true;
            var path = Environment.GetEnvironmentVariable("RUINA_BENCH_CONFIG");
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return false;
            _configPath = path;
            IsActive = true;
            return true;
        }

        private void Awake()
        {
            try
            {
                // Hard-block all save writes and Steam achievements immediately before anything loads.
                if (!BenchSafetyPatches.Install(out string patchError))
                {
                    LogAndQuit("BenchSafetyPatches failed: " + patchError);
                    return;
                }
                SaveManager.Instance?.SetSaveEnable(false);
                var json = File.ReadAllText(_configPath);
                _stageId = BridgeBehaviour.ExtractJsonInt(json, "stage_id", 0);
                _totalRuns = Math.Max(1, BridgeBehaviour.ExtractJsonInt(json, "runs", 1));
                _timeScale = ExtractJsonFloat(json, "time_scale", 20f);
                _runTimeoutSec = Math.Max(30f, ExtractJsonFloat(json, "run_timeout_sec", 240f));
                _resultPath = BridgeBehaviour.ExtractJsonString(json, "result_path");
                _applyPayloadPath = BridgeBehaviour.ExtractJsonString(json, "apply_payload_path");
                _benchFloorLevel = Math.Max(0, BridgeBehaviour.ExtractJsonInt(json, "bench_floor_level", 0));
                _benchUnlockBinah = BridgeBehaviour.ExtractJsonBool(json, "bench_unlock_binah", false);
                _benchUnlockBlackSilence = BridgeBehaviour.ExtractJsonBool(json, "bench_unlock_black_silence", false);
                ParseBenchPairArray(json, "bench_grant_books", "instance_id", "book_id", _benchGrantBooks);
                ParseBenchPairArray(json, "bench_grant_cards", "card_id", "count", _benchGrantCards);
                var floors = BridgeBehaviour.ExtractIntArray(json, "floor_order");
                for (int i = 0; i < floors.Count; i++)
                {
                    _floorOrder.Add((SephirahType)floors[i]);
                }
                if (_floorOrder.Count == 0)
                    _floorOrder.Add(SephirahType.Keter);

                if (_stageId <= 0 || string.IsNullOrEmpty(_applyPayloadPath) || !File.Exists(_applyPayloadPath))
                {
                    LogAndQuit("Invalid bench config: stage=" + _stageId + " payload=" + _applyPayloadPath);
                    return;
                }

                // Speed up startup and keep game running silently in the background.
                Application.runInBackground = true;
                _stateEnteredRealtime = Time.realtimeSinceStartup;
                MuteAllAudio();
                MinimizeGameWindow();
                AutoBattleLog.Write("[BENCH] Initialized stage=" + _stageId + " runs=" + _totalRuns
                    + " timeScale=" + _timeScale + " timeout=" + _runTimeoutSec + "s floors=" + _floorOrder.Count);
            }
            catch (Exception ex)
            {
                LogAndQuit("BenchRunner Awake error: " + ex);
            }
        }

        private void Update()
        {
            if (!IsActive || _state == State.Done) return;

            // Unconditionally keep SaveManager write-disabled and audio muted every frame.
            SaveManager.Instance?.SetSaveEnable(false);
            MuteAllAudio();
            if (Time.realtimeSinceStartup - _lastMinimizeCheckRealtime >= 0.25f)
            {
                _lastMinimizeCheckRealtime = Time.realtimeSinceStartup;
                MinimizeGameWindow();
            }

            try
            {
                DismissBlockingOverlays();

                if (_state != State.InBattle && Time.realtimeSinceStartup - _stateEnteredRealtime > UiStateWatchdogSec)
                {
                    string diag = BuildWatchdogDiagnostics("state_timeout");
                    AutoBattleLog.Write("[BENCH] WATCHDOG " + diag);
                    RecordResult("STALLED", _lastEnemyHp);
                    LogAndQuit("UI state watchdog expired: " + diag);
                    return;
                }

                switch (_state)
                {
                    case State.Boot:
                        UpdateBoot();
                        break;
                    case State.WaitingContinue:
                        UpdateWaitingContinue();
                        break;
                    case State.ApplySquads:
                        UpdateApplySquads();
                        break;
                    case State.StartRun:
                        UpdateStartRun();
                        break;
                    case State.InBattle:
                        UpdateInBattle();
                        break;
                    case State.ResetBetweenRuns:
                        UpdateResetBetweenRuns();
                        break;
                }
            }
            catch (Exception ex)
            {
                AutoBattleLog.Write("[BENCH] Update error in " + _state + ": " + ex.Message);
            }
        }

        private void LateUpdate()
        {
            if (!IsActive || _state == State.Done) return;
            MuteAllAudio();
            if (_state == State.InBattle)
            {
                if (TimeManager.Instance != null && TimeManager.Instance.enabled)
                    TimeManager.Instance.enabled = false;
                float targetScale = GetBattleTargetTimeScale();
                if (Mathf.Abs(Time.timeScale - targetScale) > 0.05f)
                    Time.timeScale = targetScale;
            }
            else if (_state == State.ResetBetweenRuns || _state == State.StartRun)
            {
                if (Mathf.Abs(Time.timeScale - 1f) > 0.05f)
                    Time.timeScale = 1f;
            }
        }

        private float GetBattleTargetTimeScale()
        {
            var sc = StageController.Instance;
            if (sc == null
                || sc.Phase == StageController.StagePhase.ApplyLibrarianCardPhase
                || sc.Phase == StageController.StagePhase.RoundStartPhase_UI)
                return 1f;
            return _timeScale;
        }

        private void UpdateBoot()
        {
            if (GameOpeningController.Instance != null && GameOpeningController.Instance.IsEnabled)
            {
                GameOpeningController.Instance.StopOpening();
                return;
            }
            var ggm = GlobalGameManager.Instance;
            if (ggm == null || !ggm.Initalized) return;
            if (PlatformManager.Instance == null || PlatformManager.Instance.IsProccessing) return;
            if (UITitleController.Controller == null || !UITitleController.Controller.IsEnabled) return;
            if (_continueCalled) return;

            _continueCalled = true;
            AutoBattleLog.Write("[BENCH] Calling ContinueGame(1) read-only");
            TransitionTo(State.WaitingContinue);
            ggm.ContinueGame(1, ok =>
            {
                if (ok)
                {
                    _continueOk = true;
                }
                else
                {
                    _continueFailed = true;
                }
            });
        }

        private void UpdateWaitingContinue()
        {
            if (_continueFailed)
            {
                LogAndQuit("ContinueGame(1) returned false");
                return;
            }
            if (!_continueOk) return;
            if (GameSceneManager.Instance != null)
            {
                GameSceneManager.Instance.ActivateUIController(true);
            }
            TransitionTo(State.ApplySquads);
            _lastActionRealtime = Time.realtimeSinceStartup;
        }

        private void UpdateApplySquads()
        {
            var ggm = GlobalGameManager.Instance;
            if (ggm == null || !ggm.GamePlayInitialized) return;
            if (LibraryModel.Instance == null || BookInventoryModel.Instance == null
                || InventoryModel.Instance == null || ItemXmlDataList.instance == null) return;
            if (Time.realtimeSinceStartup - _lastActionRealtime < 0.3f) return;

            ApplyInMemoryBenchOverrides();

            var payload = File.ReadAllText(_applyPayloadPath);
            var resp = BridgeBehaviour.ApplySquadFromJson(payload);
            AutoBattleLog.Write("[BENCH] ApplySquadFromJson => " + resp);
            if (!resp.Contains("\"ok\":true"))
            {
                LogAndQuit("ApplySquadFromJson failed: " + resp);
                return;
            }
            TransitionTo(State.StartRun);
        }

        private void UpdateStartRun()
        {
            _currentRun++;
            if (_currentRun > _totalRuns)
            {
                AutoBattleLog.Write("[BENCH] All " + _totalRuns + " runs complete; quitting.");
                _state = State.Done;
                Application.Quit();
                return;
            }

            var info = Singleton<StageClassInfoList>.Instance.GetData(_stageId);
            if (info == null)
            {
                LogAndQuit("StageClassInfo not found for stage_id=" + _stageId);
                return;
            }

            var sc = StageController.Instance;
            if (sc == null) return;

            _runStartRealtime = Time.realtimeSinceStartup;
            _lastActionRealtime = _runStartRealtime;
            _sawBattleActive = false;
            _floorsUsed.Clear();
            _totalRounds = 0;
            _lastRoundSeen = -1;
            _lastFloorSeen = (SephirahType)(-1);
            _lastWaveSeen = -1;
            _lastEnemyHp = 0;
            _lastWaveLogged = false;

            var primary = _floorOrder[0];
            sc.SetCurrentSephirah(primary);
            bool isKeterFinal = _stageId >= 210005 && _stageId <= 210009;
            bool isEndContents = _stageId == 60003 || _stageId == 60004 || _stageId == 60007
                || (_stageId >= 70001 && _stageId <= 70010);
            // Always set TemporaryLevel so isRebattle=true preserves real save floor levels (or overrides to _benchFloorLevel).
            for (int i = 0; i < _floorOrder.Count; i++)
            {
                var fm = LibraryModel.Instance?.GetFloor(_floorOrder[i]);
                if (fm != null)
                    fm.SetTemporaryLevel(_benchFloorLevel > 0 ? _benchFloorLevel : fm.Level);
            }
            if (isKeterFinal)
            {
                var kfm = LibraryModel.Instance?.GetFloor(SephirahType.Keter);
                if (kfm != null)
                    kfm.SetTemporaryLevel(_benchFloorLevel > 0 ? _benchFloorLevel : kfm.Level);
                sc.InitStageForKeterCompleteOpen(info, true);
            }
            else if (isEndContents)
            {
                sc.InitStageByEndContentsStage(info, true);
            }
            else if (info.stageType == StageType.Creature)
            {
                // Keep isRebattle=true safety while preserving real save floor levels (librarian count + Emotion cap).
                sc.InitStageByCreature(info, true);
            }
            else
            {
                sc.InitStageByInvitation(info, new List<LorId>());
            }

            var sm = sc.GetStageModel();
            if (sm == null)
            {
                LogAndQuit("StageModel is null after InitStage for " + _stageId);
                return;
            }

            // If primary floor is unavailable for this stage, pick first available from _floorOrder or front.
            var selectedFloor = PickNextAvailableFloor(sm);
            if (selectedFloor == SephirahType.None)
            {
                LogAndQuit("No available floor for stage_id=" + _stageId);
                return;
            }
            sc.SetCurrentSephirah(selectedFloor);
            AutoBattleLog.Write("[BENCH] Starting run " + _currentRun + "/" + _totalRuns
                + " stage=" + _stageId + " floor=" + selectedFloor);
            Time.timeScale = 1f;
            EnterBattleCleanly(sm, selectedFloor, sc.CurrentWave);
            TransitionTo(State.InBattle);
        }

        private void UpdateInBattle()
        {
            if (Time.realtimeSinceStartup - _runStartRealtime > _runTimeoutSec)
            {
                RecordResult("TIMEOUT", _lastEnemyHp);
                LogAndQuit("Run " + _currentRun + " timed out after " + _runTimeoutSec + "s");
                return;
            }

            // Keep 1x during ApplyLibrarianCardPhase so real-time turn timers (e.g. Price of Silence) never expire prematurely.
            float targetScale = GetBattleTargetTimeScale();
            if (Mathf.Abs(Time.timeScale - targetScale) > 0.05f)
                Time.timeScale = targetScale;

            var sc = StageController.Instance;
            if (sc == null) return;
            var sm = sc.GetStageModel();

            // Track live metrics whenever battle scene is active.
            bool inActiveBattle = BridgeHost.IsInActiveBattle();
            if (inActiveBattle)
            {
                _sawBattleActive = true;
                _nonBattleSinceRealtime = -1f;
                var floor = sc.CurrentFloor;
                int wave = sc.CurrentWave;
                int round = sc.RoundTurn;

                if (floor != _lastFloorSeen || wave != _lastWaveSeen)
                {
                    _lastFloorSeen = floor;
                    _lastWaveSeen = wave;
                    _lastRoundSeen = -1;
                    string fname = floor.ToString();
                    if (_floorsUsed.Count == 0 || _floorsUsed[_floorsUsed.Count - 1] != fname)
                        _floorsUsed.Add(fname);
                }
                if (round > 0 && round != _lastRoundSeen)
                {
                    _lastRoundSeen = round;
                    _totalRounds++;
                }

                // 60004 (Distorted Ensemble) scripted finale: EnemyTeamStageManager_TwistedReverberationBand.OnRoundEndTheLast()
                // sets specialBattleEnding=true ONLY when Argalia <= 1 HP with >= 1 player alive, then spawns immortal Roland (1410012)
                // vs immortal Argalia (1410011) and calls Extinct() on all players (which loops at 8x speed). That IS a legitimate win.
                if (_stageId == 60004
                    && sc.EnemyStageManager is EnemyTeamStageManager_TwistedReverberationBand trb
                    && trb.specialBattleEnding)
                {
                    if (!_lastWaveLogged)
                    {
                        _lastWaveLogged = true;
                        AutoBattleLog.Write("[BENCH] 60004 specialBattleEnding=true (scripted Argalia<=1 HP Roland finale) -> WON");
                        RecordResult("WON", 0);
                        _resetAtRealtime = Time.realtimeSinceStartup + 0.6f;
                        TransitionTo(State.ResetBetweenRuns);
                    }
                    return;
                }

                if (BattleObjectManager.instance != null)
                {
                    var enemies = BattleObjectManager.instance.GetAliveList(Faction.Enemy);
                    if (enemies != null)
                    {
                        int hpSum = 0;
                        for (int i = 0; i < enemies.Count; i++)
                        {
                            var e = enemies[i];
                            if (e != null && !e.IsDead())
                                hpSum += Mathf.Max(0, (int)e.hp);
                        }
                        _lastEnemyHp = hpSum;
                    }
                }
            }
            else
            {
                float nonBattleTimeout = (_stageId == 60004 || _stageId == 60007
                    || (_stageId >= 210005 && _stageId <= 210009))
                    ? 45f
                    : UiStateWatchdogSec;
                if (_nonBattleSinceRealtime < 0f)
                    _nonBattleSinceRealtime = Time.realtimeSinceStartup;
                else if (Time.realtimeSinceStartup - _nonBattleSinceRealtime > nonBattleTimeout)
                {
                    string diag = BuildWatchdogDiagnostics("in_battle_stalled");
                    AutoBattleLog.Write("[BENCH] WATCHDOG " + diag);
                    RecordResult("STALLED", _lastEnemyHp);
                    LogAndQuit("Battle/UI transition watchdog expired: " + diag);
                    return;
                }
            }

            if (sm == null) return;

            var uic = UI.UIController.Instance;
            var uiPhase = uic != null ? uic.CurrentUIPhase : UIPhase.DUMMY;
            bool battleSceneActive = GameSceneManager.Instance != null
                && GameSceneManager.Instance.battleScene != null
                && GameSceneManager.Instance.battleScene.gameObject.activeInHierarchy;

            // Check final victory / defeat once waves or floors are exhausted.
            bool noWavesLeft = sm.GetFrontAvailableWave() == null;
            bool noFloorsLeft = sm.GetFrontAvailableFloor() == null;
            if (_sawBattleActive && (noWavesLeft || noFloorsLeft) &&
                (uiPhase == UIPhase.BattleResult || uiPhase == UIPhase.Sephirah || uiPhase == UIPhase.Story
                 || uiPhase == UIPhase.Invitation
                 || sc.Phase == StageController.StagePhase.EndBattle2
                 || sc.battleState == StageController.BattleState.None))
            {
                if (!_lastWaveLogged)
                {
                    _lastWaveLogged = true;
                    bool won = noWavesLeft;
                    RecordResult(won ? "WON" : "LOST", won ? 0 : _lastEnemyHp);
                    _resetAtRealtime = Time.realtimeSinceStartup + 0.6f;
                    TransitionTo(State.ResetBetweenRuns);
                }
                return;
            }

            // Floor wipe / next wave (including multi-wave Realizations) / stalled BattleSetting -> debounced clean battle entry.
            if (!noWavesLeft && !noFloorsLeft && !inActiveBattle
                && (uiPhase == UIPhase.BattleSetting || sc.battleState == StageController.BattleState.Setting)
                && (sc.battleState == StageController.BattleState.Setting || !battleSceneActive)
                && Time.realtimeSinceStartup - _lastActionRealtime >= 2.0f)
            {
                var nextFloor = PickNextAvailableFloor(sm);
                if (nextFloor != SephirahType.None)
                {
                    _lastActionRealtime = Time.realtimeSinceStartup;
                    AutoBattleLog.Write("[BENCH] Deploying next floor: " + nextFloor + " (wave " + sc.CurrentWave + ")");
                    EnterBattleCleanly(sm, nextFloor, sc.CurrentWave);
                }
            }
        }

        private void UpdateResetBetweenRuns()
        {
            if (Time.realtimeSinceStartup < _resetAtRealtime) return;
            var uic = UI.UIController.Instance;
            if (uic != null && uic.CurrentUIPhase == UIPhase.BattleResult)
            {
                var panel = uic.GetUIPanel(UIPanelType.BattleResult) as UIBattleResultPanel;
                panel?.OnClickEndBattleButton();
                _resetAtRealtime = Time.realtimeSinceStartup + 0.8f;
                return;
            }
            var sc = StageController.Instance;
            if (sc != null)
            {
                try { sc.ClearBattle(); } catch { }
                try { sc.ClearResources(); } catch { }
            }
            if (GameSceneManager.Instance != null && uic != null && uic.CurrentUIPhase != UIPhase.Sephirah)
            {
                GameSceneManager.Instance.ActivateUIController(true);
                _resetAtRealtime = Time.realtimeSinceStartup + 0.8f;
                return;
            }
            if (GameSceneManager.Instance != null && GameSceneManager.Instance.battleScene != null
                && GameSceneManager.Instance.battleScene.gameObject.activeInHierarchy)
            {
                _resetAtRealtime = Time.realtimeSinceStartup + 0.4f;
                return;
            }
            TransitionTo(State.StartRun);
        }

        private void TransitionTo(State next)
        {
            _state = next;
            _stateEnteredRealtime = Time.realtimeSinceStartup;
            _nonBattleSinceRealtime = -1f;
        }

        private void EnterBattleCleanly(StageModel sm, SephirahType floor, int wave)
        {
            try
            {
                if (UIAlarmPopup.instance != null && UIAlarmPopup.instance.IsOpened())
                    UIAlarmPopup.instance.OnYesButton();
            }
            catch { }

            var sc = StageController.Instance;
            if (sc != null)
                sc.SetCurrentSephirah(floor);
            MarkFloorUnitsForBattle(sm, floor, wave);

            // BattleSceneRoot.StartBattleRoutine waits on UIBgScreenChangeAnim.endAnim == true.
            var bgAnim = SingletonBehavior<UIBgScreenChangeAnim>.Instance;
            if (bgAnim != null)
                bgAnim.endAnim = true;

            try
            {
                var uic = UI.UIController.Instance;
                if (uic != null && uic.CurrentUIPhase == UIPhase.BattleSetting)
                    (uic.GetUIPanel(UIPanelType.BattleSetting) as UIBattleSettingPanel)?.OnClose();
            }
            catch { }

            GlobalGameManager.Instance.LoadBattleScene();
        }

        private void MuteAllAudio()
        {
            try
            {
                AudioListener.volume = 0f;
                AudioListener.pause = true;
                var opt = GlobalGameManager.Instance?.CurrentOption;
                if (opt != null && (opt.soundVolume_all != 0 || opt.soundVolume_bgm != 0
                    || opt.soundVolume_effect != 0 || opt.soundVolume_voice != 0))
                {
                    // In-memory mute only; never call SaveOptionData.
                    opt.soundVolume_all = 0;
                    opt.soundVolume_bgm = 0;
                    opt.soundVolume_effect = 0;
                    opt.soundVolume_voice = 0;
                    UISoundManager.instance?.OnVolumeChanged(opt);
                    SingletonBehavior<BattleSoundManager>.Instance?.OnVolumeChanged(opt);
                    StoryManager.Instance?.OnVolumeChanged(opt);
                }
                GameOpeningController.Instance?.SetVolume(0f);
                SingletonBehavior<SoundEffectManager>.Instance?.SetVolume(0f);
            }
            catch { }
        }

        private static void MinimizeGameWindow()
        {
            try
            {
                uint pid = GetCurrentProcessId();
                EnumWindows((hwnd, _) =>
                {
                    GetWindowThreadProcessId(hwnd, out uint wpid);
                    if (wpid == pid && IsWindowVisible(hwnd) && !IsIconic(hwnd))
                    {
                        if (!ShowWindow(hwnd, SW_SHOWMINNOACTIVE))
                            ShowWindow(hwnd, SW_MINIMIZE);
                    }
                    return true;
                }, IntPtr.Zero);
            }
            catch { }
        }

        private string BuildWatchdogDiagnostics(string tag)
        {
            var ggm = GlobalGameManager.Instance;
            var sc = StageController.Instance;
            var sm = sc != null ? sc.GetStageModel() : null;
            var uic = UI.UIController.Instance;
            var bgAnim = SingletonBehavior<UIBgScreenChangeAnim>.Instance;
            int availFloors = sm != null && sm.GetAvailableFloorList() != null ? sm.GetAvailableFloorList().Count : -1;
            int addedUnits = 0;
            if (sc != null && sm != null)
            {
                var fm = sm.GetFloor(sc.CurrentFloor);
                var ul = fm != null ? fm.GetUnitBattleDataList() : null;
                if (ul != null)
                {
                    for (int i = 0; i < ul.Count; i++)
                        if (ul[i] != null && ul[i].IsAddedBattle) addedUnits++;
                }
            }
            bool battleSceneActive = GameSceneManager.Instance != null
                && GameSceneManager.Instance.battleScene != null
                && GameSceneManager.Instance.battleScene.gameObject.activeInHierarchy;
            bool storyActive = StoryRoot.Instance != null && StoryRoot.Instance.gameObject.activeInHierarchy;
            bool alarmOpen = UIAlarmPopup.instance != null && UIAlarmPopup.instance.IsOpened();
            float elapsed = Time.realtimeSinceStartup - (_state == State.InBattle && _nonBattleSinceRealtime >= 0f
                ? _nonBattleSinceRealtime : _stateEnteredRealtime);
            return tag
                + " state=" + _state
                + " elapsed=" + elapsed.ToString("0.0", CultureInfo.InvariantCulture) + "s"
                + " ggmInit=" + (ggm != null && ggm.Initalized)
                + " gamePlayInit=" + (ggm != null && ggm.GamePlayInitialized)
                + " platProc=" + (PlatformManager.Instance != null && PlatformManager.Instance.IsProccessing)
                + " titleEnabled=" + (UITitleController.Controller != null && UITitleController.Controller.IsEnabled)
                + " continue=" + _continueCalled + "/" + _continueOk + "/" + _continueFailed
                + " uiPhase=" + (uic != null ? uic.CurrentUIPhase.ToString() : "null")
                + " battleState=" + (sc != null ? sc.battleState.ToString() : "null")
                + " stagePhase=" + (sc != null ? sc.Phase.ToString() : "null")
                + " smNull=" + (sm == null)
                + " availFloors=" + availFloors
                + " addedUnits=" + addedUnits
                + " endAnim=" + (bgAnim != null ? bgAnim.endAnim.ToString() : "null")
                + " alarmOpen=" + alarmOpen
                + " storyActive=" + storyActive
                + " battleSceneActive=" + battleSceneActive
                + " sawBattleActive=" + _sawBattleActive;
        }

        private void DismissBlockingOverlays()
        {
            try
            {
                if (StoryRoot.Instance != null && StoryRoot.Instance.gameObject.activeInHierarchy)
                {
                    if (StoryRoot.Instance.storyManager != null)
                        StoryRoot.Instance.storyManager.blockClick = false;
                    StoryRoot.Instance.storyManager?.SkipAll();
                    StoryRoot.Instance.EndStory(true);
                }
                var bm = SingletonBehavior<BattleManagerUI>.Instance;
                if (bm != null)
                {
                    if (bm.ui_battleStory != null && bm.ui_battleStory.isRunning)
                    {
                        if (bm.ui_battleStory.storyManager != null)
                            bm.ui_battleStory.storyManager.blockClick = false;
                        bm.ui_battleStory.storyManager?.SkipAll();
                        bm.ui_battleStory.EndStory();
                    }
                    var summary = bm.ui_unitListInfoSummary;
                    if (summary != null && Time.realtimeSinceStartup - _lastEndSubmitRealtime > 1.5f)
                    {
                        if (summary.battleFinalEndUI != null && summary.battleFinalEndUI.gameObject.activeInHierarchy)
                        {
                            _lastEndSubmitRealtime = Time.realtimeSinceStartup;
                            summary.battleFinalEndUI.OnSubmit();
                        }
                        if (summary.battleFloorEndUI != null && summary.battleFloorEndUI.gameObject.activeInHierarchy)
                        {
                            _lastEndSubmitRealtime = Time.realtimeSinceStartup;
                            summary.battleFloorEndUI.OnSubmit();
                        }
                    }
                }
                if (UIAlarmPopup.instance != null && UIAlarmPopup.instance.IsOpened())
                {
                    UIAlarmPopup.instance.OnYesButton();
                }
            }
            catch { }
        }

        private SephirahType PickNextAvailableFloor(StageModel sm)
        {
            var avail = sm.GetAvailableFloorList();
            if (avail == null || avail.Count == 0) return SephirahType.None;
            for (int i = 0; i < _floorOrder.Count; i++)
            {
                var target = _floorOrder[i];
                for (int j = 0; j < avail.Count; j++)
                {
                    if (avail[j] != null && avail[j].Sephirah == target)
                        return target;
                }
            }
            var front = sm.GetFrontAvailableFloor();
            return front != null ? front.Sephirah : SephirahType.None;
        }

        private static void MarkFloorUnitsForBattle(StageModel sm, SephirahType floor, int waveNum)
        {
            var wave = sm.GetWave(waveNum);
            var floorModel = sm.GetFloor(floor);
            if (floorModel == null) return;
            var units = floorModel.GetUnitBattleDataList();
            if (units == null) return;
            // Final Head battle (60007): only Roland (index 0) deploys at Wave 1; Gebura & Binah spawn via stage script.
            if (sm.ClassInfo != null && sm.ClassInfo.id != null && sm.ClassInfo.id.id == 60007)
            {
                for (int i = 0; i < units.Count; i++)
                {
                    if (units[i] != null)
                        units[i].IsAddedBattle = (i == 0 && !units[i].isDead);
                }
                return;
            }
            // Creature/Realization XML leaves StageWaveInfo.availableNumber at its default 3;
            // vanilla LoR deploys all unlocked librarians on the floor (up to 5 at Lv5).
            int maxUnits = (sm.ClassInfo != null && sm.ClassInfo.stageType == StageType.Creature)
                ? units.Count
                : (wave != null ? wave.AvailableUnitNumber : 5);
            int added = 0;
            for (int i = 0; i < units.Count; i++)
            {
                var u = units[i];
                if (u == null) continue;
                if (!u.isDead && added < maxUnits)
                {
                    u.IsAddedBattle = true;
                    added++;
                }
                else
                {
                    u.IsAddedBattle = false;
                }
            }
        }

        private void RecordResult(string result, int enemyHpLeft)
        {
            float elapsed = Time.realtimeSinceStartup - _runStartRealtime;
            string floorsCsv = string.Join(",", _floorsUsed);
            string floorsJson = _floorsUsed.Count == 0
                ? ""
                : "\"" + string.Join("\",\"", _floorsUsed) + "\"";
            string line = "{\"run\":" + _currentRun
                + ",\"stage\":" + _stageId
                + ",\"result\":\"" + result + "\""
                + ",\"rounds\":" + _totalRounds
                + ",\"floors\":[" + floorsJson + "]"
                + ",\"enemy_hp_left\":" + enemyHpLeft
                + ",\"elapsed_sec\":" + elapsed.ToString("0.0", CultureInfo.InvariantCulture)
                + "}";
            AutoBattleLog.Write("[BENCH-RESULT] run=" + _currentRun + " stage=" + _stageId
                + " result=" + result + " rounds=" + _totalRounds
                + " floors=[" + floorsCsv + "] enemy_hp_left=" + enemyHpLeft
                + " elapsed=" + elapsed.ToString("0.0", CultureInfo.InvariantCulture) + "s");
            if (!string.IsNullOrEmpty(_resultPath))
            {
                try
                {
                    var dir = Path.GetDirectoryName(_resultPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    File.AppendAllText(_resultPath, line + Environment.NewLine);
                }
                catch (Exception ex)
                {
                    AutoBattleLog.Write("[BENCH] Failed to write result line: " + ex.Message);
                }
            }
        }

        private void LogAndQuit(string reason)
        {
            AutoBattleLog.Write("[BENCH] FATAL: " + reason);
            if (_currentRun >= 1 && !_lastWaveLogged)
            {
                _lastWaveLogged = true;
                RecordResult("FATAL", _lastEnemyHp);
            }
            _state = State.Done;
            Application.Quit();
        }

        private void ApplyInMemoryBenchOverrides()
        {
            if (_benchUnlockBinah && LibraryModel.Instance?.ClearInfo != null)
            {
                if (LibraryModel.Instance.ClearInfo.GetClearCount(50009) <= 0)
                {
                    LibraryModel.Instance.ClearInfo.AddClearCount(50009);
                    AutoBattleLog.Write("[BENCH] In-memory unlock applied: Binah (50009 cleared)");
                }
            }
            if (_benchUnlockBlackSilence && LibraryModel.Instance?.ClearInfo != null)
            {
                if (LibraryModel.Instance.ClearInfo.GetClearCount(60002) <= 0)
                    LibraryModel.Instance.ClearInfo.AddClearCount(60002);
                var keterPatron = LibraryModel.Instance.GetFloor(SephirahType.Keter)?.GetUnitDataList()?.Find(u => u != null && u.isSephirah);
                if (keterPatron != null)
                {
                    keterPatron.ResetForBlackSilence();
                    AutoBattleLog.Write("[BENCH] In-memory unlock applied: Black Silence (60002 cleared)");
                }
            }

            if (_benchFloorLevel > 0 && LibraryModel.Instance != null)
            {
                var levelField = typeof(LibraryFloorModel).GetField("_level", BindingFlags.Instance | BindingFlags.NonPublic);
                var unitListField = typeof(LibraryFloorModel).GetField("_unitDataList", BindingFlags.Instance | BindingFlags.NonPublic);
                for (int i = 0; i < _floorOrder.Count; i++)
                {
                    var fm = LibraryModel.Instance.GetFloor(_floorOrder[i]);
                    if (fm == null) continue;
                    int nextLevel = _benchFloorLevel;
                    if (levelField != null)
                        levelField.SetValue(fm, nextLevel);
                    fm.UpdateOpenedCount(nextLevel);
                    fm.SetTemporaryLevel(nextLevel);
                    var ulist = unitListField?.GetValue(fm) as List<UnitDataModel>;
                    if (ulist != null)
                    {
                        while (ulist.Count < 5 && nextLevel >= 5)
                        {
                            fm.AddNewUnit(false, ulist.Count);
                        }
                    }
                }
                AutoBattleLog.Write("[BENCH] In-memory floor level override applied: lv=" + _benchFloorLevel + " floors=" + _floorOrder.Count);
            }

            int booksGranted = 0;
            if (_benchGrantBooks.Count > 0 && BookInventoryModel.Instance != null)
            {
                for (int i = 0; i < _benchGrantBooks.Count; i++)
                {
                    int instId = _benchGrantBooks[i].Key;
                    int bookId = _benchGrantBooks[i].Value;
                    if (instId <= 0 || bookId <= 0) continue;
                    if (BookInventoryModel.Instance.GetBookByInstanceId(instId) != null) continue;
                    var bm = BookInventoryModel.Instance.CreateBook(new LorId(bookId));
                    if (bm != null)
                    {
                        bm.instanceId = instId;
                        booksGranted++;
                    }
                }
            }

            int cardsGranted = 0;
            if (_benchGrantCards.Count > 0 && InventoryModel.Instance != null)
            {
                for (int i = 0; i < _benchGrantCards.Count; i++)
                {
                    int cardId = _benchGrantCards[i].Key;
                    int count = _benchGrantCards[i].Value;
                    if (cardId <= 0 || count <= 0) continue;
                    InventoryModel.Instance.AddCard(new LorId(cardId), count);
                    cardsGranted += count;
                }
            }

            if (booksGranted > 0 || cardsGranted > 0)
            {
                AutoBattleLog.Write("[BENCH] In-memory gear grants applied: books=" + booksGranted + " cards=" + cardsGranted);
            }
        }

        private static void ParseBenchPairArray(
            string json,
            string arrayKey,
            string keyField,
            string valField,
            List<KeyValuePair<int, int>> dest)
        {
            dest.Clear();
            if (string.IsNullOrEmpty(json)) return;
            string token = "\"" + arrayKey + "\"";
            int idx = json.IndexOf(token, StringComparison.Ordinal);
            if (idx < 0) return;
            int start = json.IndexOf('[', idx + token.Length);
            if (start < 0) return;
            int depth = 0;
            int objStart = -1;
            for (int i = start; i < json.Length; i++)
            {
                char c = json[i];
                if (c == '{')
                {
                    if (depth == 1) objStart = i;
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 1 && objStart >= 0)
                    {
                        string obj = json.Substring(objStart, i - objStart + 1);
                        int k = BridgeBehaviour.ExtractJsonInt(obj, keyField, 0);
                        int v = BridgeBehaviour.ExtractJsonInt(obj, valField, 0);
                        if (k > 0 && v > 0)
                            dest.Add(new KeyValuePair<int, int>(k, v));
                        objStart = -1;
                    }
                }
                else if (c == '[')
                {
                    depth++;
                }
                else if (c == ']')
                {
                    depth--;
                    if (depth <= 0) break;
                }
            }
        }

        private static float ExtractJsonFloat(string json, string key, float def)
        {
            var pat = "\"" + key + "\":";
            int idx = json.IndexOf(pat, StringComparison.Ordinal);
            if (idx < 0) return def;
            int p = idx + pat.Length;
            while (p < json.Length && json[p] == ' ') p++;
            int start = p;
            if (p < json.Length && json[p] == '-') p++;
            while (p < json.Length && (char.IsDigit(json[p]) || json[p] == '.')) p++;
            return float.TryParse(json.Substring(start, p - start), NumberStyles.Float, CultureInfo.InvariantCulture, out float v)
                ? v
                : def;
        }
    }

    // Isolated so HarmonyLib is never loaded or JIT-ed outside bench mode.
    internal static class BenchSafetyPatches
    {
        private static bool _installed;
        private static Harmony _harmony;

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool Install(out string error)
        {
            error = null;
            if (_installed) return true;
            try
            {
                _harmony = new Harmony("com.ruinacompanion.benchsafety");
                var blockVoid = new HarmonyMethod(typeof(BenchSafetyPatches), nameof(BlockVoid));
                var blockBoolFalse = new HarmonyMethod(typeof(BenchSafetyPatches), nameof(BlockBoolFalse));
                var blockCallbackTrue = new HarmonyMethod(typeof(BenchSafetyPatches), nameof(BlockCallbackTrue));

                int count = 0;
                count += PatchRequired(typeof(SaveManager), "SavePlayData", new[] { typeof(int), typeof(bool) }, blockBoolFalse);
                count += PatchRequired(typeof(SaveManager), "SaveOptionData", new[] { typeof(OptionDataModel) }, blockVoid);
                count += PatchRequired(typeof(SaveManager), "SaveLatestData", new[] { typeof(LatestDataModel) }, blockVoid);
                count += PatchRequired(typeof(SaveManager), "SaveData", new[] { typeof(string), typeof(SaveData) }, blockBoolFalse);

                count += PatchRequired(typeof(PlatformManager), "SavePlayData", new[] { typeof(int), typeof(SaveData) }, blockVoid);
                count += PatchRequired(typeof(PlatformManager), "SaveData", new[] { typeof(string), typeof(SaveData) }, blockVoid);
                count += PatchRequired(typeof(PlatformManager), "UnlockAchievement", new[] { typeof(AchievementEnum) }, blockVoid);
                count += PatchRequired(typeof(PlatformManager), "UpdateTheLastAchievment", Type.EmptyTypes, blockVoid);

                count += PatchRequired(typeof(PlatformCore_steam), "SavePlayData", new[] { typeof(int), typeof(SaveData), typeof(Action<bool>) }, blockCallbackTrue);
                count += PatchRequired(typeof(PlatformCore_steam), "UnlockAchievement", new[] { typeof(AchievementEnum) }, blockVoid);

                count += PatchRequired(typeof(PlatformCore_default), "SavePlayData", new[] { typeof(int), typeof(SaveData), typeof(Action<bool>) }, blockCallbackTrue);
                count += PatchRequired(typeof(PlatformCore_default), "Save", new[] { typeof(string), typeof(SaveData), typeof(Action<bool>) }, blockCallbackTrue);

                count += PatchRequired(typeof(PlatformCore), "UpdateTheLastAchievement", Type.EmptyTypes, blockVoid);

                _installed = true;
                AutoBattleLog.Write("[BENCH] Harmony safety patches installed (" + count + " methods blocked: save writes + Steam achievements)");
                return true;
            }
            catch (Exception ex)
            {
                error = ex.ToString();
                return false;
            }
        }

        private static int PatchRequired(Type type, string methodName, Type[] argTypes, HarmonyMethod prefix)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var mi = type.GetMethod(methodName, flags, null, argTypes, null);
            if (mi == null)
                throw new MissingMethodException(type.FullName, methodName);
            _harmony.Patch(mi, prefix: prefix);
            return 1;
        }

        private static bool BlockVoid()
        {
            return false;
        }

        private static bool BlockBoolFalse(ref bool __result)
        {
            __result = false;
            return false;
        }

        private static bool BlockCallbackTrue(Action<bool> callback)
        {
            callback?.Invoke(true);
            return false;
        }
    }
}
