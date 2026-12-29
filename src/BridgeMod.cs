using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using GameSave;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Doorstop
{
    public static class Entrypoint
    {
        public static void Start()
        {
            RuinaCompanionBridge.BridgeHost.RegisterDoorstopBoot();
        }
    }
}

namespace RuinaCompanionBridge
{
    public class Initializer : ModInitializer
    {
        public override void OnInitializeMod()
        {
            AutoBattleLog.Write("ModInitializer.OnInitializeMod() invoked (WithMods=" + GlobalGameManager.WithMods + ")");
            BridgeHost.EnsureStarted();
        }
    }

    public static class BridgeHost
    {
        private static bool _started;
        private static bool _hookedScene;

        public static void RegisterDoorstopBoot()
        {
            try
            {
                AutoBattleLog.Write("[Doorstop] Entrypoint.Start() invoked");
                if (BenchRunner.TryInitFromEnv())
                    SaveManager.Instance?.SetSaveEnable(false);
                if (_hookedScene) return;
                _hookedScene = true;
                SceneManager.sceneLoaded += OnFirstSceneLoaded;
            }
            catch (Exception ex)
            {
                AutoBattleLog.Write("[Doorstop] RegisterDoorstopBoot error: " + ex);
            }
        }

        private static void OnFirstSceneLoaded(Scene scene, LoadSceneMode mode)
        {
            try
            {
                SceneManager.sceneLoaded -= OnFirstSceneLoaded;
                AutoBattleLog.Write("First Unity scene loaded (" + scene.name + "); booting BridgeHost (WithMods=" + GlobalGameManager.WithMods + ")");
                EnsureStarted();
            }
            catch (Exception ex)
            {
                AutoBattleLog.Write("OnFirstSceneLoaded error: " + ex);
            }
        }

        public static void EnsureStarted()
        {
            if (_started) return;
            _started = true;
            var go = new GameObject("RuinaCompanionBridgeHost");
            UnityEngine.Object.DontDestroyOnLoad(go);
            go.AddComponent<BridgeBehaviour>();
            go.AddComponent<SmartAutoBattle>();
            if (BenchRunner.TryInitFromEnv())
            {
                SaveManager.Instance?.SetSaveEnable(false);
                AttachBenchRunner(go);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void AttachBenchRunner(GameObject go)
        {
            go.AddComponent<BenchRunner>();
        }

        public static bool IsInActiveBattle()
        {
            var sc = StageController.Instance;
            if (sc == null || sc.State != StageController.StageState.Battle)
                return false;
            if (sc.GetStageModel() == null)
                return false;
            var gsm = GameSceneManager.Instance;
            if (gsm == null || gsm.battleScene == null || !gsm.battleScene.gameObject.activeInHierarchy)
                return false;
            if (sc.Phase == StageController.StagePhase.EndBattle || sc.Phase == StageController.StagePhase.EndBattle2)
                return false;
            return true;
        }
    }

    internal sealed class PendingRequest
    {
        public string Line;
        public ManualResetEventSlim Done = new ManualResetEventSlim(false);
        public string Response = "{\"ok\":false,\"error\":\"unhandled\"}";
    }

    public class BridgeBehaviour : MonoBehaviour
    {
        private const int Port = 47291;
        private readonly ConcurrentQueue<PendingRequest> _queue = new ConcurrentQueue<PendingRequest>();
        private TcpListener _listener;
        private Thread _thread;
        private volatile bool _running = true;

        private void Awake()
        {
            try
            {
                _listener = new TcpListener(IPAddress.Loopback, Port);
                _listener.Start();
                _thread = new Thread(AcceptLoop) { IsBackground = true, Name = "RuinaCompanionBridge" };
                _thread.Start();
                Debug.Log("[RuinaCompanionBridge] Listening on 127.0.0.1:" + Port);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[RuinaCompanionBridge] Failed to start listener: " + ex);
            }
        }

        private void OnDestroy()
        {
            _running = false;
            try { _listener?.Stop(); } catch { }
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                try
                {
                    var client = _listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(_ => HandleClient(client));
                }
                catch
                {
                    if (!_running) break;
                    Thread.Sleep(100);
                }
            }
        }

        private void HandleClient(TcpClient client)
        {
            try
            {
                using (client)
                using (var stream = client.GetStream())
                using (var reader = new StreamReader(stream, Encoding.UTF8))
                using (var writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = true })
                {
                    string line;
                    while (_running && (line = reader.ReadLine()) != null)
                    {
                        var req = new PendingRequest { Line = line };
                        _queue.Enqueue(req);
                        if (!req.Done.Wait(TimeSpan.FromSeconds(5)))
                        {
                            writer.WriteLine("{\"ok\":false,\"error\":\"main_thread_timeout\"}");
                        }
                        else
                        {
                            writer.WriteLine(req.Response);
                        }
                    }
                }
            }
            catch { }
        }

        private void Update()
        {
            int budget = 8;
            while (budget-- > 0 && _queue.TryDequeue(out var req))
            {
                try
                {
                    req.Response = DispatchOnMainThread(req.Line);
                }
                catch (Exception ex)
                {
                    AutoBattleLog.Write("Bridge dispatch error: " + ex);
                    req.Response = "{\"ok\":false,\"error\":\"" + EscapeJson(ex.Message) + "\"}";
                }
                finally
                {
                    req.Done.Set();
                }
            }
        }

        public const string BridgeVersion = "1.2.0";

        private string DispatchOnMainThread(string line)
        {
            var cmd = ExtractJsonString(line, "cmd");
            if (cmd == "ping")
            {
                return "{\"ok\":true,\"version\":\"" + BridgeVersion + "\",\"bridge_version\":\"" + BridgeVersion + "\"}";
            }
            if (cmd == "status")
            {
                return BuildStatusJson();
            }
            if (cmd == "apply_squad" || cmd == "apply_squads")
            {
                return ApplySquadFromJson(line);
            }
            return "{\"ok\":false,\"error\":\"unknown_cmd\"}";
        }

        private static string BuildStatusJson()
        {
            var sb = new StringBuilder(1024);
            sb.Append("{\"ok\":true,\"bridge_version\":\"").Append(BridgeVersion).Append('"');
            var sc = StageController.Instance;
            var stageModel = sc != null ? sc.GetStageModel() : null;
            bool inBattle = BridgeHost.IsInActiveBattle();
            bool gameReady = GlobalGameManager.Instance != null && GlobalGameManager.Instance.GamePlayInitialized;
            sb.Append(",\"game_ready\":").Append(gameReady ? "true" : "false");
            sb.Append(",\"in_battle\":").Append(inBattle ? "true" : "false");

            if (inBattle && stageModel != null && stageModel.ClassInfo != null)
            {
                var info = stageModel.ClassInfo;
                sb.Append(",\"stage_id\":").Append(info.id != null ? info.id.id : 0);
                sb.Append(",\"stage_name\":\"").Append(EscapeJson(info.stageName ?? "")).Append("\"");
                sb.Append(",\"wave\":").Append(sc.CurrentWave);
                sb.Append(",\"round\":").Append(sc.RoundTurn);
                sb.Append(",\"floor\":").Append((int)sc.CurrentFloor);
            }
            else
            {
                sb.Append(",\"stage_id\":0,\"stage_name\":\"\",\"wave\":0,\"round\":0,\"floor\":0");
            }

            sb.Append(",\"units\":[");
            if (inBattle && BattleObjectManager.instance != null)
            {
                var list = BattleObjectManager.instance.GetList();
                bool first = true;
                for (int i = 0; i < list.Count; i++)
                {
                    var u = list[i];
                    if (u == null) continue;
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append('{');
                    sb.Append("\"name\":\"").Append(EscapeJson(u.UnitData?.unitData?.name ?? ("Unit " + u.index))).Append('"');
                    sb.Append(",\"is_ally\":").Append(u.faction == Faction.Player ? "true" : "false");
                    sb.Append(",\"hp\":").Append((int)u.hp);
                    sb.Append(",\"max_hp\":").Append(u.MaxHp);
                    sb.Append(",\"bp\":").Append(u.breakDetail != null ? u.breakDetail.breakGauge : 0);
                    sb.Append(",\"max_bp\":").Append(u.MaxBreakLife);
                    sb.Append(",\"light\":").Append(u.PlayPoint);
                    sb.Append(",\"max_light\":").Append(u.MaxPlayPoint);
                    sb.Append(",\"emotion\":").Append(u.emotionDetail != null ? u.emotionDetail.EmotionLevel : 0);
                    int speedDice = u.speedDiceResult != null ? u.speedDiceResult.Count : 0;
                    sb.Append(",\"speed_dice\":").Append(speedDice);
                    sb.Append('}');
                }
            }
            sb.Append("]}");
            return sb.ToString();
        }

        internal static string ApplySquadFromJson(string json)
        {
            if (GlobalGameManager.Instance == null || !GlobalGameManager.Instance.GamePlayInitialized)
            {
                return "{\"ok\":false,\"error\":\"not_loaded_into_library\"}";
            }
            if (BridgeHost.IsInActiveBattle())
            {
                return "{\"ok\":false,\"error\":\"cannot_apply_during_active_battle\"}";
            }
            if (LibraryModel.Instance == null || BookInventoryModel.Instance == null
                || InventoryModel.Instance == null || ItemXmlDataList.instance == null)
            {
                return "{\"ok\":false,\"error\":\"inventory_not_ready\"}";
            }

            bool allowBorrow = ExtractJsonBool(json, "allow_borrow", false);
            int saveSlot = ExtractJsonInt(json, "save_slot", 1);
            if (saveSlot < 1 || saveSlot > 3) saveSlot = 1;

            var squadPayloads = ExtractArrayObjects(json, "squads");
            if (squadPayloads.Count == 0)
                squadPayloads.Add(json);

            var targetFloors = new HashSet<SephirahType>();
            var parsedSquads = new List<KeyValuePair<LibraryFloorModel, List<string>>>();
            foreach (var sqJson in squadPayloads)
            {
                int seph = ExtractJsonInt(sqJson, "sephirah", 10);
                if (!Enum.IsDefined(typeof(SephirahType), seph))
                    return "{\"ok\":false,\"error\":\"unknown_sephirah\"}";
                var sephType = (SephirahType)seph;
                var floor = LibraryModel.Instance.GetFloor(sephType);
                if (floor == null)
                    return "{\"ok\":false,\"error\":\"floor_not_found\"}";
                targetFloors.Add(sephType);
                parsedSquads.Add(new KeyValuePair<LibraryFloorModel, List<string>>(
                    floor, ExtractArrayObjects(sqJson, "librarians")));
            }

            var allBooks = BookInventoryModel.Instance.GetBookListAll();
            var allOpenedFloors = LibraryModel.Instance.GetOpenedFloorList();
            var targetBooks = new HashSet<BookModel>();

            // Initialize passive-succession reservedData once upfront before Pass 1 mutates any donors/books.
            if (allBooks != null)
            {
                for (int bi = 0; bi < allBooks.Count; bi++)
                    EnsureBookReservedInit(allBooks[bi]);
            }
            if (allOpenedFloors != null)
            {
                for (int fi = 0; fi < allOpenedFloors.Count; fi++)
                {
                    var flUnits = allOpenedFloors[fi]?.GetUnitDataList();
                    if (flUnits == null) continue;
                    for (int ui = 0; ui < flUnits.Count; ui++)
                    {
                        var fu = flUnits[ui];
                        if (fu == null) continue;
                        EnsureBookReservedInit(fu.bookItem);
                        EnsureBookReservedInit(fu.defaultBook);
                    }
                }
            }

            // Pass 1: Release target floors' current decks & vacate any borrowed Key Pages / donor books from other owners
            foreach (var sq in parsedSquads)
            {
                var units = sq.Key.GetUnitDataList();
                if (units == null) continue;
                foreach (var lb in sq.Value)
                {
                    int unitIdx = ExtractJsonInt(lb, "unit_index", -1);
                    if (unitIdx < 0 || unitIdx >= units.Count) continue;
                    var targetUnit = units[unitIdx];
                    if (targetUnit == null || targetUnit.IsLockUnit()) continue;
                    EnsureBookReservedInit(targetUnit.bookItem);
                    EnsureBookReservedInit(targetUnit.defaultBook);
                    if (targetUnit.bookItem != null && !targetUnit.bookItem.IsLockByBluePrimary())
                    {
                        if (!targetUnit.bookItem.IsFixedDeck())
                        {
                            if (targetUnit.bookItem.IsMultiDeck())
                                targetUnit.bookItem.EmptyDeckToInventoryAll();
                            else
                                targetUnit.bookItem.EmptyDeckToInventory();
                        }
                        int nextInst = ExtractJsonInt(lb, "key_page_instance_id", -1);
                        if (targetUnit.bookItem.GetMaxPassiveCost() <= 0
                            || (!targetUnit.IsChangeItemLock() && nextInst > 0 && targetUnit.bookItem.instanceId != nextInst))
                        {
                            ClearBookDonors(targetUnit.bookItem);
                        }
                    }

                    bool targetLockedByBlue = targetUnit.bookItem != null && targetUnit.bookItem.IsLockByBluePrimary();
                    if (!targetUnit.IsChangeItemLock() && !targetLockedByBlue)
                    {
                        int bookInstId = ExtractJsonInt(lb, "key_page_instance_id", -1);
                        if (bookInstId > 0)
                        {
                            var reqBook = BookInventoryModel.Instance.GetBookByInstanceId(bookInstId);
                            bool redMistViolation = reqBook != null && reqBook.ClassInfo?.id != null
                                && reqBook.ClassInfo.id.id == 250022 && !targetUnit.IsGebura();
                            if (reqBook != null && !reqBook.IsFixedDeck() && !reqBook.IsLockByBluePrimary() && !redMistViolation)
                            {
                                targetBooks.Add(reqBook);
                                VacateOwnedBook(reqBook, targetUnit, allBooks);
                            }
                        }
                    }

                    foreach (int dInst in ExtractIntArray(lb, "donor_instances"))
                    {
                        var donorBook = BookInventoryModel.Instance.GetBookByInstanceId(dInst);
                        if (donorBook != null && !donorBook.IsLockByBluePrimary())
                            VacateOwnedBook(donorBook, targetUnit, allBooks);
                    }
                }
            }

            // Scrub stale Ch.1-2 passive donor locks on all owned books if passive attribution is still locked
            if (allBooks != null)
            {
                for (int bi = 0; bi < allBooks.Count; bi++)
                {
                    var bk = allBooks[bi];
                    if (bk != null && bk.GetMaxPassiveCost() <= 0
                        && ((bk.GetEquipedBookList(true)?.Count ?? 0) > 0
                            || (bk.GetEquipedBookList(false)?.Count ?? 0) > 0))
                    {
                        ClearBookDonors(bk);
                    }
                }
            }

            int applied = 0;
            int appliedPassives = 0;
            int requestedPassives = 0;
            var passiveDiag = new List<string>();
            var resolvedUnits = new List<KeyValuePair<string, BookModel>>();

            // Pass 2a: Equip target Key Pages & apply live passive succession
            foreach (var sq in parsedSquads)
            {
                var units = sq.Key.GetUnitDataList();
                if (units == null) continue;
                foreach (var lb in sq.Value)
                {
                    int unitIdx = ExtractJsonInt(lb, "unit_index", -1);
                    int bookInstId = ExtractJsonInt(lb, "key_page_instance_id", -1);
                    if (unitIdx < 0 || unitIdx >= units.Count) continue;

                    var unit = units[unitIdx];
                    if (unit == null || unit.IsLockUnit()) continue;
                    BookModel book;
                    if (unit.IsChangeItemLock())
                    {
                        book = unit.bookItem;
                    }
                    else
                    {
                        book = bookInstId > 0
                            ? BookInventoryModel.Instance.GetBookByInstanceId(bookInstId)
                            : unit.bookItem;

                        if (book != null && unit.bookItem != book)
                        {
                            bool redMistViolation = book.ClassInfo?.id != null && book.ClassInfo.id.id == 250022 && !unit.IsGebura();
                            bool currentLockedBlue = unit.bookItem != null && unit.bookItem.IsLockByBluePrimary();
                            if (redMistViolation || book.IsFixedDeck() || book.IsLockByBluePrimary() || currentLockedBlue)
                            {
                                AutoBattleLog.Write("ApplySquadFromJson skipped illegal/fixed equip of book " + (book.ClassInfo?.id?.id ?? 0) + " onto unit " + unitIdx);
                                book = unit.bookItem;
                            }
                            else
                            {
                                unit.EquipBook(book, false, true);
                            }
                        }
                    }

                    if (book == null || book.IsLockByBluePrimary()) continue;
                    resolvedUnits.Add(new KeyValuePair<string, BookModel>(lb, book));

                    var donorInsts = ExtractIntArray(lb, "donor_instances");
                    var passiveIds = ExtractIntArray(lb, "passive_ids");
                    requestedPassives += passiveIds.Count;
                    try
                    {
                        // LoR's ReleaseAllEquipedPassiveBooks(false) internally calls UnEquipGivePassiveBook(donor, true),
                        // leaving reservedData.equipedBookIdListInPassive full (4/4). Clear both reserved & origin lists.
                        ClearBookDonors(book);
                        int maxPassiveCost = book.GetMaxPassiveCost();
                        if (maxPassiveCost > 0 && donorInsts.Count > 0)
                        {
                            var donorPassives = new List<PassiveModel>();
                            int donorsBound = 0;
                            foreach (int dInst in donorInsts)
                            {
                                var donor = BookInventoryModel.Instance.GetBookByInstanceId(dInst);
                                if (donor == null || donor == book || donor.IsLockByBluePrimary()) continue;
                                if (allBooks != null)
                                {
                                    for (int bi = 0; bi < allBooks.Count; bi++)
                                    {
                                        var other = allBooks[bi];
                                        if (other == null || other == book || other.IsLockByBluePrimary()) continue;
                                        var eqRes = other.GetEquipedBookList(false);
                                        if (eqRes != null && eqRes.Contains(donor))
                                            other.UnEquipGivePassiveBook(donor, false);
                                        var eqOrig = other.GetEquipedBookList(true);
                                        if (eqOrig != null && eqOrig.Contains(donor))
                                            other.UnEquipGivePassiveBook(donor, true);
                                    }
                                }
                                if (book.EquipGivePassiveBook(donor))
                                {
                                    donorsBound++;
                                    var dplist = donor.GetPassiveModelList();
                                    if (dplist != null)
                                    {
                                        for (int pi = 0; pi < dplist.Count; pi++)
                                        {
                                            var dp = dplist[pi];
                                            if (dp != null && dp.originpassive != null
                                                && dp.originpassive.id.id != 9999999
                                                && dp.originpassive.CanGivePassive)
                                            {
                                                donorPassives.Add(dp);
                                            }
                                        }
                                    }
                                }
                            }
                            var recvSlots = book.GetPassiveModelList();
                            int openSlots = 0;
                            if (recvSlots != null)
                            {
                                for (int ri = 0; ri < recvSlots.Count; ri++)
                                {
                                    if (!IsPassiveSlotOccupied(recvSlots[ri]))
                                        openSlots++;
                                }
                            }
                            int unitApplied = 0;
                            if (passiveIds.Count > 0 && donorPassives.Count > 0 && recvSlots != null)
                            {
                                int slotIdx = 0;
                                foreach (int pid in passiveIds)
                                {
                                    bool alreadyPresent = false;
                                    for (int ri = 0; ri < recvSlots.Count; ri++)
                                    {
                                        var rs = recvSlots[ri];
                                        if (rs == null) continue;
                                        if ((rs.originpassive != null && rs.originpassive.id.id == pid)
                                            || (rs.reservedData?.currentpassive != null && rs.reservedData.currentpassive.id.id == pid))
                                        {
                                            alreadyPresent = true;
                                            break;
                                        }
                                    }
                                    if (alreadyPresent) continue;
                                    var src = donorPassives.Find(p => p.originpassive != null && p.originpassive.id.id == pid);
                                    if (src == null) continue;
                                    while (slotIdx < recvSlots.Count && IsPassiveSlotOccupied(recvSlots[slotIdx]))
                                        slotIdx++;
                                    if (slotIdx < recvSlots.Count)
                                    {
                                        book.ChangePassive(recvSlots[slotIdx], src);
                                        slotIdx++;
                                        appliedPassives++;
                                        unitApplied++;
                                    }
                                }
                            }
                            if (passiveIds.Count > 0 && unitApplied == 0)
                            {
                                passiveDiag.Add(
                                    "inst=" + book.instanceId
                                    + " req=" + passiveIds.Count
                                    + " donors=" + donorsBound + "/" + donorInsts.Count
                                    + " donorPassives=" + donorPassives.Count
                                    + " openSlots=" + openSlots + "/" + (recvSlots?.Count ?? 0)
                                    + " maxCost=" + maxPassiveCost);
                            }
                        }
                        else if (passiveIds.Count > 0)
                        {
                            passiveDiag.Add(
                                "inst=" + book.instanceId
                                + " req=" + passiveIds.Count
                                + " donors=" + donorInsts.Count
                                + " maxCost=" + maxPassiveCost);
                        }
                    }
                    catch (Exception pex)
                    {
                        Debug.LogWarning("[RuinaCompanionBridge] Passive succession warning: " + pex);
                        AutoBattleLog.Write("Passive succession warning: " + pex);
                    }
                }
            }

            // Commit reserved passive state to originData across all books & sort target passives
            if (allBooks != null)
            {
                for (int bi = 0; bi < allBooks.Count; bi++)
                    allBooks[bi]?.ApplyPassiveSuccession();
            }
            foreach (var entry in resolvedUnits)
            {
                try { entry.Value.SortPassive(); } catch { }
            }

            // Pass 2b: Equip 9-card decks after passive succession has returned any donor-emptied cards
            foreach (var entry in resolvedUnits)
            {
                string lb = entry.Key;
                BookModel book = entry.Value;
                if (book.IsFixedDeck() || book.IsDeckLocked() || book.IsLockByBluePrimary())
                {
                    applied++;
                    continue;
                }
                var cardIds = ExtractIntArray(lb, "card_ids");
                var cardPkgs = ExtractStringArray(lb, "card_pkgs");
                if (cardIds.Count == 9)
                {
                    if (book.IsMultiDeck() && book.GetCurrentDeckIndex() != 0)
                        book.ChangeDeck(0);
                    book.EmptyDeckToInventory();
                    for (int ci = 0; ci < cardIds.Count; ci++)
                    {
                        if (cardIds[ci] <= 0) continue;
                        string pkg = ci < cardPkgs.Count ? cardPkgs[ci] : "";
                        var lorId = string.IsNullOrEmpty(pkg) ? new LorId(cardIds[ci]) : new LorId(pkg, cardIds[ci]);
                        if (ItemXmlDataList.instance.GetCardItem(lorId, true) == null)
                        {
                            AutoBattleLog.Write("ApplySquad: skipped unknown card id " + lorId);
                            continue;
                        }
                        var eqState = book.AddCardFromInventoryToCurrentDeck(lorId);
                        if (eqState == CardEquipState.LackOfCards && allowBorrow)
                        {
                            bool freed = false;
                            // 1. Scan unequipped books first so idle-floor gear stays intact if unequipped copies exist
                            if (allBooks != null)
                            {
                                for (int bi = 0; bi < allBooks.Count && !freed; bi++)
                                {
                                    var ub = allBooks[bi];
                                    if (ub != null && ub != book && ub.owner == null && !targetBooks.Contains(ub)
                                        && !ub.IsFixedDeck() && !ub.IsLockByBluePrimary()
                                        && !(ub.IsMultiDeck() && ub.GetCurrentDeckIndex() != 0)
                                        && ub.MoveCardFromCurrentDeckToInventory(lorId))
                                    {
                                        freed = true;
                                    }
                                }
                            }
                            // 2. Scan non-participating idle floors' equipped books, or stage-locked units on target floors
                            if (!freed && allOpenedFloors != null)
                            {
                                for (int fi = 0; fi < allOpenedFloors.Count && !freed; fi++)
                                {
                                    var idleFloor = allOpenedFloors[fi];
                                    if (idleFloor == null) continue;
                                    bool isTargetFloor = targetFloors.Contains(idleFloor.Sephirah);
                                    var idleUnits = idleFloor.GetUnitDataList();
                                    for (int ui = 0; ui < idleUnits.Count && !freed; ui++)
                                    {
                                        var idleUnit = idleUnits[ui];
                                        if (idleUnit == null || (isTargetFloor && !idleUnit.IsLockUnit())) continue;
                                        var idleBook = idleUnit.bookItem;
                                        if (idleBook != null && idleBook != book && !targetBooks.Contains(idleBook)
                                            && !idleBook.IsFixedDeck() && !idleBook.IsLockByBluePrimary()
                                            && !(idleBook.IsMultiDeck() && idleBook.GetCurrentDeckIndex() != 0)
                                            && idleBook.MoveCardFromCurrentDeckToInventory(lorId))
                                            freed = true;
                                    }
                                }
                            }
                            if (freed)
                                book.AddCardFromInventoryToCurrentDeck(lorId);
                        }
                    }
                    int unitIdx = ExtractJsonInt(lb, "unit_index", -1);
                    int equippedCount = book.GetCardListFromCurrentDeck()?.Count ?? 0;
                    if (cardIds.Count == 9 && equippedCount < 9)
                    {
                        AutoBattleLog.Write(
                            "ApplySquadFromJson warning: book " + (book.ClassInfo?.id?.id ?? 0)
                            + " on unit " + unitIdx + " equipped " + equippedCount + "/9 cards");
                    }
                    // Purple Tear (MultiDeck): populate stance decks 1..3 from extra_decks if provided, then return to deck 0.
                    if (book.IsMultiDeck())
                    {
                        var extraDecks = ExtractArrayObjects(lb, "extra_decks");
                        for (int di = 0; di < extraDecks.Count && di < 3; di++)
                        {
                            var eIds = ExtractIntArray(extraDecks[di], "card_ids");
                            var ePkgs = ExtractStringArray(extraDecks[di], "card_pkgs");
                            if (eIds.Count != 9) continue;
                            book.ChangeDeck(di + 1);
                            book.EmptyDeckToInventory();
                            for (int ci = 0; ci < eIds.Count; ci++)
                            {
                                if (eIds[ci] <= 0) continue;
                                string pkg = ci < ePkgs.Count ? ePkgs[ci] : "";
                                var lorId = string.IsNullOrEmpty(pkg) ? new LorId(eIds[ci]) : new LorId(pkg, eIds[ci]);
                                if (ItemXmlDataList.instance.GetCardItem(lorId, true) != null)
                                {
                                    var eqState = book.AddCardFromInventoryToCurrentDeck(lorId);
                                    if (eqState == CardEquipState.LackOfCards && allowBorrow)
                                    {
                                        bool freed = false;
                                        if (allBooks != null)
                                        {
                                            for (int bi = 0; bi < allBooks.Count && !freed; bi++)
                                            {
                                                var ub = allBooks[bi];
                                                if (ub != null && ub != book && ub.owner == null && !targetBooks.Contains(ub)
                                                    && !ub.IsFixedDeck() && !ub.IsLockByBluePrimary()
                                                    && !(ub.IsMultiDeck() && ub.GetCurrentDeckIndex() != 0)
                                                    && ub.MoveCardFromCurrentDeckToInventory(lorId))
                                                    freed = true;
                                            }
                                        }
                                        if (!freed && allOpenedFloors != null)
                                        {
                                            for (int fi = 0; fi < allOpenedFloors.Count && !freed; fi++)
                                            {
                                                var idleFloor = allOpenedFloors[fi];
                                                if (idleFloor == null) continue;
                                                bool isTargetFloor = targetFloors.Contains(idleFloor.Sephirah);
                                                var idleUnits = idleFloor.GetUnitDataList();
                                                for (int ui = 0; ui < idleUnits.Count && !freed; ui++)
                                                {
                                                    var idleUnit = idleUnits[ui];
                                                    if (idleUnit == null || (isTargetFloor && !idleUnit.IsLockUnit())) continue;
                                                    var idleBook = idleUnit.bookItem;
                                                    if (idleBook != null && idleBook != book && !targetBooks.Contains(idleBook)
                                                        && !idleBook.IsFixedDeck() && !idleBook.IsLockByBluePrimary()
                                                        && !(idleBook.IsMultiDeck() && idleBook.GetCurrentDeckIndex() != 0)
                                                        && idleBook.MoveCardFromCurrentDeckToInventory(lorId))
                                                        freed = true;
                                                }
                                            }
                                        }
                                        if (freed)
                                            book.AddCardFromInventoryToCurrentDeck(lorId);
                                    }
                                }
                            }
                            int stanceCount = book.GetCardListFromCurrentDeck()?.Count ?? 0;
                            if (stanceCount < 9)
                            {
                                AutoBattleLog.Write(
                                    "ApplySquadFromJson warning: Purple Tear stance " + (di + 1)
                                    + " on unit " + unitIdx + " equipped " + stanceCount + "/9 cards");
                            }
                        }
                        book.ChangeDeck(0);
                    }
                }
                applied++;
            }

            try
            {
                var uic = UI.UIController.Instance;
                if (uic != null)
                {
                    (uic.GetUIPanel(UI.UIPanelType.LibrarianInfo) as UI.UILibrarianInfoPanel)?.UpdatePanel();
                    if (uic.CurrentUIPhase == UI.UIPhase.BattleSetting)
                        (uic.GetUIPanel(UI.UIPanelType.BattleSetting) as UI.UIBattleSettingPanel)?.SetCurrentSephirahButton();
                }
            }
            catch { }

            if (!BenchRunner.IsActive)
            {
                try
                {
                    SaveManager.Instance?.SavePlayData(saveSlot, false);
                }
                catch (Exception ex)
                {
                    AutoBattleLog.Write("ApplySquadFromJson SavePlayData warning: " + ex.Message);
                }
            }

            AutoBattleLog.Write("ApplySquadFromJson applied=" + applied + " passives=" + appliedPassives + " floors=" + parsedSquads.Count + " slot=" + saveSlot);
            if (requestedPassives > 0 && appliedPassives == 0)
            {
                AutoBattleLog.Write("ApplySquadFromJson passive warning: requested=" + requestedPassives + " applied=0 | " + string.Join("; ", passiveDiag));
            }
            return "{\"ok\":true,\"applied\":" + applied + "}";
        }

        private static void EnsureBookReservedInit(BookModel book)
        {
            if (book == null) return;
            book.InitReservedDataForPassiveSuccession();
            var plist = book.GetPassiveModelList();
            if (plist != null)
            {
                for (int pi = 0; pi < plist.Count; pi++)
                    plist[pi]?.InitReservedData();
            }
        }

        private static void ClearBookDonors(BookModel book)
        {
            if (book == null) return;
            var toDetach = new HashSet<BookModel>();
            var eqRes = book.GetEquipedBookList(false);
            if (eqRes != null)
            {
                for (int i = 0; i < eqRes.Count; i++)
                    if (eqRes[i] != null) toDetach.Add(eqRes[i]);
            }
            var eqOrig = book.GetEquipedBookList(true);
            if (eqOrig != null)
            {
                for (int i = 0; i < eqOrig.Count; i++)
                    if (eqOrig[i] != null) toDetach.Add(eqOrig[i]);
            }
            foreach (var donor in toDetach)
            {
                if (donor == null) continue;
                book.UnEquipGivePassiveBook(donor, false);
                book.UnEquipGivePassiveBook(donor, true);
            }
            var plist = book.GetPassiveModelList();
            if (plist != null)
            {
                for (int i = 0; i < plist.Count; i++)
                {
                    var pm = plist[i];
                    if (pm == null) continue;
                    bool isInnate = pm.originpassive != null && pm.originpassive.id != null && pm.originpassive.id.id != 9999999;
                    if (!isInnate)
                    {
                        if (pm.IsReceivedSuccessionPassive)
                            book.ReleasePassive(pm, false);
                        if (pm.reservedData != null && pm.originpassive != null)
                        {
                            pm.reservedData.currentpassive = pm.originpassive;
                            pm.reservedData.receivepassivebookId = book.instanceId;
                        }
                    }
                }
            }
        }

        private static bool IsPassiveSlotOccupied(PassiveModel slot)
        {
            if (slot == null) return true;
            if (slot.originpassive != null && slot.originpassive.id != null && slot.originpassive.id.id != 9999999) return true;
            if (slot.reservedData != null && slot.reservedData.currentpassive != null
                && slot.reservedData.currentpassive.id != null && slot.reservedData.currentpassive.id.id != 9999999)
                return true;
            return false;
        }

        private static void VacateOwnedBook(BookModel book, UnitDataModel exceptOwner, List<BookModel> allBooks)
        {
            if (book == null || book.IsLockByBluePrimary()) return;
            if (book.owner != null && book.owner != exceptOwner)
            {
                var prevOwner = book.owner;
                if (prevOwner.IsChangeItemLock() || book.IsFixedDeck())
                    return;
                if (book.IsMultiDeck())
                    book.EmptyDeckToInventoryAll();
                else
                    book.EmptyDeckToInventory();
                ClearBookDonors(book);
                var fallback = prevOwner.defaultBook != null && prevOwner.defaultBook != book
                    ? prevOwner.defaultBook
                    : null;
                if (fallback != null)
                    prevOwner.EquipBook(fallback, false, true);
            }
            if (allBooks != null && book.IsEquipedPassiveBook())
            {
                for (int i = 0; i < allBooks.Count; i++)
                {
                    var other = allBooks[i];
                    if (other == null || other == book || other.IsLockByBluePrimary()) continue;
                    var eqRes = other.GetEquipedBookList(false);
                    if (eqRes != null && eqRes.Contains(book))
                        other.UnEquipGivePassiveBook(book, false);
                    var eqOrig = other.GetEquipedBookList(true);
                    if (eqOrig != null && eqOrig.Contains(book))
                        other.UnEquipGivePassiveBook(book, true);
                }
            }
        }

        // Minimal, allocation-light JSON helpers for fixed bridge protocol
        private static string EscapeJson(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\r", "").Replace("\n", " ");
        }

        internal static string ExtractJsonString(string json, string key)
        {
            var pat = "\"" + key + "\":";
            int idx = json.IndexOf(pat, StringComparison.Ordinal);
            if (idx < 0) return "";
            int p = idx + pat.Length;
            while (p < json.Length && (json[p] == ' ' || json[p] == '\t' || json[p] == '\r' || json[p] == '\n')) p++;
            if (p >= json.Length || json[p] != '"') return "";
            int start = p + 1;
            int end = json.IndexOf('"', start);
            return end > start ? json.Substring(start, end - start) : "";
        }

        internal static bool ExtractJsonBool(string json, string key, bool def)
        {
            var pat = "\"" + key + "\":";
            int idx = json.IndexOf(pat, StringComparison.Ordinal);
            if (idx < 0) return def;
            int p = idx + pat.Length;
            while (p < json.Length && json[p] == ' ') p++;
            if (p + 4 <= json.Length && string.Compare(json, p, "true", 0, 4, StringComparison.OrdinalIgnoreCase) == 0)
                return true;
            if (p + 5 <= json.Length && string.Compare(json, p, "false", 0, 5, StringComparison.OrdinalIgnoreCase) == 0)
                return false;
            return def;
        }

        internal static int ExtractJsonInt(string json, string key, int def)
        {
            var pat = "\"" + key + "\":";
            int idx = json.IndexOf(pat, StringComparison.Ordinal);
            if (idx < 0) return def;
            int p = idx + pat.Length;
            while (p < json.Length && json[p] == ' ') p++;
            int start = p;
            if (p < json.Length && json[p] == '-') p++;
            while (p < json.Length && char.IsDigit(json[p])) p++;
            return int.TryParse(json.Substring(start, p - start), out int v) ? v : def;
        }

        internal static List<int> ExtractIntArray(string json, string key)
        {
            var res = new List<int>();
            var pat = "\"" + key + "\":";
            int idx = json.IndexOf(pat, StringComparison.Ordinal);
            if (idx < 0) return res;
            int p = idx + pat.Length;
            while (p < json.Length && (json[p] == ' ' || json[p] == '\t' || json[p] == '\r' || json[p] == '\n')) p++;
            if (p >= json.Length || json[p] != '[') return res;
            p++;
            int end = json.IndexOf(']', p);
            if (end <= p) return res;
            var slice = json.Substring(p, end - p);
            foreach (var part in slice.Split(','))
            {
                if (int.TryParse(part.Trim(), out int v)) res.Add(v);
            }
            return res;
        }

        private static List<string> ExtractStringArray(string json, string key)
        {
            var res = new List<string>();
            var pat = "\"" + key + "\":[";
            int idx = json.IndexOf(pat, StringComparison.Ordinal);
            if (idx < 0) return res;
            int p = idx + pat.Length;
            int end = json.IndexOf(']', p);
            if (end <= p) return res;
            var slice = json.Substring(p, end - p);
            foreach (var part in slice.Split(','))
            {
                var t = part.Trim();
                if (t.Length >= 2 && t[0] == '"' && t[t.Length - 1] == '"')
                    res.Add(t.Substring(1, t.Length - 2));
            }
            return res;
        }

        private static List<string> ExtractArrayObjects(string json, string key)
        {
            var res = new List<string>();
            var pat = "\"" + key + "\":[";
            int idx = json.IndexOf(pat, StringComparison.Ordinal);
            if (idx < 0) return res;
            int p = idx + pat.Length;
            int depth = 0;
            int objStart = -1;
            while (p < json.Length)
            {
                char c = json[p];
                if (c == ']' && depth == 0) break;
                if (c == '{')
                {
                    if (depth == 0) objStart = p;
                    depth++;
                }
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0 && objStart >= 0)
                    {
                        res.Add(json.Substring(objStart, p - objStart + 1));
                        objStart = -1;
                    }
                }
                p++;
            }
            return res;
        }
    }
}
