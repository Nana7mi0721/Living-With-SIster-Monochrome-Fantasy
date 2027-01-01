using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using Lwsmf.Core;
using Lwsmf.Presentation;

namespace Lwsmf.Tests;

/// <summary>
/// Drives the core session headless and checks the presentation hand-off: title event
/// runs, the new-game chain teleports through map 3, and the bedroom screen owns the
/// frame once the chain reaches SampleMapA (artifact 1005).
/// </summary>
public partial class PresentationTest : Node
{
    private readonly List<string> _failures = new();
    private string? _ownedSaveDir;

    private void Check(bool condition, string message)
    {
        if (!condition) _failures.Add(message);
    }

    public override void _ExitTree()
    {
        CleanupSaveDir(_ownedSaveDir);
    }

    private static void CleanupSaveDir(string? dir)
    {
        if (string.IsNullOrEmpty(dir)) return;
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception)
        {
            // Best-effort cleanup of per-run test temp directory.
        }
    }

    public override void _Ready()
    {
        string dataPath = System.IO.Path.Combine(
            ProjectSettings.GlobalizePath("res://").TrimEnd('/', '\\'), "..", "game_data", "programs.json");
        string envSaveDir = System.Environment.GetEnvironmentVariable("LWsmf_SAVE_DIR") ?? "";
        string baseTemp = string.IsNullOrWhiteSpace(envSaveDir) ? System.IO.Path.GetTempPath() : envSaveDir;
        _ownedSaveDir = System.IO.Path.Combine(baseTemp, "lwsmf-presentation-" + Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(_ownedSaveDir);
        string savePath = System.IO.Path.Combine(_ownedSaveDir, "save_01.json");

        try
        {
            SessionHarness harness;
            try
            {
                harness = new SessionHarness(this, dataPath, savePath);
            }
            catch (Exception ex)
            {
                GD.PrintErr("[PresentationTest] FAIL: " + ex.Message);
                GetTree().Quit(1);
                return;
            }

            GameSession session = harness.Session;
            EventVm vm = harness.Vm.Vm;

            var visits = new Dictionary<int, int>();
            int lastPc = -1;
            vm.StepHook = (inst, pc) =>
            {
                visits[pc] = visits.TryGetValue(pc, out int count) ? count + 1 : 1;
                lastPc = pc;
            };

            GD.Print($"[PresentationTest] phase={session.Phase} dataPath loaded=True");

            int frames = 0;
            for (; frames < 4000 && session.Phase is "title" or "newgame"; frames++)
            {
                session.AdvanceFrame();
            }

            GD.Print($"[PresentationTest] phase={session.Phase} frames={frames} vmFrames={session.Frames}");

            string topPcs = string.Join(" ", visits.OrderByDescending(kv => kv.Value).Take(14).Select(kv => $"{kv.Key}:{kv.Value}"));
            GD.Print($"[PresentationTest] lastPc={lastPc} topPcs={topPcs}");
            foreach (var inst in vm.Instances)
            {
                GD.Print($"[PresentationTest] inst={inst.Id} prog='{inst.Program.Title}' pc={inst.Pc}/{inst.Program.Len} wait={inst.Wait.Kind} frames={inst.Wait.Frames}");
            }

            Check(session.Phase == "bedroom", $"phase '{session.Phase}' != 'bedroom' after {frames} frames");
            Check(session.Frames > 0, "no VM frames were stepped");

            // The bedroom is the real SampleMapA runtime (SysDatabase row 1 -> artifact 1005):
            // pages get selected and automatic pages start.
            for (int i = 0; i < 240; i++) session.AdvanceFrame();

            var map = session.MapData;
            var runtime = session.MapRuntime;
            Check(map != null, "no map definition loaded after the teleport to SampleMapA");
            Check(runtime != null, "no map runtime after the teleport to SampleMapA");

            if (map != null && runtime != null)
            {
                GD.Print($"[PresentationTest] map id={map.Id} file={map.File} {map.Width}x{map.Height} " +
                         $"events={map.Events.Count} autorun={runtime.AutorunCount} parallel={runtime.ParallelCount} " +
                         $"leader={session.LeaderX},{session.LeaderY} instances={vm.Instances.Count}");

                foreach (var state in runtime.Events)
                {
                    if (state.Starts == 0 && state.Active == null) continue;
                    GD.Print($"[PresentationTest] event id={state.Def.Id} name='{state.Def.Name}' " +
                             $"x={state.Def.X} y={state.Def.Y} pages={state.Def.Pages.Count} " +
                             $"active={state.Active} starts={state.Starts} instance={state.InstanceId}");
                }

                Check(map.Id == 1005, $"map id {map.Id} != 1005");
                Check(map.Width > 0 && map.Height > 0, "map dimensions missing");
                Check(map.Events.Count > 0, "map has no events");

                int activePages = runtime.Events.Count(s => s.Active != null);
                Check(activePages > 0, "no map event page was selected");
                Check(runtime.Starts > 0, "no automatic map page ever started");
                Check(runtime.Events.Any(s => s.Starts > 0), "no event page start recorded");

                Check(session.LeaderX >= 0 && session.LeaderX < map.Width,
                    $"leader x {session.LeaderX} outside 0..{map.Width - 1}");
                Check(session.LeaderY >= 0 && session.LeaderY < map.Height,
                    $"leader y {session.LeaderY} outside 0..{map.Height - 1}");

                var mapEventIds = new HashSet<int>(map.Events.Select(e => e.Id));
                bool mapInstance = vm.Instances.Any(i => mapEventIds.Contains(i.EventId));
                Check(mapInstance, "no map event coroutine is running");
                Check(runtime.Events.Any(s => s.InstanceId != null), "map runtime tracks no live instance");
            }

            Check(vm.UnhandledOpcodeCount == 0, $"presentation chain saw {vm.UnhandledOpcodeCount} unhandled opcodes");
            Check(!vm.Faulted, "presentation chain faulted the VM (" + vm.FaultReason + ")");

            RunBridgeRegressions(harness);
            TestStaticPictureBridge();
            TestPictureInvalidation();
            TestMultiSlotHudInvalidation();
            TestRestoredPictureQueue();
            TestPictureStateSnapshot();
            RunPacingVfsAndRedactionRegressions();

            if (_failures.Count > 0)
            {
                foreach (string failure in _failures) GD.PrintErr($"[PresentationTest] FAIL: {failure}");
                GetTree().Quit(1);
                return;
            }

            GD.Print($"PRESENTATION_TEST_OK phase={session.Phase} frames={frames}");
            GetTree().Quit();
        }
        finally
        {
            CleanupSaveDir(_ownedSaveDir);
        }
    }

    private void RunBridgeRegressions(SessionHarness harness)
    {
        var bridge = new VmController();
        AddChild(bridge);
        bridge.Vm.Host = bridge;

        // 1. StopAll clears dialogue state, choice reply, and cached pictures.
        var dummyProg = Program.FromSlots(95001, "BridgeProbe", new List<Slot> { Slot.Command(172) });
        bridge.Vm.RegisterProgram(dummyProg);
        Instance? inst = bridge.Vm.CreateInstance(95001);
        Check(inst != null, "bridge probe instance must start");
        if (inst != null)
        {
            inst.Wait.WaitForChoice(0);
            bridge.ShowMessageForChoice("keep", -1);
            bridge.ShowChoices(new[] { "A", "B" });
            bridge.SelectChoice(1);
            bridge.Picture(new PictureCmd { Number = 7, Action = PictureAction.Draw, File = "a.png" });
            bridge.StopAll();
            Check(!bridge.IsWaitingForChoice(), "StopAll must clear IsWaitingForChoice");
            Check(bridge.ChoiceMade() == null, "StopAll must clear pending choice reply");
            Check(bridge.GetCurrentChoices().Length == 0, "StopAll must clear current choices");
            Check(!bridge.MessageKeptForChoice && bridge.MessageDismissed(), "StopAll must reset dialogue flags");
        }

        // 2. Killing a waiting coroutine after SelectChoice must clear stale reply;
        //    killing a message waiter resets MessageDismissed; 101->102 keeps MessageKeptForChoice.
        Instance? choiceInst = bridge.Vm.CreateInstance(95001);
        if (choiceInst != null)
        {
            choiceInst.Wait.WaitForChoice(0);
            bridge.ShowMessageForChoice("prompt", -1);
            bridge.ShowChoices(new[] { "Yes", "No" });
            Check(!bridge.IsWaitingForMessage() && bridge.MessageKeptForChoice,
                "IsWaitingForMessage must not clear MessageKeptForChoice while choice is open");
            bridge.SelectChoice(0);
            bridge.Vm.StopInstance(choiceInst.Id);
            Check(!bridge.IsWaitingForChoice(), "killed choice waiter must clear IsWaitingForChoice");
            Check(bridge.ChoiceMade() == null, "killed choice waiter must drop _pendingChoiceReply");
            Check(!bridge.MessageKeptForChoice, "killed choice waiter must clear MessageKeptForChoice");
        }
        Instance? msgInst = bridge.Vm.CreateInstance(95001);
        if (msgInst != null)
        {
            msgInst.Wait.WaitForMessage();
            bridge.ShowMessage("hello", -1);
            Check(bridge.IsWaitingForMessage() && !bridge.MessageDismissed(), "message wait setup");
            bridge.Vm.StopInstance(msgInst.Id);
            Check(!bridge.IsWaitingForMessage() && bridge.MessageDismissed(),
                "killed message waiter must reset MessageDismissed");
        }

        // 3. KeyCodeForPoll must ignore autoKeys on device poll masks like 771.
        Check(bridge.KeyCodeForPoll(771, 0, 0x01, 0) == 0,
            "device poll mask 771 must reject scripted autoKeys");
        Check(bridge.KeyCodeForPoll(771, 0, 0x01, -1) == -1,
            "device poll mask 771 must still report wheel notch");
        Check(bridge.KeyCodeForPoll(160, 0, 0x01, 0) == 0,
            "cancel-only mask 160 must reject OK autoKey");
        Check(bridge.KeyCodeForPoll(160, 0, 0x02, 0) == KeyCodes.CodeCancel,
            "cancel-only mask 160 must accept Cancel autoKey");

        // 4. Picture range delete with hi == int.MaxValue must terminate cleanly.
        bridge.Picture(new PictureCmd { Number = int.MaxValue - 1, Action = PictureAction.Draw, File = "a.png" });
        bridge.Picture(new PictureCmd { Number = int.MaxValue, Action = PictureAction.Draw, File = "b.png" });
        bridge.Picture(new PictureCmd
        {
            Number = int.MaxValue - 2,
            Action = PictureAction.Erase,
            HasSpan = true,
            Args = new[] { 0, 0, 0, int.MaxValue }
        });

        // 5. Left-click TTL release & single-observation edge signal & ResetPointer clearing wheel.
        int observedCount = 0;
        bridge.PointerPressObserved += () => observedCount++;
        bridge.SetPointerPressed(true);
        bridge.BeginFrameInput();
        Check(bridge.EngineStateBridge(7) == 2 && bridge.EngineStateBridge(7) == 2,
            "same-frame EngineState(7) polls must both see edge 2");
        Check(observedCount == 1, $"PointerPressObserved must emit once per press edge (got {observedCount})");

        bridge.ResetPointer();
        bridge.SetPointerPressed(true);
        bridge.BeginFrameInput();
        bridge.SetPointerPressed(false);
        bridge.BeginFrameInput();
        Check(bridge.EngineStateBridge(7) == 0,
            "released left button must not report edge 2 via TTL");

        bridge.SetFrameWheel(2);
        bridge.ResetPointer();
        Check(bridge.EngineStateBridge(10) == 0, "ResetPointer must clear wheel delta");

        // 6. FileExists rejects traversal, preserves subdirs under SaveDirectory, and confines to PackageRoot.
        string tempRoot = Path.Combine(Path.GetTempPath(), "lwsmf-fileexists-" + Guid.NewGuid().ToString("N"));
        string subDir = Path.Combine(tempRoot, "sub");
        Directory.CreateDirectory(subDir);
        File.WriteAllBytes(Path.Combine(subDir, "thumb.jpg"), new byte[] { 1 });
        bridge.SaveDirectory = tempRoot;
        Check(!bridge.FileExists("../game_data/programs.json"), "FileExists must reject leading .. traversal");
        Check(!bridge.FileExists("save/../../game_data/programs.json"), "FileExists must reject nested .. traversal");
        Check(!bridge.FileExists("save/thumb.jpg"), "FileExists must not flatten subdirectories");
        Check(bridge.FileExists("save/sub/thumb.jpg"), "FileExists must preserve subdirectory structure");
        Check(bridge.FileExists("game_data/programs.json"), "FileExists must resolve files confined to PackageRoot");
        try { Directory.Delete(tempRoot, true); } catch (IOException) { }

        // 7. LoadPrograms JSON error handling sets LastError cleanly instead of throwing.
        string badJsonPath = Path.Combine(Path.GetTempPath(), "lwsmf-bad-prog-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(badJsonPath, "{ not valid json");
        Check(!bridge.LoadPrograms(badJsonPath) && bridge.LastError.Length > 0,
            "LoadPrograms must catch JSON errors and record LastError");
        try { File.Delete(badJsonPath); } catch (IOException) { }

        // 8. MediaPakReader failure cleanup and Dispose.
        string badPakPath = Path.Combine(Path.GetTempPath(), "lwsmf-bad-pak-" + Guid.NewGuid().ToString("N") + ".pak");
        File.WriteAllBytes(badPakPath, new byte[] { 1, 2, 3, 4 });
        var pak = new MediaPakReader();
        Check(!pak.Open(badPakPath) && !pak.IsOpen && pak.Count == 0 && pak.LastError.Length > 0,
            "MediaPakReader.Open failure must leave closed empty state with LastError");
        pak.Dispose();
        Check(!pak.IsOpen && pak.Count == 0, "MediaPakReader.Dispose must close cleanly");
        try { File.Delete(badPakPath); } catch (IOException) { }

        // 9. GameSessionController QuickSavePath honors custom savePath and Rebuild clears LastError.
        var uiStub = new Godot.Control();
        AddChild(uiStub);
        var ctrl = new GameSessionController();
        AddChild(ctrl);
        string customSaveDir = Path.Combine(Path.GetTempPath(), "lwsmf-custom-save-" + Guid.NewGuid().ToString("N"));
        string customSavePath = Path.Combine(customSaveDir, "custom_01.json");
        Check(!ctrl.HasForegroundInstance(), "A controller without a session has no foreground event");
        ctrl.Setup(bridge, uiStub, customSavePath);
        var foreground = bridge.Vm.CreateInstance(dummyProg)!;
        Check(ctrl.Call(GameSessionController.MethodName.HasForegroundInstance).AsBool(),
            "Godot can query an active foreground event through the controller");
        bridge.Vm.StopInstance(foreground.Id);
        Check(!ctrl.HasForegroundInstance(), "Stopping the foreground event clears the controller flag");
        Check(Path.GetFullPath(ctrl.QuickSavePath()) == Path.GetFullPath(Path.Combine(customSaveDir, "quicksave.json")),
            "QuickSavePath must derive from custom _savePath");
        Check(ctrl.Rebuild() && ctrl.LastError.Length == 0, "Rebuild must clear LastError");
        try { Directory.Delete(customSaveDir, true); } catch (IOException) { }

        // 10. ImportStagingQueue: transient lock on pending_imports.json must fail without wiping index.
        string lockStageRoot = Path.Combine(Path.GetTempPath(), "lwsmf-idx-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(lockStageRoot);
        try
        {
            var stageQ = new ImportStagingQueue();
            stageQ.SetStagingRoot(lockStageRoot);
            var stageRes = stageQ.StageBytes("batch_keep", "test", "save_01.json",
                System.Text.Encoding.UTF8.GetBytes("{\"schema\":\"lwsmf.save\",\"schema_version\":3}"), "application/json");
            Check(stageRes["ok"].AsBool(), "StageBytes setup failed for lock test");
            string indexPath = Path.Combine(lockStageRoot, ImportStagingQueue.IndexFileName);
            string beforeLock = File.ReadAllText(indexPath);
            using (var lockStream = new FileStream(indexPath, FileMode.Open, System.IO.FileAccess.ReadWrite, FileShare.None))
            {
                var whileLocked = stageQ.PollPendingBatches();
                Check(whileLocked.Count == 0 && !string.IsNullOrEmpty(stageQ.LastError),
                    "PollPendingBatches under exclusive lock must report LastError without wiping index");
                bool ackWhileLocked = stageQ.AckImportBatch("batch_keep");
                Check(!ackWhileLocked, "AckImportBatch under exclusive lock must fail");
            }
            string afterLock = File.ReadAllText(indexPath);
            Check(afterLock == beforeLock, "pending_imports.json must remain intact after transient I/O lock");
            Check(stageQ.PollPendingBatches().Count == 1, "original pending batch must survive transient lock");
        }
        finally
        {
            try { Directory.Delete(lockStageRoot, true); } catch (IOException) { }
        }

        // 11. ModVfsBridge.DeleteMod validation failure keeps mounted VFS active.
        string modTestDir = Path.Combine(Path.GetTempPath(), "lwsmf-mod-del-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(modTestDir);
        try
        {
            string modFolder = Path.Combine(modTestDir, "GoodMod");
            Directory.CreateDirectory(Path.Combine(modFolder, "Picture"));
            File.WriteAllBytes(Path.Combine(modFolder, "Picture", "probe.png"), new byte[] { 1, 2, 3, 4 });
            var modBridge = new ModVfsBridge();
            modBridge.MountFromModsDir(modTestDir, false);
            Check(modBridge.HasFile("Picture/probe.png"), "ModVfsBridge must mount GoodMod before DeleteMod test");
            // Tamper mods.json to point an entry outside modsDir; DeleteMod must fail BEFORE closing VFS.
            ModConfigFileDto cfg = ModConfigStore.SyncWithDirectory(modTestDir);
            cfg.Mods.Add(new ModEntryDto { Id = "evil_mod", Name = "Evil", SourcePath = "../outside.zip", Enabled = false, Order = 0 });
            ModConfigStore.Save(modTestDir, cfg);
            Check(!modBridge.DeleteMod(modTestDir, "evil_mod"), "DeleteMod must reject path-traversal SourcePath");
            Check(modBridge.HasFile("Picture/probe.png"), "failed DeleteMod validation must keep mounted VFS active");
            modBridge.Close();
        }
        finally
        {
            try { Directory.Delete(modTestDir, true); } catch (IOException) { }
        }

        // 12. VmController.ReadTextFile rejects non-whitelisted package files & extensions.
        Check(bridge.ReadTextFile("README.md") == null, "ReadTextFile must reject top-level non-game README.md");
        Check(bridge.ReadTextFile("tools/lint_repo_hygiene.py") == null, "ReadTextFile must reject non-whitelisted .py scripts");

        // 13. LanPeerClient.CancelPull interrupts a hung /api/pull/saves.zip stream promptly and cleans staging dir.
        TestLanPeerClientCancelHungStream();

        // 14. LanPeerClient rejects /api/meta payloads exceeding 64 KiB and StageStreamAsync honors maxZipBytesOverride.
        TestLanPeerClientOversizedMetaAndZipOverride();

        // 15. MediaPakReader.Open failure mid-index clears _dirs and leaves HasDir() == false.
        TestMediaPakOpenFailureClearsHasDir();

        // 16. Truncated multipart returns 400 and cleans staging; favicon bypasses 429;
        //     non-blocking StopServer, Zone-ID IPv6 failure restores _inFlight,
        //     ValidateExternalBatch locked-file handling, corrupt-index atomic move,
        //     PathRedactor, and MediaPakReader dimension cap.
        TestTruncatedMultipartAndFaviconBypass();
        TestLanPeerClientZoneIdIpv6RestoresInFlight();
        TestImportQueueLockedBatchAndCorruptRename();
        TestImportHashCacheOnlyServesUnchangedPolls();
        TestImportAckDuringLeasedAppend();
        TestImportRecoveryDuringOrphanCleanup();
        TestPathRedactorAndMediaPakDimensionCap(bridge);
        TestDeltaDecodeBudget();
        TestModVfsBridgeLockedConfigFallbacks();

        // 17. PathRedactor JSON/case-insensitive rules, LanPeerDiscovery TriggerScanNow+Stop stress,
        //     ImportStagingQueue directory-failure safety, DefaultSavePath boundary, and
        //     MediaPak/Terrain/ModVfs/Session redaction.
        TestPathRedactorRules();
        TestMultipartStreamReaderDirect();
        TestLanPeerDiscoveryScanStopStress();
        TestImportStagingQueueDirectoryErrorSafety();
        TestRound3BridgeErrorRedactionAndDefaultSavePath(bridge, uiStub);

        // 18. Presentation audit regressions: Image header pre-validation, JSON-escaped UNC redaction, ModVfsBridge.DeleteMod & ReadImage,
        //     ImportStagingQueue quotas/reserved names/lock-free validation, AdvanceFrame fault reason, and LanPeerClient timeout.
        TestRound4PresentationAuditRegressions(harness, bridge, uiStub);

        // 19. LAN SSRF allowlist, staging quota ledger & active lease, HTTP smuggling, per-IP cap, and discovery protections.
        TestRound5LanSecurityRegressions();
        TestLanBindAndUrlFollowAdapterScores();
        TestLanExternalCandidatePriorityAndFallback();
        TestLanLoopbackOmitsAdvertisedUrls();
        TestLanAccessDeniedStopsBinding();
        TestPreferredPrivateBindAddressUsesAdapterScores();
    }

    private static PictureCmd HudPicture(int slot = 6000, PictureAction action = PictureAction.Draw,
        string file = "hud.png", string text = "", byte kind = 0, byte anchor = 0, byte blend = 0,
        byte scaleMode = 0, int[]? args = null, int[]? animate = null, bool relative = false,
        bool keepShift = false, bool span = false) => new()
    {
        Number = slot, Action = action, File = file, Text = text, Kind = kind, Anchor = anchor,
        BlendMode = blend, ScaleMode = scaleMode, Relative = relative, KeepShift = keepShift, HasSpan = span,
        Args = args ?? [0, 1, 1, 1, 255, 0, 4, 100, 0, 0, 0x02000000, 0, 0, 100, 100, 100, 100],
        Animate = animate ?? [],
    };

    private static int DrainPictureCount(VmController vm)
    {
        var batch = vm.TakePicturesPacked();
        return batch.Count == 0 ? 0 : batch["count"].AsInt32();
    }

    private void TestStaticPictureBridge()
    {
        var vm = new VmController();
        AddChild(vm);
        PictureCmd hud = HudPicture();
        vm.Picture(hud);
        Check(vm.HasPendingPictures(), "Queued picture must report HasPendingPictures() == true");
        Check(DrainPictureCount(vm) == 1, "First HUD draw must cross the bridge");
        Check(!vm.HasPendingPictures(), "Drained picture queue must report HasPendingPictures() == false");
        var emptyBatchA = vm.TakePicturesPacked();
        var emptyBatchB = vm.TakePicturesPacked();
        Check(emptyBatchA.Count == 0 && ReferenceEquals(emptyBatchA, emptyBatchB),
            "Empty TakePicturesPacked() calls must reuse the same empty dictionary instance");
        long emptyAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) _ = vm.TakePicturesPacked();
        long emptyAlloc = GC.GetAllocatedBytesForCurrentThread() - emptyAllocBefore;
        Check(emptyAlloc == 0, $"Empty TakePicturesPacked() allocated {emptyAlloc} bytes");
        vm.StepFrame();
        vm.Picture(HudPicture());
        Check(!vm.HasQueuedPictures() && DrainPictureCount(vm) == 0, "Equal HUD payloads must stay local across frames");
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++) vm.Picture(hud);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Check(allocated == 0 && !vm.HasQueuedPictures(), $"Repeated HUD draws allocated {allocated} bytes or queued another draw");

        void CheckChange(PictureCmd changed, string field)
        {
            vm.Picture(changed);
            vm.Picture(changed);
            Check(DrainPictureCount(vm) == 1, $"A change in {field} must cross the bridge once");
            vm.Picture(hud);
            Check(DrainPictureCount(vm) == 1, $"Restoring {field} must cross the bridge");
        }
        foreach (int index in new[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 12, 13, 14, 15, 16 })
        {
            int[] args = (int[])hud.Args.Clone();
            args[index]++;
            CheckChange(HudPicture(args: args), $"args[{index}]");
        }
        CheckChange(HudPicture(args: hud.Args[..9]), "argument length");
        CheckChange(HudPicture(file: "HUD.png"), "file");
        CheckChange(HudPicture(text: "12"), "text");
        CheckChange(HudPicture(kind: 2), "kind");
        CheckChange(HudPicture(anchor: 3), "anchor");
        CheckChange(HudPicture(blend: 1), "blend");
        CheckChange(HudPicture(scaleMode: 3), "scale mode");
        CheckChange(HudPicture(animate: [0, 0]), "zero animation length");
        CheckChange(HudPicture(action: PictureAction.Set), "action");
        vm.Picture(HudPicture(6001, kind: 2, anchor: 3));
        vm.Picture(hud);
        Check(vm.LastPictureAnchor == hud.Anchor && vm.LastPictureKind == hud.Kind && DrainPictureCount(vm) == 1,
            "Suppressed HUD draws must still update the last picture metadata");

        foreach (var dynamicPicture in new[]
        {
            HudPicture(args: [3]), HudPicture(args: [0, 1, 1, 1, 255, -1000000]), HudPicture(blend: 15),
            HudPicture(animate: [0, 1]), HudPicture(relative: true), HudPicture(keepShift: true),
            HudPicture(span: true, args: [0, 1, 1, 1, 255, 0, 4, 100, 0, 0, 0, 0, 6002]),
            HudPicture(file: "Save/test.jpg"), HudPicture(file: @" ..\sAve\test.jpg"),
            HudPicture(file: " <TRI-LEFT>"), HudPicture(file: "DLC_Data/save_sd_1.png"),
        })
        {
            vm.Picture(dynamicPicture);
            vm.Picture(dynamicPicture);
            vm.Picture(hud);
            Check(DrainPictureCount(vm) == 3, "Dynamic commands must pass through and invalidate the old HUD draw");
        }
        vm.QueueFree();
    }

    private void TestPictureInvalidation()
    {
        var vm = new VmController();
        AddChild(vm);
        PictureCmd hud = HudPicture();
        vm.Picture(hud);
        DrainPictureCount(vm);
        void CheckRepaint(string reason)
        {
            vm.Picture(hud);
            Check(DrainPictureCount(vm) == 1, $"{reason} must force the next HUD draw");
        }
        foreach (var command in new[]
        {
            HudPicture(action: PictureAction.Erase), HudPicture(action: PictureAction.Move),
            HudPicture(action: PictureAction.DelayReset),
            HudPicture(6002, PictureAction.Move, span: true, args: [2, 1, 1, 1, 255, 8, 4, 100, 0, 0, 0, 0, 5999]),
            HudPicture(5999, PictureAction.Erase, span: true, args: [0, 0, 0, 6002]),
            HudPicture(6002, PictureAction.DelayReset, span: true, args: [5999]),
        })
        {
            vm.Picture(command);
            Check(DrainPictureCount(vm) == 1, $"{command.Action} must cross the bridge");
            CheckRepaint(command.Action.ToString());
        }
        vm.Picture(HudPicture(args: [0, 1, 1, 1, 255, 30, 40, 100, 0, 0, 0, 1]));
        Check(DrainPictureCount(vm) == 1, "Delayed picture must cross the bridge");
        CheckRepaint("Delayed enqueue");
        vm.StepFrame();
        CheckRepaint("Pending delay");
        vm.StepFrame();
        CheckRepaint("Delay activation");
        vm.Picture(hud);
        Check(DrainPictureCount(vm) == 0, "A settled slot must become cacheable again");
        vm.InvalidateBridgedPictureCache();
        CheckRepaint("Explicit invalidation");
        vm.Teleport(0, 3, 1, 2, 0);
        CheckRepaint("Teleport");
        vm.Transition(0, 1);
        CheckRepaint("Transition");
        vm.ChangeColor(0, 1);
        CheckRepaint("Tint");
        vm.SetModVfs(null);
        CheckRepaint("Mod reload");

        int signals = 0;
        vm.PictureRequested += (_, _, _, _, _) => signals++;
        vm.QueuePictureSignals = false;
        vm.Picture(hud);
        vm.Picture(hud);
        Check(signals == 2 && !vm.HasQueuedPictures(), "The direct picture signal must deliver both draws");
        vm.QueuePictureSignals = true;
        CheckRepaint("Returning to queued mode");
        vm.TrackPicturesOnly = true;
        vm.Picture(hud);
        vm.Picture(hud);
        Check(DrainPictureCount(vm) == 2, "Track-only mode must retain repeated commands");
        vm.TrackPicturesOnly = false;
        CheckRepaint("Leaving track-only mode");
        vm.EmitPictureSignals = false;
        vm.Picture(hud);
        Check(!vm.HasQueuedPictures(), "Disabled emission must leave the queue empty");
        vm.EmitPictureSignals = true;
        CheckRepaint("Re-enabling emission");
        vm.Picture(HudPicture(6010));
        DrainPictureCount(vm);
        vm.Effect(5, 20, [0, 0, 6001, 5999]);
        vm.Picture(HudPicture(6010));
        Check(!vm.HasQueuedPictures(), "Effects must leave unrelated slots cacheable");
        CheckRepaint("Effect");
        CheckRepaint("Persistent effect");
        vm.ResetSessionState();
        CheckRepaint("Session reset");
        vm.Picture(hud);
        Check(!vm.HasQueuedPictures(), "A session reset must discard stale effect state");
        vm.QueueFree();
    }

    private void TestMultiSlotHudInvalidation()
    {
        var vm = new VmController();
        AddChild(vm);
        void DrawHud(int expected)
        {
            for (int slot = 6000; slot <= 6002; slot++) vm.Picture(HudPicture(slot));
            Check(DrainPictureCount(vm) == expected, $"Expected {expected} HUD commands across three cached slots");
        }
        DrawHud(3);
        DrawHud(0);
        vm.InvalidateBridgedPictureCache();
        DrawHud(3);
        DrawHud(0);
        vm.Teleport(0, 3, 1, 2, 0);
        DrawHud(3);
        DrawHud(0);
        vm.Effect(5, 20, [0, 0, 6002, 6000]);
        DrawHud(3);
        DrawHud(3);
        vm.QueueFree();
    }

    private void TestRestoredPictureQueue()
    {
        var vm = new VmController();
        AddChild(vm);
        var saved = new SavedPicture
        {
            Number = 6000, Kind = 2, Anchor = 1, Text = "restored",
            Args = [8, 1, 1, 1, 255, 30, 40, 100, 0, 0, 0, 4, 0, 100, 100, 100, 80],
            Animate = [4, 0, 2], Flags = new() { ["scale_mode"] = 3, ["blend"] = 2 },
        };
        vm.RestoreBridgedPicture(saved);
        vm.Picture(HudPicture(6300, PictureAction.Erase, span: true, args: [0, 2, 0, 5900]));
        DrainPictureCount(vm);
        var hud = HudPicture();
        vm.Picture(hud);
        vm.Picture(hud);
        Check(DrainPictureCount(vm) == 2, "A wide delayed erase must keep the restored interior slot uncached");
        vm.StepFrames(3);
        vm.Picture(hud);
        vm.Picture(hud);
        Check(DrainPictureCount(vm) == 1, "The HUD must become cacheable again after the delayed erase fires");

        vm.Picture(HudPicture(6002));
        vm.Picture(HudPicture(6002, PictureAction.Erase, args: [0, 8]));
        vm.ClearBridgedPictures();
        Check(!vm.HasQueuedPictures(), "A replacement snapshot must discard commands from the old scene");
        vm.RestoreBridgedPicture(saved);
        vm.Picture(HudPicture(6001));
        var move = HudPicture(6001, PictureAction.Move, file: "", args: [0, 1, 1, 1, 255, 12, 14, 100]);
        for (int i = 1; i < 4096; i++) vm.Picture(move);
        var batch = vm.TakePicturesPacked();
        int[] meta = batch["meta"].AsInt32Array();
        Check(batch["count"].AsInt32() == 3 && meta[0] == int.MinValue && meta[1] == (int)PictureAction.Erase
            && meta.AsSpan(7, 7).SequenceEqual([6000, (int)PictureAction.Draw, 1, 2, 3, 2, 0])
            && meta[14] == 6001, "Queue rebuild must replay the restored and drawn slots after the full-stage erase");
        int[] args = batch["args_flat"].AsInt32Array();
        Check(batch["texts"].AsStringArray()[1] == "restored"
            && args.AsSpan(4, saved.Args.Count).SequenceEqual([0, 1, 1, 1, 255, 30, 40, 100, 0, 0, 0, 0, 0, 100, 100, 100, 80])
            && batch["anim_flat"].AsInt32Array().AsSpan().SequenceEqual([0, 0, 2]),
            "Replaying a restored slot must preserve its payload without starting another transition or delay");
        Check(saved.Args[0] == 8 && saved.Args[11] == 4 && saved.Animate[0] == 4,
            "Restoring pictures must not mutate the save");
        vm.QueueFree();
    }

    public void QueueHudDraw(VmController vm) => vm.Picture(HudPicture(file: "", text: "HUD", kind: 2));

    public void QueueHudErase(VmController vm) => vm.Picture(HudPicture(action: PictureAction.Erase, args: [0, 2]));

    public void QueueHudHitPoll(VmController vm) =>
        vm.Vm.CreateInstance(Program.FromSlots(95004, "HUD hit",
            [Slot.Command(124, [1_600_090, 0x4000, 6000, 8]), Slot.Command(172)]),
            selfPolicy: SelfBankPolicy.Ephemeral);

    public bool VerifyColdMapWarmup(int mapId, Callable requestPreview, int slot)
    {
        string path = Path.Combine(AppPaths.GameDataDir(), "programs.json");
        ProgramLoader.ClearCache();
        var index = ProgramLoader.LoadBootIndex(path);
        if (index != null)
        {
            if (index.LoadedMapCount != 0) return false;
            requestPreview.Call(slot);
            return SpinWait.SpinUntil(() => index.LoadedMapCount > 0, 5000)
                && ProgramLoader.LoadMap(path, "", mapId)?.Id == mapId && index.LoadedMapCount == 1;
        }

        // JSON maps publish their hydrated events independently of the deferred boot artifact.
        int publications = 0;
        ProgramLoader.BeforeArtifactPublish = _ => Interlocked.Increment(ref publications);
        try
        {
            requestPreview.Call(slot);
            return SpinWait.SpinUntil(() => Volatile.Read(ref publications) > 0, 5000)
                && ProgramLoader.LoadMap(path, "", mapId)?.Id == mapId && publications == 1;
        }
        finally
        {
            ProgramLoader.BeforeArtifactPublish = null;
        }
    }

    public int[] ProbeThumbnailDeletion(VmController vm, string path)
    {
        static Slot Query(int index, int field) => Slot.Command(124, [1_600_090 + index, 0x4000, 12502, field]);
        var program = Program.FromSlots(95003, "Save preview geometry",
        [
            Query(0, 8), Query(1, 2), Query(2, 3),
            Slot.Command(1000, [3 << 16], [path]),
            Query(3, 8), Query(4, 2), Query(5, 3), Query(6, 9), Slot.Command(172),
        ]);
        var instance = vm.Vm.CreateInstance(program, selfPolicy: SelfBankPolicy.Ephemeral)!;
        for (int i = 0; i < 7; i++) instance.Self.Set(690 + i, -1);
        vm.StepFrame();
        return Enumerable.Range(690, 7).Select(instance.Self.Get).ToArray();
    }

    private void TestPictureStateSnapshot()
    {
        using var script = new GDScript
        {
            SourceCode = """
                extends "res://presentation_gd/GameRoot.gd"
                var callbacks := 0
                func setup(controller: VmController):
                    vm = controller
                    assets = AssetDB.new()
                    assets.thumbnail_changed.connect(Callable(vm, "InvalidateBridgedPictureCache").unbind(2))
                    stage = PictureStage.new(assets)
                    vm.connect("DelayedPicturesCleared", stage.clear_delayed_pictures)
                    add_child(stage)
                    _vm_has_queued_pic_queries = true
                    _use_packed_pictures = true
                    stage.track_picture(6001, 0, "", "", [0, 1, 1, 1, 255, 30, 40, 100], 0, 2)
                    stage.track_picture(6002, 0, "", "", [0, 1, 1, 1, 255, 0, 4, 100, 0, 0, 0x02000000, 0, 0, 0, 0, 0], 0, 3)
                func query(number: int, field: int, pointer: Vector2) -> Variant:
                    callbacks += 1
                    return _picture_state(number, field, pointer)
                func show_preview(path: String):
                    var image := Image.create(32, 16, false, Image.FORMAT_RGB8)
                    assets._store(AssetDB._tex_cache_key(path), ImageTexture.create_from_image(image), 1536)
                    stage.draw_picture(12502, 0, path, "", [0, 1, 1, 1, 255, 0, 0, 100], 0, 0)
                func alternate_pointer(count: int):
                    for i in count:
                        stage.begin_picture_state_snapshot(vm, Vector2(0.5 if i % 2 else 1.0, 4.5))
                """,
        };
        Check(script.Reload() == Error.Ok, "The counting picture provider must load");
        var root = script.New().AsGodotObject();
        var vm = new VmController();
        AddChild(vm);
        root.Call("setup", vm);
        var stage = root.Get("stage").AsGodotObject();
        vm.SetPictureStateProvider(root, "query");
        vm.Vm.RegisterProgram(Program.FromSlots(95002, "Picture queries", [Slot.Command(172)]));
        var hud = HudPicture(file: "", text: "HUD", kind: 2);
        vm.Picture(hud);
        root.Call("_flush_pending_pictures");
        var pointer = new Vector2(0.5f, 4.5f);
        int Calls() => root.Get("callbacks").AsInt32();
        Godot.Collections.Array<int> polls = new();
        void Step(Action probe, bool snapshot = true)
        {
            root.Set("callbacks", 0);
            stage.Call("rotate_hit_polls");
            if (snapshot) stage.Call("begin_picture_state_snapshot", vm, pointer);
            vm.BeginFrameInputWithKeyStatePacked(pointer.X, pointer.Y, false, false, false, 0, -1, 0, false, false, false);
            vm.Vm.StepHook = (_, _) => probe();
            vm.Vm.CreateInstance(95002);
            vm.StepFrame();
            vm.Vm.StepHook = null;
            if (vm.HasSnapshotPolledHits())
            {
                polls = vm.TakeSnapshotPolledSlots();
                stage.Call("merge_picture_state_polls", polls, vm.SnapshotHitMatched());
            }
        }

        int[] fields = [0, 1, 2, 3, 4, 5, 10];
        void QueryPictures()
        {
            Check(vm.PictureState(6099, 8) == -1 && vm.PictureState(6099, 9) == 0, "Missing picture hit and existence");
            Check(vm.PictureState(6002, 8) == 0 && vm.PictureState(6002, 9) == 1, "Hidden picture hit and existence");
            foreach (int field in fields)
                Check(vm.PictureState(6099, field) == null, $"Missing picture field {field} must stay unanswered");
            Check(vm.PictureState(6000, 9) == 1 && vm.PictureState(6001, 9) == 1 && !vm.HasSnapshotPolledHits(),
                "Existence, missing and hidden queries must not poll");
            Check(vm.PictureState(6001, 8) == 0 && !vm.SnapshotHitMatched(), "Visible miss must not match");
            Check(vm.PictureState(6000, 8) == 1 && vm.PictureState(6000, 8) == 1, "Repeated visible hit");
        }
        void QueryGeometry()
        {
            foreach (int field in fields)
            {
                int? value = vm.PictureState(6000, field);
                Check(value.HasValue && vm.PictureState(6000, field) == value, $"Live field {field} must be cached");
            }
        }
        Step(() => { QueryPictures(); QueryGeometry(); }, snapshot: false);
        int baseline = Calls();
        Step(() =>
        {
            QueryPictures();
            Check(Calls() == 0, "Clean hit, existence and absent geometry queries must avoid all callbacks");
            QueryGeometry();
        });
        Check(baseline == 22 && Calls() == 7, $"Mixed query callbacks went from {baseline} to {Calls()}");
        Check(polls.Count == 2 && polls.Contains(6000) && polls.Contains(6001) && vm.SnapshotHitMatched(),
            "Only distinct visible hit queries must reach the stage");
        var merged = stage.Get("_polled_hit_slots").AsGodotDictionary();
        Check(merged.Count == 2 && merged.ContainsKey(6000) && merged.ContainsKey(6001)
            && stage.Call("had_hit_match_this_frame").AsBool(), "Snapshot hit and miss polls must reach the stage together");
        Check(!vm.HasSnapshotPolledHits() && vm.TakeSnapshotPolledSlots().Count == 0, "Poll drain is single use");
        Check(vm.PictureState(6000, 8) == 1 && Calls() == 8, "Out-of-step queries must always use the provider");
        Step(() =>
        {
            Check(stage.Get("_last_polled_hit_slots").AsGodotDictionary().Count == 2
                && !stage.Call("had_hit_match_this_frame").AsBool(), "The next frame must rotate the merged hits");
            vm.Picture(hud);
            Check(!vm.HasQueuedPictures() && vm.PictureState(6000, 8) == 1 && Calls() == 0,
                "A suppressed static HUD redraw must leave its snapshot clean");
            void Mutate(PictureCmd cmd, int hit, int exists)
            {
                int before = Calls();
                vm.Picture(cmd);
                Check(vm.PictureState(6000, 9) == 1 && Calls() == before && vm.HasQueuedPictureForSlot(cmd.Number),
                    $"{cmd.Action} must leave unrelated slots clean and the command pending");
                Check(vm.PictureState(cmd.Number, 8) == hit && vm.PictureState(cmd.Number, 9) == exists
                    && Calls() == before + 2 && !vm.HasQueuedPictures(), $"{cmd.Action} must flush and query fresh state");
            }
            Mutate(HudPicture(6003, file: "", text: "new", kind: 2), 1, 1);
            Mutate(HudPicture(6003, PictureAction.Move, file: "", args: [0, 1, 1, 1, 255, 30, 40, 100]), 0, 1);
            Mutate(HudPicture(6003, PictureAction.Erase, args: [0]), -1, 0);
        });
        merged = stage.Get("_polled_hit_slots").AsGodotDictionary();
        Check(merged.ContainsKey(6000) && merged.ContainsKey(6003) && stage.Call("had_hit_match_this_frame").AsBool(),
            "Live and snapshot polls must both survive the end-of-step merge");
        vm.Picture(HudPicture(6004, file: "", text: "pending", kind: 2));
        Step(() => Check(vm.PictureState(6000, 9) == 1 && vm.PictureState(6004, 8) == 1
            && Calls() == 1 && !vm.HasQueuedPictures(), "A command pending at frame start must bypass only its slot"));

        void CheckInvalidation(Action invalidate, string reason)
        {
            Step(() =>
            {
                Check(vm.PictureState(6000, 8) == 1 && Calls() == 0, $"Clean hit before {reason}");
                invalidate();
                vm.PictureState(6001, 9);
                Check(Calls() == 1 && vm.HasSnapshotPolledHits() && vm.SnapshotHitMatched(),
                    $"{reason} must invalidate all answers and retain earlier polls");
            });
        }
        CheckInvalidation(() => vm.Picture(HudPicture(6003, PictureAction.Erase, args: [0, 0, 0, 6004], span: true)), "span");
        root.Call("_flush_pending_pictures");
        CheckInvalidation(() => vm.Effect(5, 20, [0, 0, 6003, 6004]), "effect");
        CheckInvalidation(() => vm.Transition(0, 1), "transition");
        CheckInvalidation(() => vm.ChangeColor(0, 1), "color change");
        CheckInvalidation(() => vm.Teleport(0, 3, 1, 2, 0), "teleport");
        CheckInvalidation(() => vm.SetPointer(1, pointer.Y), "pointer change");
        CheckInvalidation(vm.InvalidatePictureStateCache, "cache clear");
        CheckInvalidation(() => vm.SetPictureStateProvider(root, "query"), "provider replacement");
        Step(() => Check(vm.PictureState(6001, 9) == 1 && Calls() == 1 && !vm.HasSnapshotPolledHits()
            && !vm.SnapshotHitMatched(), "A step without a snapshot cannot reuse previous answers or polls"), snapshot: false);

        pointer.X = 1;
        Step(() => Check(vm.PictureState(6000, 8) == 0 && Calls() == 0 && vm.HasSnapshotPolledHits()
            && !vm.SnapshotHitMatched(), "Crossing the right edge must update the snapshot without a live call"));
        Check(!stage.Call("had_hit_match_this_frame").AsBool(), "A miss alone must not set the stage hit flag");
        pointer.X = 0.5f;
        Step(() => Check(vm.PictureState(6000, 8) == 1 && Calls() == 0 && vm.SnapshotHitMatched(),
            "Crossing back must restore the snapshot hit"));
        int[] pairs = [6000, 2, 6001, 1, 6002, 0];
        using var alternate = new StringName("alternate_pointer");
        Variant[] iterations = [1000];
        root.Call(alternate, iterations);
        long start = GC.GetAllocatedBytesForCurrentThread();
        root.Call(alternate, iterations);
        long crossing = GC.GetAllocatedBytesForCurrentThread() - start;
        Check(crossing == 0, $"Alternating pointer snapshot pushes allocated {crossing} managed bytes");
        Step(() =>
        {
            void Poll()
            {
                vm.BeginFramePictureStateSnapshot(pairs, pointer.X, pointer.Y);
                vm.PictureState(6000, 8);
                vm.PictureState(6001, 8);
                vm.TakeSnapshotPolledSlots();
            }
            Poll();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 1000; i++) Poll();
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(allocated == 0 && Calls() == 0, $"Snapshot polling allocated {allocated} managed bytes or called the provider");
        });
        QueueHudErase(vm);
        root.Call("_flush_pending_pictures");
        Check(stage.Get("_pending_pictures").AsGodotArray().Count == 1, "The stage must receive the delayed HUD erase");
        vm.StopAll();
        Check(stage.Get("_pending_pictures").AsGodotArray().Count == 0 && stage.Call("picture_text", 6000).AsString() == "HUD",
            "StopAll must synchronously cancel delayed actions and retain the visible HUD");
        QueueHudDraw(vm);
        Check(vm.HasQueuedPictureForSlot(6000), "The first HUD draw after StopAll must cross the bridge");
        root.Call("_flush_pending_pictures");
        for (int i = 0; i < 3; i++)
        {
            vm.StepFrame();
            stage.Call("tick");
        }
        QueueHudDraw(vm);
        Check(!vm.HasQueuedPictures() && stage.Call("picture_text", 6000).AsString() == "HUD",
            "A repeated HUD draw can be suppressed only while the stage still shows it");

        const string preview = "Save/save99.jpg";
        root.Call("show_preview", preview);
        vm.ProFeatureRequested += (kind, _, path) =>
        {
            if (kind == 3) root.Get("assets").AsGodotObject().Call("invalidate_path", path);
        };
        stage.Call("begin_picture_state_snapshot", vm, pointer);
        root.Set("callbacks", 0);
        var answers = ProbeThumbnailDeletion(vm, preview);
        Check(answers.AsSpan().SequenceEqual([1, 32, 16, 0, 0, 0, 1]) && Calls() == 6,
            $"Deleting the preview must refresh the hit snapshot and cached dimensions in one step ({string.Join(",", answers)})");
        root.Free();
        vm.QueueFree();
    }

    private void TestLanPeerClientCancelHungStream()
    {
        string stageRoot = Path.Combine(Path.GetTempPath(), "lwsmf-pull-cancel-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stageRoot);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        using var serverCts = new CancellationTokenSource();
        using var pullStreamHung = new ManualResetEventSlim(false);
        using var peerObservedClose = new ManualResetEventSlim(false);
        Task? serverTask = null;
        var client = new LanPeerClient { AllowLoopbackForTesting = true };
        try
        {
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    TcpClient? accepted = null;
                    try
                    {
                        accepted = await listener.AcceptTcpClientAsync(serverCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        break;
                    }
                    _ = Task.Run(async () =>
                    {
                        using TcpClient conn = accepted;
                        try
                        {
                            using NetworkStream ns = conn.GetStream();
                            string reqLine = await ReadHttpRequestHeadAsync(ns, serverCts.Token).ConfigureAwait(false);
                            if (reqLine.Contains("/api/meta", StringComparison.Ordinal))
                            {
                                byte[] body = Encoding.UTF8.GetBytes("{\"device_name\":\"HangPeer\",\"save_count\":1}");
                                byte[] hdr = Encoding.ASCII.GetBytes(
                                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                                await ns.WriteAsync(hdr, serverCts.Token).ConfigureAwait(false);
                                await ns.WriteAsync(body, serverCts.Token).ConfigureAwait(false);
                                await ns.FlushAsync(serverCts.Token).ConfigureAwait(false);
                            }
                            else if (reqLine.Contains("/api/pull/saves.zip", StringComparison.Ordinal))
                            {
                                byte[] hdr = Encoding.ASCII.GetBytes(
                                    "HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nContent-Length: 1048576\r\nConnection: close\r\n\r\n");
                                byte[] partialZip = new byte[16];
                                partialZip[0] = (byte)'P';
                                partialZip[1] = (byte)'K';
                                partialZip[2] = 0x03;
                                partialZip[3] = 0x04;
                                await ns.WriteAsync(hdr, serverCts.Token).ConfigureAwait(false);
                                await ns.WriteAsync(partialZip, serverCts.Token).ConfigureAwait(false);
                                await ns.FlushAsync(serverCts.Token).ConfigureAwait(false);
                                pullStreamHung.Set();

                                // Block until the client aborts/closes the socket on CancelPull().
                                byte[] drain = new byte[64];
                                int r = await ns.ReadAsync(drain, serverCts.Token).ConfigureAwait(false);
                                if (r == 0)
                                    peerObservedClose.Set();
                            }
                        }
                        catch (Exception)
                        {
                            if (pullStreamHung.IsSet && !serverCts.IsCancellationRequested)
                                peerObservedClose.Set();
                        }
                    }, CancellationToken.None);
                }
            }, CancellationToken.None);

            Check(client.StartPullFromPeer("127.0.0.1", port, "123456", stageRoot),
                "LanPeerClient.StartPullFromPeer must start against loopback hang server");
            Check(pullStreamHung.Wait(TimeSpan.FromSeconds(5)),
                "LanPeerClient must reach /api/pull/saves.zip stream before CancelPull");

            // Give StageStreamAsync a moment to enter blocked ReadAsync on the hung body.
            Thread.Sleep(40);
            client.CancelPull();
            Check(!client.IsPulling(), "CancelPull must clear IsPulling immediately");
            Check(peerObservedClose.Wait(TimeSpan.FromSeconds(3)),
                "CancelPull must abort hung HTTP stream and close peer socket promptly");

            bool cleaned = false;
            var cleanupDeadline = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < cleanupDeadline)
            {
                if (Directory.GetDirectories(stageRoot).Length == 0)
                {
                    cleaned = true;
                    break;
                }
                Thread.Sleep(25);
            }
            Check(cleaned, "CancelPull must remove partial staging batch directory");
        }
        finally
        {
            client.CancelPull();
            client.Dispose();
            serverCts.Cancel();
            try { listener.Stop(); } catch { }
            try { serverTask?.Wait(1000); } catch { }
            try { Directory.Delete(stageRoot, true); } catch (IOException) { }
        }
    }

    private void TestLanPeerClientOversizedMetaAndZipOverride()
    {
        string stageRoot = Path.Combine(Path.GetTempPath(), "lwsmf-meta-limit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stageRoot);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        using var serverCts = new CancellationTokenSource();
        int pullRequests = 0;
        Task? serverTask = null;
        var client = new LanPeerClient { AllowLoopbackForTesting = true };
        try
        {
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            byte[] hugeMetaBody = Encoding.UTF8.GetBytes("{\"device_name\":\"" + new string('A', 72 * 1024) + "\",\"save_count\":1}");
            serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    TcpClient? accepted = null;
                    try
                    {
                        accepted = await listener.AcceptTcpClientAsync(serverCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        break;
                    }
                    _ = Task.Run(async () =>
                    {
                        using TcpClient conn = accepted;
                        try
                        {
                            using NetworkStream ns = conn.GetStream();
                            string reqLine = await ReadHttpRequestHeadAsync(ns, serverCts.Token).ConfigureAwait(false);
                            if (reqLine.Contains("/api/meta", StringComparison.Ordinal))
                            {
                                byte[] hdr = Encoding.ASCII.GetBytes(
                                    $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {hugeMetaBody.Length}\r\nConnection: close\r\n\r\n");
                                await ns.WriteAsync(hdr, serverCts.Token).ConfigureAwait(false);
                                await ns.WriteAsync(hugeMetaBody, serverCts.Token).ConfigureAwait(false);
                                await ns.FlushAsync(serverCts.Token).ConfigureAwait(false);
                            }
                            else if (reqLine.Contains("/api/pull/saves.zip", StringComparison.Ordinal))
                            {
                                Interlocked.Increment(ref pullRequests);
                            }
                        }
                        catch (Exception)
                        {
                        }
                    }, CancellationToken.None);
                }
            }, CancellationToken.None);

            Check(client.StartPullFromPeer("127.0.0.1", port, "123456", stageRoot),
                "LanPeerClient.StartPullFromPeer must start against oversized-meta server");
            Godot.Collections.Dictionary? result = null;
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                Godot.Collections.Dictionary polled = client.PollPullResult();
                if (polled.Count > 0)
                {
                    result = polled;
                    break;
                }
                Thread.Sleep(20);
            }
            Check(result != null && !result["ok"].AsBool()
                && result["error"].AsString().Contains("64 KiB", StringComparison.Ordinal),
                "LanPeerClient must reject /api/meta response larger than 64 KiB");
            Check(Volatile.Read(ref pullRequests) == 0,
                "LanPeerClient must not request /api/pull/saves.zip after oversized /api/meta failure");

            // Also verify StageStreamAsync enforces maxZipBytesOverride on unknown-length ZIP streams.
            byte[] zipPayload = new byte[16384];
            zipPayload[0] = (byte)'P';
            zipPayload[1] = (byte)'K';
            zipPayload[2] = 0x03;
            zipPayload[3] = 0x04;
            using var ms = new MemoryStream(zipPayload);
            var stageRes = ImportStagingQueue.StageStreamAsync(
                ms, stageRoot, "batch_zip_cap", "pull.zip", "application/zip",
                expectedBytes: -1, CancellationToken.None, TimeSpan.FromSeconds(5),
                maxZipBytesOverride: 4096).GetAwaiter().GetResult();
            Check(!stageRes.Ok && !Directory.Exists(Path.Combine(stageRoot, "batch_zip_cap")),
                "StageStreamAsync must abort unknown-length ZIP exceeding maxZipBytesOverride and clean batch dir");
        }
        finally
        {
            client.CancelPull();
            client.Dispose();
            serverCts.Cancel();
            try { listener.Stop(); } catch { }
            try { serverTask?.Wait(1000); } catch { }
            try { Directory.Delete(stageRoot, true); } catch (IOException) { }
        }
    }

    private void TestMediaPakOpenFailureClearsHasDir()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "lwsmf-pak-dir-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string goodPakPath = Path.Combine(tmpDir, "good.pak");
            string corruptMidIndexPakPath = Path.Combine(tmpDir, "corrupt_mid.pak");
            File.WriteAllBytes(goodPakPath, BuildTestMediaPak(corruptSecondEntry: false));
            File.WriteAllBytes(corruptMidIndexPakPath, BuildTestMediaPak(corruptSecondEntry: true));

            using var pak = new MediaPakReader();
            Check(pak.Open(goodPakPath) && pak.IsOpen && pak.HasDir("picture"),
                "MediaPakReader must open valid synthetic pack and report HasDir('picture') == true");
            Check(!pak.Open(corruptMidIndexPakPath) && !pak.IsOpen && pak.Count == 0 && !pak.HasDir("picture"),
                "MediaPakReader.Open failure mid-index must clear _dirs and return HasDir('picture') == false");

            using var freshPak = new MediaPakReader();
            Check(!freshPak.Open(corruptMidIndexPakPath) && !freshPak.IsOpen && !freshPak.HasDir("picture"),
                "Fresh MediaPakReader failing Open mid-index must not retain partial _dirs");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch (IOException) { }
        }
    }

    private static byte[] BuildTestMediaPak(bool corruptSecondEntry)
    {
        const ulong HeaderSize = 32;
        const int IndexFixed = 22;
        byte[] path1 = Encoding.UTF8.GetBytes("picture/probe.png");
        byte[] path2 = Encoding.UTF8.GetBytes("picture/bad.png");
        int count = corruptSecondEntry ? 2 : 1;
        int indexSize = IndexFixed + path1.Length + (corruptSecondEntry ? IndexFixed + path2.Length : 0);

        byte[] index = new byte[indexSize];
        int cursor = 0;
        BinaryPrimitives.WriteUInt16LittleEndian(index.AsSpan(cursor, 2), (ushort)path1.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(index.AsSpan(cursor + 2, 8), HeaderSize);
        BinaryPrimitives.WriteUInt64LittleEndian(index.AsSpan(cursor + 10, 8), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(cursor + 18, 4), 0);
        cursor += IndexFixed;
        path1.CopyTo(index, cursor);
        cursor += path1.Length;

        if (corruptSecondEntry)
        {
            // Unaligned offset (33) causes ParseIndex to fail AFTER entry 0 has inserted "picture" into _dirs.
            BinaryPrimitives.WriteUInt16LittleEndian(index.AsSpan(cursor, 2), (ushort)path2.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(index.AsSpan(cursor + 2, 8), HeaderSize + 1);
            BinaryPrimitives.WriteUInt64LittleEndian(index.AsSpan(cursor + 10, 8), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(cursor + 18, 4), 0);
            cursor += IndexFixed;
            path2.CopyTo(index, cursor);
        }

        MediaPakReader.XorBytes(index, HeaderSize);

        byte[] pak = new byte[(int)HeaderSize + indexSize];
        "WOLFMPK1"u8.CopyTo(pak);
        BinaryPrimitives.WriteUInt16LittleEndian(pak.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pak.AsSpan(10, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(12, 4), (uint)count);
        BinaryPrimitives.WriteUInt64LittleEndian(pak.AsSpan(16, 8), HeaderSize);
        BinaryPrimitives.WriteUInt64LittleEndian(pak.AsSpan(24, 8), (ulong)indexSize);
        index.CopyTo(pak, (int)HeaderSize);
        return pak;
    }

    private void TestTruncatedMultipartAndFaviconBypass()
    {
        string stageRoot = Path.Combine(Path.GetTempPath(), "lwsmf-b3-mp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stageRoot);
        var server = new LanSaveUploadServer();
        server.SetStagingRoot(stageRoot);
        try
        {
            Godot.Collections.Dictionary start = server.StartServer();
            Check(start["ok"].AsBool(), "LanSaveUploadServer.StartServer must succeed for B3 multipart test");
            int port = start["port"].AsInt32();
            string token = start["token"].AsString();

            // 1. Browser /favicon.ico and /apple-touch-icon* without token must return 204 and never trigger 429.
            for (int i = 0; i < 16; i++)
            {
                string reqPath = (i % 2 == 0) ? "/favicon.ico" : "/apple-touch-icon-precomposed.png";
                string iconResp = SendRawHttpRequest("127.0.0.1", port,
                    $"GET {reqPath} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nConnection: close\r\n\r\n");
                Check(iconResp.StartsWith("HTTP/1.1 204 ", StringComparison.Ordinal),
                    $"Icon path {reqPath} must return 204 No Content without auth failure (got: {iconResp.Split('\n')[0].Trim()})");
            }

            // 2. Truncated multipart right after boundary (missing trailing "--") must return 400, clean partial dir, and not enqueue.
            string boundary = "BOUNDARYB31";
            string truncatedBody =
                $"--{boundary}\r\n" +
                "Content-Disposition: form-data; name=\"file\"; filename=\"save_01.json\"\r\n" +
                "Content-Type: application/json\r\n\r\n" +
                "{\"schema\":\"lwsmf.save\",\"schema_version\":3}" +
                $"\r\n--{boundary}";
            byte[] bodyBytes = Encoding.UTF8.GetBytes(truncatedBody);
            string uploadReq =
                $"POST /upload HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{port}\r\n" +
                $"X-Upload-Token: {token}\r\n" +
                $"Content-Type: multipart/form-data; boundary={boundary}\r\n" +
                $"Content-Length: {bodyBytes.Length}\r\n" +
                "Connection: close\r\n\r\n" +
                truncatedBody;
            string uploadResp = SendRawHttpRequest("127.0.0.1", port, uploadReq);
            Check(uploadResp.StartsWith("HTTP/1.1 400 ", StringComparison.Ordinal),
                $"Truncated multipart without closing '--' must return 400 Bad Request (got: {uploadResp.Split('\n')[0].Trim()})");
            Check(string.IsNullOrEmpty(server.PollLatestBatchJson()),
                "Truncated multipart must not publish a completed batch");

            var stageQ = new ImportStagingQueue();
            stageQ.SetStagingRoot(stageRoot);
            Check(stageQ.PollPendingBatches().Count == 0,
                "Truncated multipart must not enqueue into pending_imports.json");
            Check(Directory.GetDirectories(stageRoot).Length == 0,
                "Truncated multipart must delete partial batch directory");

            // 3. Invalid boundary suffix must also return 400 and clean up.
            string invalidSuffixBody = truncatedBody + "XX\r\n";
            byte[] invalidBytes = Encoding.UTF8.GetBytes(invalidSuffixBody);
            string invalidReq =
                $"POST /upload HTTP/1.1\r\n" +
                $"Host: 127.0.0.1:{port}\r\n" +
                $"X-Upload-Token: {token}\r\n" +
                $"Content-Type: multipart/form-data; boundary={boundary}\r\n" +
                $"Content-Length: {invalidBytes.Length}\r\n" +
                "Connection: close\r\n\r\n" +
                invalidSuffixBody;
            string invalidResp = SendRawHttpRequest("127.0.0.1", port, invalidReq);
            Check(invalidResp.StartsWith("HTTP/1.1 400 ", StringComparison.Ordinal),
                $"Invalid multipart boundary suffix must return 400 Bad Request (got: {invalidResp.Split('\n')[0].Trim()})");
            Check(Directory.GetDirectories(stageRoot).Length == 0,
                "Invalid multipart boundary suffix must delete partial batch directory");

            // 4. StopServer must detach non-blockingly even with an idle open client socket.
            using var hungClient = new TcpClient();
            hungClient.Connect(IPAddress.Loopback, port);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            server.StopServer();
            sw.Stop();
            Check(sw.ElapsedMilliseconds < 1000,
                $"StopServer must be non-blocking on main thread (took {sw.ElapsedMilliseconds} ms)");
        }
        finally
        {
            server.StopServer();
            server.Dispose();
            try { Directory.Delete(stageRoot, true); } catch (IOException) { }
        }
    }

    private void TestLanPeerClientZoneIdIpv6RestoresInFlight()
    {
        string stageRoot = Path.Combine(Path.GetTempPath(), "lwsmf-b3-zone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stageRoot);
        var client = new LanPeerClient();
        try
        {
            // Default policy strictly enforces RFC1918 IPv4: rejects loopback, link-local, public, and IPv6 targets.
            Check(!client.StartPullFromPeer("127.0.0.1", 18080, "123456", stageRoot) && !client.IsPulling(),
                "StartPullFromPeer must reject 127.0.0.1 by default");
            _ = client.PollPullResult();
            Check(!client.StartPullFromPeer("169.254.169.254", 18080, "123456", stageRoot) && !client.IsPulling(),
                "StartPullFromPeer must reject link-local metadata IP 169.254.169.254");
            _ = client.PollPullResult();
            Check(!client.StartPullFromPeer("8.8.8.8", 18080, "123456", stageRoot) && !client.IsPulling(),
                "StartPullFromPeer must reject public IPv4 8.8.8.8");
            _ = client.PollPullResult();
            bool startedZone = client.StartPullFromPeer("fe80::1%12", 18080, "123456", stageRoot);
            Check(!startedZone && !client.IsPulling(),
                "StartPullFromPeer must reject IPv6 Zone-ID target immediately");
            var zoneResult = client.PollPullResult();
            Check(zoneResult.Count > 0 && !zoneResult["ok"].AsBool()
                && !string.IsNullOrEmpty(zoneResult["error"].AsString()),
                "Rejected IPv6 target must record failure result cleanly");

            // Enabling loopback for local tests still blocks non-loopback non-RFC1918 targets,
            // and resets _inFlight cleanly on async connect failure to a closed loopback port.
            client.AllowLoopbackForTesting = true;
            Check(!client.StartPullFromPeer("169.254.169.254", 18080, "123456", stageRoot),
                "AllowLoopbackForTesting must never relax link-local 169.254.169.254");
            _ = client.PollPullResult();
            Check(!client.StartPullFromPeer("fe80::1%12", 18080, "123456", stageRoot),
                "AllowLoopbackForTesting must never relax IPv6");
            _ = client.PollPullResult();

            var probeListener = new TcpListener(IPAddress.Loopback, 0);
            probeListener.Start();
            int unusedPort = ((IPEndPoint)probeListener.LocalEndpoint).Port;
            probeListener.Stop();

            bool startedClosed = client.StartPullFromPeer("127.0.0.1", unusedPort, "123456", stageRoot);
            Check(startedClosed, "StartPullFromPeer with AllowLoopbackForTesting must attempt closed loopback port");

            Godot.Collections.Dictionary? closedResult = null;
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline)
            {
                Godot.Collections.Dictionary polled = client.PollPullResult();
                if (polled.Count > 0)
                {
                    closedResult = polled;
                    break;
                }
                Thread.Sleep(20);
            }
            Check(closedResult != null && !closedResult["ok"].AsBool()
                && !string.IsNullOrEmpty(closedResult["error"].AsString()),
                "Async connect failure on closed loopback port must report error result");
            Check(!client.IsPulling(), "Async connect failure must reset IsPulling/_inFlight to false");

            bool restarted = client.StartPullFromPeer("127.0.0.1", unusedPort, "123456", stageRoot);
            Check(restarted, "Subsequent StartPullFromPeer must succeed after async connect failure");
            client.CancelPull();
        }
        finally
        {
            client.CancelPull();
            client.Dispose();
            try { Directory.Delete(stageRoot, true); } catch (IOException) { }
        }
    }

    private void TestImportQueueLockedBatchAndCorruptRename()
    {
        string stageRoot = Path.Combine(Path.GetTempPath(), "lwsmf-b3-q-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stageRoot);
        try
        {
            var stageQ = new ImportStagingQueue();
            stageQ.SetStagingRoot(stageRoot);
            var stageRes = stageQ.StageBytes("batch_locked_b3", "test", "save_01.json",
                Encoding.UTF8.GetBytes("{\"schema\":\"lwsmf.save\",\"schema_version\":3}"), "application/json");
            Check(stageRes["ok"].AsBool(), "StageBytes setup failed for locked batch test");
            string stagedPath = stageRes["staging_path"].AsString();

            using (var lockStream = new FileStream(stagedPath, FileMode.Open, System.IO.FileAccess.ReadWrite, FileShare.None))
            {
                var whileLocked = stageQ.PollPendingBatches();
                Check(whileLocked.Count == 0 && !string.IsNullOrEmpty(stageQ.LastError),
                    "PollPendingBatches on exclusively locked staged file must not throw and must record LastError");
                Check(!stageQ.LastError.Contains(stageRoot, StringComparison.OrdinalIgnoreCase)
                    || PathRedactor.Redact(stageRoot) == stageRoot,
                    "ImportStagingQueue.LastError on transient lock must be redacted");
            }

            var afterUnlock = stageQ.PollPendingBatches();
            Check(afterUnlock.Count == 1,
                "Transiently locked batch must survive in pending_imports.json and succeed on next poll");

            // Corrupt pending_imports.json must be atomically moved once, not copied on every poll.
            string indexPath = Path.Combine(stageRoot, ImportStagingQueue.IndexFileName);
            File.WriteAllText(indexPath, "{not-json");
            _ = stageQ.PollPendingBatches();
            _ = stageQ.PollPendingBatches();
            _ = stageQ.PollPendingBatches();
            string[] corruptFiles = Directory.GetFiles(stageRoot, $"{ImportStagingQueue.IndexFileName}.corrupt.*");
            Check(corruptFiles.Length == 1 && !File.Exists(indexPath),
                $"Corrupt pending_imports.json must be moved once (found {corruptFiles.Length} backups)");
        }
        finally
        {
            try { Directory.Delete(stageRoot, true); } catch (IOException) { }
        }
    }

    private void TestImportHashCacheOnlyServesUnchangedPolls()
    {
        const string id = "cached_batch";
        string root = Path.Combine(_ownedSaveDir!, "cached_queue");
        using var queue = new ImportStagingQueue();
        queue.SetStagingRoot(root);
        using var staged = queue.StageBytes(id, "test", "data.bin", [1, 2, 3]);
        Check(staged["ok"].AsBool(), "Hash cache test requires a staged batch");
        string path = staged["staging_path"].AsString();
        string snapshot = File.ReadAllText(Path.Combine(root, ImportStagingQueue.IndexFileName));
        int hashes = 0;
        queue.BeforeFileHash = () => hashes++;
        Check(queue.PollPendingBatches().Count == 1 && hashes == 1, "First poll must hash the file once");
        string json = queue.PollPendingBatchesJson();
        Check(json.Contains(staged["sha256"].AsString(), StringComparison.Ordinal) && hashes == 1,
            "Repeated polls must reuse the verified digest");

        DateTime stamp = File.GetLastWriteTimeUtc(path).AddSeconds(-10);
        File.SetLastWriteTimeUtc(path, stamp);
        queue.BeforeFileHash = () =>
        {
            hashes++;
            File.SetLastWriteTimeUtc(path, stamp.AddSeconds(-10));
        };
        Check(queue.PollPendingBatches().Count == 0 && hashes == 2 && queue.LastError.Length > 0,
            "A file changed during validation must be held for retry");
        queue.BeforeFileHash = () => hashes++;
        Check(queue.PollPendingBatches().Count == 1 && hashes == 3,
            "The retry must hash the stable file before caching it");
        stamp = File.GetLastWriteTimeUtc(path);
        File.WriteAllBytes(path, [1, 2, 4]);
        File.SetLastWriteTimeUtc(path, stamp);
        Check(!queue.IngestExternalBatchJson(snapshot) && hashes == 4,
            "External intake must reject changed bytes even with the same length and mtime");
        using var verified = queue.GetVerifiedPendingBatch(id);
        Check(verified.Count == 0 && hashes == 5 && queue.PollPendingBatches().Count == 0,
            "Import must rehash the selected batch and reject a same-stamp rewrite");
    }

    private void TestImportAckDuringLeasedAppend()
    {
        const string id = "leased_append";
        string root = Path.Combine(_ownedSaveDir!, "leased_queue");
        using var queue = new ImportStagingQueue();
        queue.SetStagingRoot(root);
        using var first = queue.StageBytes(id, "test", "first.bin", [1, 2]);
        Check(first["ok"].AsBool(), "Initial staged batch must be committed before append");
        string indexPath = Path.Combine(root, ImportStagingQueue.IndexFileName);
        string original = File.ReadAllText(indexPath);
        var batch = System.Text.Json.JsonSerializer.Deserialize(original,
            PresentationJsonContext.Default.PendingImportsIndex)!.Batches.Single();
        string firstPath = batch.Files.Single().StagingPath;

        using (var lease = AcquireLeaseOrFail(root, id, out bool acquired))
        {
            Check(acquired && lease != null, "Append must hold a batch lease");
            using var input = new MemoryStream([3, 4, 5]);
            var append = ImportStagingQueue.StageStreamWithResult(input, root, id, "second.bin",
                "application/octet-stream", input.Length);
            Check(append.Ok && append.StagedFile != null, "Append must finish writing before ACK");
            if (append.StagedFile == null) return;
            batch.Files.Add(append.StagedFile);

            bool ack = Task.Run(() => queue.AckImportBatch(id))
                .WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            Check(!ack && queue.LastError.Length > 0, "Concurrent ACK must report a busy batch");
            if (OperatingSystem.IsWindows())
                Check(!queue.AckImportBatch(id.ToUpperInvariant()), "ACK must respect a leased directory's case aliases");
            Check(File.ReadAllText(indexPath) == original && File.Exists(firstPath) && File.Exists(append.StagingPath),
                "Refused ACK must preserve the index and both files before commit");
            Check(queue.EnqueueBatchWithResult(batch).Ok, "Leased append must commit after refused ACK");
            Check(!queue.AckImportBatch(id), "A committed batch remains busy until its lease is released");
            var committed = System.Text.Json.JsonSerializer.Deserialize(queue.PollPendingBatchesJson(),
                PresentationJsonContext.Default.PendingImportsIndex);
            Check(committed?.Batches.SingleOrDefault()?.Files.Count == 2
                && File.ReadAllBytes(firstPath).AsSpan().SequenceEqual(new byte[] { 1, 2 })
                && File.ReadAllBytes(append.StagingPath).AsSpan().SequenceEqual(new byte[] { 3, 4, 5 }),
                "The committed batch must reference both unchanged files");
        }
        Check(queue.AckImportBatch(id) && queue.LastError.Length == 0
            && !Directory.Exists(Path.Combine(root, id)) && queue.PollPendingBatches().Count == 0,
            "ACK after lease release must remove both the directory and index entry");
    }

    private void TestImportRecoveryDuringOrphanCleanup()
    {
        const string id = "pending";
        string root = Path.Combine(_ownedSaveDir!, "recover_queue");
        string batchDir = Path.Combine(root, id);
        string indexPath = Path.Combine(root, ImportStagingQueue.IndexFileName);
        DateTime aged = DateTime.UtcNow.AddHours(-ImportStagingQueue.DefaultOrphanMaxAgeHours - 2);
        Directory.CreateDirectory(batchDir);
        Directory.SetLastWriteTimeUtc(batchDir, aged);
        using var queue = new ImportStagingQueue();
        using var cleaner = new ImportStagingQueue();
        queue.SetStagingRoot(root);
        cleaner.SetStagingRoot(root);
        using var scanned = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var timeout = TimeSpan.FromSeconds(5);
        cleaner.BeforeOrphanConfirmation = () =>
        {
            scanned.Set();
            if (!resume.Wait(timeout)) throw new TimeoutException("Orphan confirmation was never released");
        };
        var cleanup = Task.Run(() => cleaner.CleanupOrphanStagingDirs());
        string stagedPath;
        try
        {
            Check(scanned.Wait(timeout), "An aged unindexed directory must reach orphan confirmation");
            using var staged = queue.StageBytes(id, "test", "save.bin", [1, 2, 3]);
            Check(staged["ok"].AsBool() && queue.PollPendingBatches().Count == 1,
                "A new batch must be valid before index corruption");
            stagedPath = staged["staging_path"].AsString();
            File.SetLastWriteTimeUtc(stagedPath, aged);
            Directory.SetLastWriteTimeUtc(batchDir, aged);
            File.WriteAllText(indexPath, "{broken");
            Check(queue.PollPendingBatches().Count == 0 && !File.Exists(indexPath),
                "Polling must quarantine the broken index before orphan confirmation");
        }
        finally
        {
            resume.Set();
        }
        Check(cleanup.WaitAsync(timeout).GetAwaiter().GetResult() == 0 && File.Exists(stagedPath),
            "Orphan confirmation must recheck recovery after the unlocked directory scan");
        Check(queue.CleanupOrphanStagingDirs() == 0 && queue.LastError.Length > 0 && File.Exists(stagedPath),
            "An aged pending batch must survive repeated cleanup during recovery");
        if (!File.Exists(stagedPath)) return;

        string backup = Directory.GetFiles(root, ImportStagingQueue.IndexFileName + ".corrupt.*").Single();
        string coldRoot = Path.Combine(_ownedSaveDir!, "cold_queue");
        string coldBatch = Path.Combine(coldRoot, id);
        string coldFile = Path.Combine(coldBatch, "save.bin");
        Directory.CreateDirectory(coldBatch);
        File.Copy(stagedPath, coldFile);
        File.SetLastWriteTimeUtc(coldFile, aged);
        Directory.SetLastWriteTimeUtc(coldBatch, aged);
        string coldBackup = Path.Combine(coldRoot, Path.GetFileName(backup));
        File.Copy(backup, coldBackup);
        using var cold = new ImportStagingQueue();
        cold.SetStagingRoot(coldRoot);
        Check(cold.CleanupOrphanStagingDirs() == 0 && File.Exists(coldFile),
            "A fresh root ledger must detect the backup even with no current index");
        using var next = cold.StageBytes("new_batch", "test", "new.bin", [4]);
        Check(next["ok"].AsBool()
            && cold.PollPendingBatches().Count == 1 && cold.AckImportBatch("new_batch"),
            "Recovery must allow new batches to be staged, polled and acknowledged");
        Check(cold.CleanupOrphanStagingDirs() == 0 && File.Exists(coldFile),
            "A new empty index must not release the recovery hold");
        File.Delete(coldBackup);
        Check(cold.CleanupOrphanStagingDirs() == 1 && !Directory.Exists(coldBatch),
            "A clean index with the recovery backup cleared must allow aged orphan cleanup");

        string cleanRoot = Path.Combine(_ownedSaveDir!, "clean_queue");
        string orphan = Path.Combine(cleanRoot, id);
        Directory.CreateDirectory(orphan);
        Directory.SetLastWriteTimeUtc(orphan, aged);
        using var clean = new ImportStagingQueue();
        clean.SetStagingRoot(cleanRoot);
        Check(clean.CleanupOrphanStagingDirs() == 1 && !Directory.Exists(orphan),
            "An unrelated clean empty queue must still reclaim aged orphans");
    }

    private void TestPathRedactorAndMediaPakDimensionCap(VmController bridge)
    {
        string winUserBase = "C:" + "\\Users\\Alice Smith";
        string redactedWin = PathRedactor.Redact(winUserBase + "\\AppData\\save.json?token=123456");
        Check(!redactedWin.Contains("Alice Smith", StringComparison.Ordinal)
            && !redactedWin.Contains("123456", StringComparison.Ordinal)
            && redactedWin.Contains("<USER_DIR>/", StringComparison.Ordinal)
            && redactedWin.Contains("token=<REDACTED>", StringComparison.Ordinal),
            "PathRedactor must redact Windows spaced user paths and tokens");

        string wslUserBase = "/mnt/c/Us" + "ers/Bob Smith/x";
        string redactedRoot = PathRedactor.Redact("io error at /root/.local/share and " + wslUserBase);
        Check(!redactedRoot.Contains("/root", StringComparison.Ordinal)
            && !redactedRoot.Contains("Bob Smith", StringComparison.Ordinal),
            "PathRedactor must redact /root and /mnt/<drive>/Users paths");

        bool loadedMissing = bridge.LoadPrograms(winUserBase + "\\missing_game\\programs.json");
        Check(!loadedMissing && !bridge.LastError.Contains("Alice Smith", StringComparison.Ordinal),
            "VmController.LoadPrograms must redact user paths in LastError");

        // MediaPakReader must reject PNG IHDR exceeding 8192 dimension or 33,554,432 pixels before decoding.
        string pakDir = Path.Combine(Path.GetTempPath(), "lwsmf-b3-pak-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(pakDir);
        try
        {
            string oversizedPak = Path.Combine(pakDir, "oversized.pak");
            byte[] fakeHugePng = new byte[32];
            fakeHugePng[0] = 0x89; fakeHugePng[1] = 0x50; fakeHugePng[2] = 0x4E; fakeHugePng[3] = 0x47;
            fakeHugePng[4] = 0x0D; fakeHugePng[5] = 0x0A; fakeHugePng[6] = 0x1A; fakeHugePng[7] = 0x0A;
            fakeHugePng[12] = (byte)'I'; fakeHugePng[13] = (byte)'H'; fakeHugePng[14] = (byte)'D'; fakeHugePng[15] = (byte)'R';
            BinaryPrimitives.WriteUInt32BigEndian(fakeHugePng.AsSpan(16, 4), 9000);
            BinaryPrimitives.WriteUInt32BigEndian(fakeHugePng.AsSpan(20, 4), 100);
            File.WriteAllBytes(oversizedPak, BuildSingleEntryMediaPak("picture/huge.png", fakeHugePng));

            using var pak = new MediaPakReader();
            Check(pak.Open(oversizedPak), "Oversized PNG synthetic pack must open");
            using Image? img = pak.ReadImage("picture/huge.png");
            Check(img == null && pak.LastError.Contains("cap", StringComparison.OrdinalIgnoreCase),
                "MediaPakReader must reject images exceeding max dimension 8192");
        }
        finally
        {
            try { Directory.Delete(pakDir, true); } catch (IOException) { }
        }
    }

    private void TestDeltaDecodeBudget()
    {
        static byte[] Delta(string name, byte[] basis, byte[] patch, ushort width, ushort height, bool fullPatch)
        {
            byte[] path = Encoding.UTF8.GetBytes(name);
            byte[] data = new byte[WolfDeltaHeader.HeaderSize + path.Length + patch.Length];
            WolfDeltaHeader.Magic.CopyTo(data);
            data[8] = WolfDeltaHeader.ModeMaskedPatchOverBase;
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), (ushort)path.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), width);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), height);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(20), fullPatch ? width : (ushort)1);
            BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(22), fullPatch ? height : (ushort)1);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(24), MediaPakReader.Crc32(basis));
            path.CopyTo(data, WolfDeltaHeader.HeaderSize);
            patch.CopyTo(data, WolfDeltaHeader.HeaderSize + path.Length);
            return data;
        }

        byte[] expected = [11, 22, 33, 255];
        using var pixel = Image.CreateFromData(1, 1, false, Image.Format.Rgba8, expected);
        byte[] png = pixel.SavePngToBuffer();
        using var blank = Image.CreateFromData(1, 1, false, Image.Format.Rgba8, new byte[4]);
        byte[] basis = blank.SavePngToBuffer();
        byte[] large = Delta("base.png", basis, BuildPngIhdr(8192, 4095), 8192, 4095, true);
        byte[] outer = Delta("large.png", large, png, 8192, 4095, false);
        byte[] mismatch = Delta("base.png", basis, BuildPngIhdr(8192, 4096), 1, 1, false);
        byte[] normal = Delta("base.png", basis, png, 1, 1, true);
        string packPath = Path.Combine(_ownedSaveDir!, "decode-budget.pak");
        WriteSyntheticMediaPak(packPath, [
            ("base.png", basis, MediaPakReader.Crc32(basis)),
            ("large.png", large, MediaPakReader.Crc32(large)),
            ("outer.png", outer, MediaPakReader.Crc32(outer)),
            ("mismatch.png", mismatch, MediaPakReader.Crc32(mismatch)),
            ("normal.png", normal, MediaPakReader.Crc32(normal)),
        ]);

        using var mobile = new MediaPakReader(isMobile: true);
        Check(mobile.Open(packPath), "Mobile delta budget fixture must open");
        using var rejected = mobile.ReadImage("outer.png", out string? error);
        Check(rejected == null && error?.Contains("decode memory budget") == true,
            "The inner patch must exceed the chain budget before reaching the PNG decoder");
        using var invalid = mobile.ReadImage("mismatch.png", out error);
        Check(invalid == null && error?.Contains("patch size mismatch") == true,
            "Patch headers must match the reserved dimensions before decoding");
        using var uncached = new MediaPakReader(1, 0, 0);
        Check(uncached.Open(packPath), "Uncached delta fixture must open");
        foreach (var reader in new[] { mobile, mobile, uncached })
        {
            using var output = reader.ReadImage("normal.png", out error);
            Check(error == null && output != null && output.GetData().SequenceEqual(expected),
                "Cached and owned canvases must reconstruct masked pixels after a failed decode");
        }
    }

    private void TestModVfsBridgeLockedConfigFallbacks()
    {
        string modDir = Path.Combine(Path.GetTempPath(), "lwsmf-mod-lock-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(modDir);
        try
        {
            string modFolder = Path.Combine(modDir, "GoodMod");
            Directory.CreateDirectory(Path.Combine(modFolder, "Picture"));
            File.WriteAllBytes(Path.Combine(modFolder, "Picture", "probe.png"), new byte[] { 1, 2, 3, 4 });

            var modBridge = new ModVfsBridge();
            ModConfigFileDto initialCfg = ModConfigStore.SyncWithDirectory(modDir);
            ModConfigStore.Save(modDir, initialCfg);

            string configPath = ModConfigStore.GetConfigPath(modDir);
            using (var lockStream = new FileStream(configPath, FileMode.Open, System.IO.FileAccess.ReadWrite, FileShare.None))
            {
                Check(!modBridge.HasAnyEnabledMod(modDir) && !string.IsNullOrEmpty(modBridge.LastError),
                    "HasAnyEnabledMod must return false and record LastError when mods_config.json is locked");
                Check(!modBridge.LastError.Contains(modDir, StringComparison.OrdinalIgnoreCase)
                    || PathRedactor.Redact(modDir) == modDir,
                    "HasAnyEnabledMod LastError must be redacted");

                Check(!modBridge.MountFromModsDir(modDir, false)
                    && modBridge.MountedModCount == 0
                    && !string.IsNullOrEmpty(modBridge.LastError),
                    "MountFromModsDir must return false with 0 mounted mods and record LastError when mods_config.json is locked");

                Godot.Collections.Array lockedList = modBridge.GetModList(modDir);
                Check(lockedList.Count == 0 && !string.IsNullOrEmpty(modBridge.LastError),
                    "GetModList must return empty array and record LastError when mods_config.json is locked");
            }

            Check(modBridge.HasAnyEnabledMod(modDir) && string.IsNullOrEmpty(modBridge.LastError),
                "HasAnyEnabledMod must recover and clear LastError after lock is released");
            Check(modBridge.GetModList(modDir).Count == 1 && string.IsNullOrEmpty(modBridge.LastError),
                "GetModList must return synced mod entry after lock is released");
            Check(modBridge.MountFromModsDir(modDir, false) && modBridge.HasFile("Picture/probe.png"),
                "MountFromModsDir must mount GoodMod after lock is released");
            modBridge.Close();
        }
        finally
        {
            try { Directory.Delete(modDir, true); } catch (IOException) { }
        }
    }

    private sealed class ChunkedReadStream(byte[] data, int maxChunk) : Stream
    {
        private readonly byte[] _data = data;
        private readonly int _maxChunk = Math.Max(1, maxChunk);
        private int _pos;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= _data.Length || count <= 0) return 0;
            int n = Math.Min(Math.Min(count, _maxChunk), _data.Length - _pos);
            Buffer.BlockCopy(_data, _pos, buffer, offset, n);
            _pos += n;
            return n;
        }

        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private void TestMultipartStreamReaderDirect()
    {
        const string boundary = "bnd-1234";
        int touches = 0;

        // Valid multi-part payload with preamble, split across tiny 3-byte reads to exercise boundary overlap.
        string validPayload =
            "preamble\r\n" +
            $"--{boundary}\r\n" +
            "Content-Disposition: form-data; name=\"note\"\r\n\r\n" +
            "hello" +
            $"\r\n--{boundary}\r\n" +
            "Content-Disposition: form-data; name=\"file\"; filename=\"a.zip\"\r\n" +
            "Content-Type: application/zip\r\n\r\n" +
            "PK\x03\x04payload-bytes" +
            $"\r\n--{boundary}--\r\n";
        using (var body = new ChunkedReadStream(Encoding.UTF8.GetBytes(validPayload), maxChunk: 3))
        {
            var reader = new LanSaveUploadServer.MultipartStreamReader(body, boundary, () => touches++);
            Check(reader.MoveToFirstPart() && reader.HasCurrentPart,
                "MultipartStreamReader.MoveToFirstPart must locate first part after preamble");
            Dictionary<string, string> h1 = reader.ReadPartHeaders(1024);
            Check(h1.ContainsKey("Content-Disposition") && h1["Content-Disposition"].Contains("name=\"note\"", StringComparison.Ordinal),
                "MultipartStreamReader must parse first part headers");
            using (Stream part1 = reader.OpenPartBodyStream())
            {
                Check(part1.CanRead && !part1.CanSeek && !part1.CanWrite,
                    "MultipartPartBodyStream must report read-only non-seekable capabilities");
                using var ms = new MemoryStream();
                part1.CopyTo(ms);
                Check(Encoding.UTF8.GetString(ms.ToArray()) == "hello",
                    "MultipartStreamReader must preserve exact body across 3-byte chunk boundaries");
                // Calling Read after end-of-part must return 0 cleanly.
                Check(part1.Read(new byte[4], 0, 4) == 0,
                    "MultipartPartBodyStream must stay at EOF after boundary");
            }
            Check(reader.AdvanceAfterPartEnd() && reader.HasCurrentPart,
                "MultipartStreamReader.AdvanceAfterPartEnd must advance to second part");

            Dictionary<string, string> h2 = reader.ReadPartHeaders(1024);
            Check(h2.TryGetValue("Content-Type", out string? ct) && ct == "application/zip",
                "MultipartStreamReader must parse second part Content-Type header");
            using (Stream part2 = reader.OpenPartBodyStream())
            using (var ms2 = new MemoryStream())
            {
                part2.CopyTo(ms2);
                Check(Encoding.UTF8.GetString(ms2.ToArray()) == "PK\x03\x04payload-bytes",
                    "MultipartStreamReader must read second part payload cleanly");
            }
            Check(!reader.AdvanceAfterPartEnd() && !reader.HasCurrentPart,
                "MultipartStreamReader must stop on closing -- boundary");
            Check(touches > 0, "MultipartStreamReader must invoke activity callback while reading body");
        }

        // Empty multipart body (--boundary--) returns false immediately.
        using (var emptyBody = new MemoryStream(Encoding.ASCII.GetBytes($"--{boundary}--\r\n")))
        {
            var reader = new LanSaveUploadServer.MultipartStreamReader(emptyBody, boundary, () => { });
            Check(!reader.MoveToFirstPart() && !reader.HasCurrentPart,
                "MultipartStreamReader must return false for immediate closing boundary");
        }

        // Oversized part header throws UploadRejectException.
        string bigHeader = $"--{boundary}\r\nX-Big: {new string('A', 128)}\r\n\r\nbody\r\n--{boundary}--\r\n";
        using (var ms = new MemoryStream(Encoding.ASCII.GetBytes(bigHeader)))
        {
            var reader = new LanSaveUploadServer.MultipartStreamReader(ms, boundary, () => { });
            Check(reader.MoveToFirstPart(), "MoveToFirstPart succeeds before header-size check");
            bool rejected = false;
            try { _ = reader.ReadPartHeaders(64); }
            catch (Exception ex) when (ex.GetType().Name == "UploadRejectException") { rejected = true; }
            Check(rejected, "MultipartStreamReader must reject oversized part headers");
        }

        // Too many part header lines (>32) throws UploadRejectException.
        var manyHeaders = new StringBuilder($"--{boundary}\r\n");
        for (int i = 0; i < 33; i++) manyHeaders.Append($"X-H{i}: v\r\n");
        manyHeaders.Append($"\r\nbody\r\n--{boundary}--\r\n");
        using (var ms = new MemoryStream(Encoding.ASCII.GetBytes(manyHeaders.ToString())))
        {
            var reader = new LanSaveUploadServer.MultipartStreamReader(ms, boundary, () => { });
            Check(reader.MoveToFirstPart(), "MoveToFirstPart succeeds before header-count check");
            bool rejected = false;
            try { _ = reader.ReadPartHeaders(4096); }
            catch (Exception ex) when (ex.GetType().Name == "UploadRejectException") { rejected = true; }
            Check(rejected, "MultipartStreamReader must reject >32 part header lines");
        }

        // Duplicate single-value part header throws UploadRejectException.
        string dupHeader =
            $"--{boundary}\r\n" +
            "Content-Disposition: form-data; name=\"a\"\r\n" +
            "Content-Disposition: form-data; name=\"b\"\r\n\r\n" +
            $"x\r\n--{boundary}--\r\n";
        using (var ms = new MemoryStream(Encoding.ASCII.GetBytes(dupHeader)))
        {
            var reader = new LanSaveUploadServer.MultipartStreamReader(ms, boundary, () => { });
            Check(reader.MoveToFirstPart(), "MoveToFirstPart succeeds before duplicate header check");
            bool rejected = false;
            try { _ = reader.ReadPartHeaders(1024); }
            catch (Exception ex) when (ex.GetType().Name == "UploadRejectException") { rejected = true; }
            Check(rejected, "MultipartStreamReader must reject duplicate Content-Disposition header");
        }

        // Malformed part header (missing colon) throws UploadRejectException.
        string badHeader = $"--{boundary}\r\nNotAHeader\r\n\r\nx\r\n--{boundary}--\r\n";
        using (var ms = new MemoryStream(Encoding.ASCII.GetBytes(badHeader)))
        {
            var reader = new LanSaveUploadServer.MultipartStreamReader(ms, boundary, () => { });
            Check(reader.MoveToFirstPart(), "MoveToFirstPart succeeds before malformed header check");
            bool rejected = false;
            try { _ = reader.ReadPartHeaders(1024); }
            catch (Exception ex) when (ex.GetType().Name == "UploadRejectException") { rejected = true; }
            Check(rejected, "MultipartStreamReader must reject malformed part headers without colon");
        }

        // DrainCurrentPart rejects fields exceeding maxBytes.
        string longField = $"--{boundary}\r\nContent-Disposition: form-data; name=\"f\"\r\n\r\n0123456789\r\n--{boundary}--\r\n";
        using (var ms = new MemoryStream(Encoding.ASCII.GetBytes(longField)))
        {
            var reader = new LanSaveUploadServer.MultipartStreamReader(ms, boundary, () => { });
            Check(reader.MoveToFirstPart(), "MoveToFirstPart succeeds before DrainCurrentPart");
            _ = reader.ReadPartHeaders(1024);
            bool rejected = false;
            try { reader.DrainCurrentPart(5); }
            catch (Exception ex) when (ex.GetType().Name == "UploadRejectException") { rejected = true; }
            Check(rejected, "MultipartStreamReader.DrainCurrentPart must enforce maxBytes");
        }

        // Truncated part headers and truncated body throw InvalidDataException.
        using (var ms = new MemoryStream(Encoding.ASCII.GetBytes($"--{boundary}\r\nX-A: 1")))
        {
            var reader = new LanSaveUploadServer.MultipartStreamReader(ms, boundary, () => { });
            Check(reader.MoveToFirstPart(), "MoveToFirstPart succeeds before truncated header read");
            bool threw = false;
            try { _ = reader.ReadPartHeaders(1024); }
            catch (InvalidDataException) { threw = true; }
            Check(threw, "MultipartStreamReader must throw InvalidDataException on truncated headers");
        }

        using (var ms = new MemoryStream(Encoding.ASCII.GetBytes($"--{boundary}\r\nX-A: 1\r\n\r\nunterminated")))
        {
            var reader = new LanSaveUploadServer.MultipartStreamReader(ms, boundary, () => { });
            Check(reader.MoveToFirstPart(), "MoveToFirstPart succeeds before truncated body read");
            _ = reader.ReadPartHeaders(1024);
            bool threw = false;
            try { reader.DrainCurrentPart(1024); }
            catch (InvalidDataException) { threw = true; }
            Check(threw, "MultipartStreamReader must throw InvalidDataException on missing closing boundary");
        }

        // Bad boundary suffix throws InvalidDataException.
        using (var ms = new MemoryStream(Encoding.ASCII.GetBytes($"--{boundary}XX")))
        {
            var reader = new LanSaveUploadServer.MultipartStreamReader(ms, boundary, () => { });
            bool threw = false;
            try { _ = reader.MoveToFirstPart(); }
            catch (InvalidDataException) { threw = true; }
            Check(threw, "MultipartStreamReader must reject invalid boundary suffix");
        }

        // LF-only boundary suffix is accepted for non-CRLF clients.
        string lfOnly = $"--{boundary}\nContent-Disposition: form-data; name=\"k\"\r\n\r\nv\r\n--{boundary}--\r\n";
        using (var ms = new MemoryStream(Encoding.ASCII.GetBytes(lfOnly)))
        {
            var reader = new LanSaveUploadServer.MultipartStreamReader(ms, boundary, () => { });
            Check(reader.MoveToFirstPart(), "MultipartStreamReader must accept LF-only boundary suffix");
            _ = reader.ReadPartHeaders(1024);
            using var part = reader.OpenPartBodyStream();
            using var outMs = new MemoryStream();
            part.CopyTo(outMs);
            Check(Encoding.UTF8.GetString(outMs.ToArray()) == "v",
                "MultipartStreamReader must decode LF-only part body");
            Check(!reader.AdvanceAfterPartEnd(), "MultipartStreamReader must finish LF-only closing boundary");
        }
    }

    private void TestPathRedactorRules()
    {
        // JSON-escaped Windows double-backslash paths.
        string jsonEscapedWin = "{\"error\":\"cannot open C:\\\\Users\\\\Alice\\\\save.json\"}";
        string redactedWin = PathRedactor.Redact(jsonEscapedWin);
        Check(!redactedWin.Contains("Alice", StringComparison.Ordinal)
            && redactedWin.Contains("<USER_DIR>/save.json", StringComparison.Ordinal),
            $"PathRedactor must redact JSON-escaped Windows paths (got: {redactedWin})");

        string jsonEscapedNoSlash = "{\"dir\":\"C:\\\\Users\\\\Alice\"}";
        string redactedNoSlash = PathRedactor.Redact(jsonEscapedNoSlash);
        Check(!redactedNoSlash.Contains("Alice", StringComparison.Ordinal)
            && redactedNoSlash.Contains("<USER_DIR>", StringComparison.Ordinal),
            $"PathRedactor must redact JSON-escaped Windows dir without trailing slash (got: {redactedNoSlash})");

        // Case-insensitive Unix /users and /home paths (macOS APFS).
        string lowerUsers = PathRedactor.Redact("failed reading /users/Alice/Documents/save_01.json");
        Check(!lowerUsers.Contains("Alice", StringComparison.Ordinal)
            && lowerUsers.Contains("<USER_DIR>/Documents/save_01.json", StringComparison.Ordinal),
            $"PathRedactor must redact case-insensitive /users/ paths (got: {lowerUsers})");

        string upperHome = PathRedactor.Redact("failed reading /HOME/Bob/file.txt");
        Check(!upperHome.Contains("Bob", StringComparison.Ordinal)
            && upperHome.Contains("<USER_DIR>/file.txt", StringComparison.Ordinal),
            $"PathRedactor must redact case-insensitive /HOME/ paths (got: {upperHome})");
    }

    private void TestLanPeerDiscoveryScanStopStress()
    {
        var unobserved = new List<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> handler = (_, args) =>
        {
            lock (unobserved)
            {
                unobserved.Add(args.Exception);
            }
            args.SetObserved();
        };
        TaskScheduler.UnobservedTaskException += handler;
        try
        {
            using var discovery = new LanPeerDiscovery();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            for (int i = 0; i < 30; i++)
            {
                if (discovery.Start(18080, 1, "R3StressPeer", "ios", "1.0", "", 0))
                {
                    discovery.TriggerScanNow();
                    discovery.TriggerScanNow();
                    discovery.Stop();
                }
            }
            sw.Stop();
            Check(sw.ElapsedMilliseconds < 5000,
                $"LanPeerDiscovery.Stop() must drain non-blockingly under TriggerScanNow stress (took {sw.ElapsedMilliseconds} ms)");
            Check(!discovery.IsRunning(), "LanPeerDiscovery must not report running after Stop()");

            // Allow background drain tasks to settle, then collect GC to surface any unobserved exceptions.
            Thread.Sleep(250);
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();

            lock (unobserved)
            {
                Check(unobserved.Count == 0,
                    $"LanPeerDiscovery TriggerScanNow()+Stop() stress raised {unobserved.Count} unobserved task exception(s)");
            }
        }
        catch (ObjectDisposedException ex)
        {
            Check(false, $"LanPeerDiscovery TriggerScanNow()+Stop() stress threw ObjectDisposedException: {ex.Message}");
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= handler;
        }
    }

    private void TestImportStagingQueueDirectoryErrorSafety()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "lwsmf-r3-stage-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            // A regular file blocks Directory.CreateDirectory beneath it with IOException on all OSes without admin tricks.
            string blockerFile = Path.Combine(tmpDir, "blocker.tmp");
            File.WriteAllBytes(blockerFile, new byte[] { 1, 2, 3 });
            string invalidRoot = Path.Combine(blockerFile, "stage");

            byte[] payload = Encoding.UTF8.GetBytes("{\"ok\":true}");
            using (var ms1 = new MemoryStream(payload))
            {
                bool ok = ImportStagingQueue.StageStream(
                    ms1, invalidRoot, "batch_r3", "save_01.json", "application/json",
                    payload.Length, out _, out string syncErr);
                Check(!ok && !string.IsNullOrWhiteSpace(syncErr),
                    "StageStream must return (false, error) when stagingRoot cannot be created");
                Check(!syncErr.Contains(tmpDir, StringComparison.OrdinalIgnoreCase) || PathRedactor.Redact(tmpDir) == tmpDir,
                    $"StageStream directory error must be redacted (got: {syncErr})");
            }

            using (var ms2 = new MemoryStream(payload))
            {
                var asyncRes = ImportStagingQueue.StageStreamAsync(
                    ms2, invalidRoot, "batch_r3_async", "save_01.json", "application/json",
                    payload.Length, CancellationToken.None, TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                Check(!asyncRes.Ok && !string.IsNullOrWhiteSpace(asyncRes.Error),
                    "StageStreamAsync must return (false, error) when stagingRoot cannot be created");
                Check(!asyncRes.Error.Contains(tmpDir, StringComparison.OrdinalIgnoreCase) || PathRedactor.Redact(tmpDir) == tmpDir,
                    $"StageStreamAsync directory error must be redacted (got: {asyncRes.Error})");
            }

            var stageQ = new ImportStagingQueue();
            stageQ.SetStagingRoot(invalidRoot);
            int removed = stageQ.CleanupOrphanStagingDirs();
            Check(removed == 0, "CleanupOrphanStagingDirs on non-existent/invalid root must safely return 0");
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch (IOException) { }
        }
    }

    private void TestRound3BridgeErrorRedactionAndDefaultSavePath(VmController bridge, Godot.Control uiStub)
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "lwsmf-r3-bridges-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        string? prevScratch = System.Environment.GetEnvironmentVariable("LWsmf_SAVE_DIR");
        try
        {
            string winUserPrefix = OperatingSystem.IsWindows()
                ? "C:\\Users\\Alice\\r3_missing"
                : "/users/Alice/r3_missing";

            // 1. MediaPakReader Open / Read error redaction.
            using (var pak = new MediaPakReader())
            {
                bool opened = pak.Open(Path.Combine(winUserPrefix, "media.pak"));
                Check(!opened && !string.IsNullOrEmpty(pak.LastError),
                    "MediaPakReader.Open on missing user path must set LastError");
                Check(!pak.LastError.Contains("Alice", StringComparison.Ordinal),
                    $"MediaPakReader.LastError must redact user path (got: {pak.LastError})");
            }

            // 2. TerrainBridge LoadForMap / LoadMapFromTiles must catch & not throw on bad files.
            var terrain = new TerrainBridge();
            try
            {
                Check(!terrain.LoadForMap(1, Path.Combine(winUserPrefix, "programs.json")),
                    "TerrainBridge.LoadForMap on missing path must return false cleanly");
                Check(!terrain.LoadMapFromTiles(1, Path.Combine(winUserPrefix, "map_tiles.json"), ""),
                    "TerrainBridge.LoadMapFromTiles on missing path must return false cleanly");
            }
            finally
            {
                terrain.Free();
            }

            // 3. ModVfsBridge error redaction across InspectZipForMod / ImportModZip / GetMountErrors.
            string lockedZip = Path.Combine(tmpDir, "locked_mod.zip");
            File.WriteAllBytes(lockedZip, new byte[] { (byte)'P', (byte)'K', 5, 6, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
            using (var modBridge = new ModVfsBridge())
            using (var lockStream = new FileStream(lockedZip, FileMode.Open, System.IO.FileAccess.ReadWrite, FileShare.None))
            {
                Godot.Collections.Dictionary inspect = modBridge.InspectZipForMod(lockedZip);
                string inspectErr = inspect["error"].AsString();
                Check(!inspect["ok"].AsBool() && !string.IsNullOrEmpty(inspectErr),
                    "ModVfsBridge.InspectZipForMod on locked file must return error");
                Check(!inspectErr.Contains(tmpDir, StringComparison.OrdinalIgnoreCase) || PathRedactor.Redact(tmpDir) == tmpDir,
                    $"ModVfsBridge.InspectZipForMod error must be redacted (got: {inspectErr})");

                Godot.Collections.Dictionary importRes = modBridge.ImportModZip(tmpDir, lockedZip);
                string importErr = importRes["error"].AsString();
                Check(!importRes["ok"].AsBool() && !string.IsNullOrEmpty(importErr),
                    "ModVfsBridge.ImportModZip on locked file must return error");
                Check(!importErr.Contains(tmpDir, StringComparison.OrdinalIgnoreCase) || PathRedactor.Redact(tmpDir) == tmpDir,
                    $"ModVfsBridge.ImportModZip error must be redacted (got: {importErr})");
            }

            // 4. GameSessionController ProbeSaveFile / ValidateRetailSave redaction and DefaultSavePath boundary.
            string lockedSav = Path.Combine(tmpDir, "locked.sav");
            File.WriteAllBytes(lockedSav, new byte[] { 1, 2, 3, 4 });
            var ctrl = new GameSessionController();
            AddChild(ctrl);
            try
            {
                using (var lockStream = new FileStream(lockedSav, FileMode.Open, System.IO.FileAccess.ReadWrite, FileShare.None))
                {
                    string probeJson = ctrl.ProbeSaveFile(lockedSav);
                    Check(!probeJson.Contains(tmpDir, StringComparison.OrdinalIgnoreCase) || PathRedactor.Redact(tmpDir) == tmpDir,
                        $"GameSessionController.ProbeSaveFile must redact host paths in JSON output (got: {probeJson})");

                    string valErr = ctrl.ValidateRetailSave(lockedSav);
                    Check(!string.IsNullOrEmpty(valErr)
                        && (!valErr.Contains(tmpDir, StringComparison.OrdinalIgnoreCase) || PathRedactor.Redact(tmpDir) == tmpDir),
                        $"GameSessionController.ValidateRetailSave must redact host paths (got: {valErr})");
                }

                // DefaultSavePath must not throw across GodotSharp boundary if LWsmf_SAVE_DIR points to a file.
                string blockerFile = Path.Combine(tmpDir, "save_dir_blocker.txt");
                File.WriteAllText(blockerFile, "not a directory");
                System.Environment.SetEnvironmentVariable("LWsmf_SAVE_DIR", blockerFile);
                string quickPath = ctrl.QuickSavePath();
                string bgPath = ctrl.BgResumePath();
                Check(!string.IsNullOrEmpty(quickPath) && !string.IsNullOrEmpty(bgPath),
                    "DefaultSavePath callers (QuickSavePath/BgResumePath) must not throw when Directory.CreateDirectory fails");
            }
            finally
            {
                System.Environment.SetEnvironmentVariable("LWsmf_SAVE_DIR", prevScratch);
                ctrl.QueueFree();
            }

            _ = bridge;
            _ = uiStub;
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("LWsmf_SAVE_DIR", prevScratch);
            try { Directory.Delete(tmpDir, true); } catch (IOException) { }
        }
    }

    private static string SendRawHttpRequest(string host, int port, string rawRequest)
    {
        using var tcp = new TcpClient();
        tcp.ReceiveTimeout = 5000;
        tcp.SendTimeout = 5000;
        tcp.Connect(host, port);
        using NetworkStream ns = tcp.GetStream();
        byte[] reqBytes = Encoding.UTF8.GetBytes(rawRequest);
        ns.Write(reqBytes, 0, reqBytes.Length);
        ns.Flush();
        using var ms = new MemoryStream();
        byte[] buf = new byte[4096];
        while (true)
        {
            int n = ns.Read(buf, 0, buf.Length);
            if (n <= 0) break;
            ms.Write(buf, 0, n);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static byte[] BuildSingleEntryMediaPak(string entryPath, byte[] payload)
    {
        const ulong HeaderSize = 32;
        const int IndexFixed = 22;
        byte[] pathBytes = Encoding.UTF8.GetBytes(entryPath);
        int paddedPayloadLen = (payload.Length + 15) & ~15;
        ulong indexOffset = HeaderSize + (ulong)paddedPayloadLen;
        int indexSize = IndexFixed + pathBytes.Length;

        byte[] encodedPayload = new byte[paddedPayloadLen];
        payload.CopyTo(encodedPayload, 0);
        MediaPakReader.XorBytes(encodedPayload.AsSpan(0, payload.Length), HeaderSize);

        uint crc = ComputeCrc32(payload);
        byte[] index = new byte[indexSize];
        BinaryPrimitives.WriteUInt16LittleEndian(index.AsSpan(0, 2), (ushort)pathBytes.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(index.AsSpan(2, 8), HeaderSize);
        BinaryPrimitives.WriteUInt64LittleEndian(index.AsSpan(10, 8), (ulong)payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(index.AsSpan(18, 4), crc);
        pathBytes.CopyTo(index, IndexFixed);
        MediaPakReader.XorBytes(index, indexOffset);

        byte[] pak = new byte[(int)indexOffset + indexSize];
        "WOLFMPK1"u8.CopyTo(pak);
        BinaryPrimitives.WriteUInt16LittleEndian(pak.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(pak.AsSpan(10, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(pak.AsSpan(12, 4), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(pak.AsSpan(16, 8), indexOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(pak.AsSpan(24, 8), (ulong)indexSize);
        encodedPayload.CopyTo(pak, (int)HeaderSize);
        index.CopyTo(pak, (int)indexOffset);
        return pak;
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int b = 0; b < 8; b++)
            {
                crc = (crc & 1u) != 0 ? (crc >> 1) ^ 0xEDB88320u : (crc >> 1);
            }
        }
        return ~crc;
    }

    private static async Task<string> ReadHttpRequestHeadAsync(NetworkStream ns, CancellationToken ct)
    {
        byte[] buf = new byte[4096];
        int filled = 0;
        while (filled < buf.Length)
        {
            int n = await ns.ReadAsync(buf.AsMemory(filled, buf.Length - filled), ct).ConfigureAwait(false);
            if (n <= 0) break;
            filled += n;
            string s = Encoding.ASCII.GetString(buf, 0, filled);
            int idx = s.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (idx >= 0) return s[..idx];
        }
        return Encoding.ASCII.GetString(buf, 0, filled);
    }

    private void TestRound4PresentationAuditRegressions(SessionHarness harness, VmController bridge, Godot.Control uiStub)
    {
        // 1. TryValidateImageHeaderDimensions: oversized (16383x16383) & corrupt fail-closed, valid small pass.
        Check(!MediaPakReader.TryValidateImageHeaderDimensions(BuildWebpVp8x(16383, 16383), "webp", out _),
            "WebP VP8X 16383x16383 must fail pre-decode dimension cap");
        Check(MediaPakReader.TryValidateImageHeaderDimensions(BuildWebpVp8x(64, 64), "webp", out _),
            "WebP VP8X 64x64 must pass pre-decode validation");

        Check(!MediaPakReader.TryValidateImageHeaderDimensions(BuildWebpVp8l(16383, 16383), "webp", out _),
            "WebP VP8L 16383x16383 must fail pre-decode dimension cap");
        Check(MediaPakReader.TryValidateImageHeaderDimensions(BuildWebpVp8l(64, 64), "webp", out _),
            "WebP VP8L 64x64 must pass pre-decode validation");

        Check(!MediaPakReader.TryValidateImageHeaderDimensions(BuildWebpVp8(16383, 16383), "webp", out _),
            "WebP VP8 16383x16383 must fail pre-decode dimension cap");
        Check(MediaPakReader.TryValidateImageHeaderDimensions(BuildWebpVp8(64, 64), "webp", out _),
            "WebP VP8 64x64 must pass pre-decode validation");

        Check(!MediaPakReader.TryValidateImageHeaderDimensions(BuildJpegSof0(16383, 16383), "jpg", out _),
            "JPEG SOF0 16383x16383 must fail pre-decode dimension cap");
        Check(MediaPakReader.TryValidateImageHeaderDimensions(BuildJpegSof0(64, 64), "jpeg", out _),
            "JPEG SOF0 64x64 must pass pre-decode validation");

        Check(!MediaPakReader.TryValidateImageHeaderDimensions(BuildBmpV2(16383, 16383), "bmp", out _),
            "BMP v2 (dibSize=12) 16383x16383 must fail pre-decode dimension cap");
        Check(MediaPakReader.TryValidateImageHeaderDimensions(BuildBmpV2(64, 64), "bmp", out _),
            "BMP v2 (dibSize=12) 64x64 must pass pre-decode validation");

        Check(!MediaPakReader.TryValidateImageHeaderDimensions(BuildPngIhdr(16383, 16383), "png", out _),
            "PNG IHDR 16383x16383 must fail pre-decode dimension cap");
        Check(MediaPakReader.TryValidateImageHeaderDimensions(BuildPngIhdr(64, 64), "png", out _),
            "PNG IHDR 64x64 must pass pre-decode validation");

        Check(!MediaPakReader.TryValidateImageHeaderDimensions(BuildTga(16383, 16383), "tga", out _),
            "TGA 16383x16383 must fail pre-decode dimension cap");
        Check(MediaPakReader.TryValidateImageHeaderDimensions(BuildTga(64, 64), "tga", out _),
            "TGA 64x64 must pass pre-decode validation");

        // Fail-closed on corrupt / truncated headers.
        byte[] badWebp = BuildWebpVp8x(64, 64);
        badWebp[15] = (byte)'Z';
        Check(!MediaPakReader.TryValidateImageHeaderDimensions(badWebp, "webp", out _),
            "Corrupt WebP FourCC must fail-closed");
        byte[] badVp8l = BuildWebpVp8l(64, 64);
        badVp8l[20] = 0x00;
        Check(!MediaPakReader.TryValidateImageHeaderDimensions(badVp8l, "webp", out _),
            "Corrupt WebP VP8L signature must fail-closed");
        byte[] badVp8Key = BuildWebpVp8(64, 64);
        badVp8Key[24] = 0x00;
        Check(!MediaPakReader.TryValidateImageHeaderDimensions(badVp8Key, "webp", out _),
            "Corrupt WebP VP8 start code must fail-closed");
        byte[] truncatedJpg = new byte[] { 0xFF, 0xD8, 0xFF, 0xDA, 0x00, 0x02 };
        Check(!MediaPakReader.TryValidateImageHeaderDimensions(truncatedJpg, "jpg", out _),
            "JPEG with SOS before SOF must fail-closed");
        Check(!MediaPakReader.TryValidateImageHeaderDimensions(new byte[] { 0xFF, 0xD8, 0x12, 0x34 }, "jpg", out _),
            "Corrupt JPEG marker stream must fail-closed");
        Check(!MediaPakReader.TryValidateImageHeaderDimensions(new byte[] { 1, 2, 3, 4 }, "gif", out _),
            "Unsupported image format must fail-closed");

        // 2. PathRedactor JSON-escaped UNC & ProbeSaveFile Error redaction.
        string rawUnc = @"\\fileserver\alice\save.sav";
        string jsonUnc = "{\"error\":\"cannot open \\\\\\\\fileserver\\\\alice\\\\save.sav\"}";
        string redactedRawUnc = PathRedactor.Redact(rawUnc);
        string redactedJsonUnc = PathRedactor.Redact(jsonUnc);
        Check(!redactedRawUnc.Contains("fileserver", StringComparison.Ordinal)
            && !redactedRawUnc.Contains("alice", StringComparison.Ordinal)
            && redactedRawUnc.Contains("<UNC_PATH>/save.sav", StringComparison.Ordinal),
            $"PathRedactor must redact raw UNC path (got: {redactedRawUnc})");
        Check(!redactedJsonUnc.Contains("fileserver", StringComparison.Ordinal)
            && !redactedJsonUnc.Contains("alice", StringComparison.Ordinal)
            && redactedJsonUnc.Contains("<UNC_PATH>/save.sav", StringComparison.Ordinal),
            $"PathRedactor must redact JSON-escaped UNC path (got: {redactedJsonUnc})");

        // 3. ModVfsBridge.DeleteMod + ReadImage thread-safety & pre-validation.
        string modsDir = Path.Combine(Path.GetTempPath(), "lwsmf-r4-mods-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(modsDir);
        try
        {
            string modA = Path.Combine(modsDir, "ModA");
            string modB = Path.Combine(modsDir, "ModB");
            string modC = Path.Combine(modsDir, "ModC");
            Directory.CreateDirectory(Path.Combine(modA, "Picture"));
            Directory.CreateDirectory(Path.Combine(modB, "Picture"));
            Directory.CreateDirectory(Path.Combine(modC, "Picture"));
            File.WriteAllBytes(Path.Combine(modA, "Picture", "a.webp"), BuildWebpVp8x(16383, 16383));
            File.WriteAllBytes(Path.Combine(modB, "Picture", "b.png"), BuildPngIhdr(64, 64));
            File.WriteAllBytes(Path.Combine(modC, "Picture", "c.png"), BuildPngIhdr(64, 64));

            ModConfigFileDto cfg = ModConfigStore.SyncWithDirectory(modsDir);
            string modAId = "";
            string modBId = "";
            string modCId = "";
            foreach (ModEntryDto entry in cfg.Mods)
            {
                if (entry.SourcePath.Contains("ModA", StringComparison.Ordinal)) { entry.Enabled = true; modAId = entry.Id; }
                else if (entry.SourcePath.Contains("ModB", StringComparison.Ordinal)) { entry.Enabled = true; modBId = entry.Id; }
                else if (entry.SourcePath.Contains("ModC", StringComparison.Ordinal)) { entry.Enabled = false; modCId = entry.Id; }
            }
            ModConfigStore.Save(modsDir, cfg);

            using var modBridge = new ModVfsBridge();
            Check(modBridge.MountFromModsDir(modsDir, false) && modBridge.MountedModCount == 2,
                "ModVfsBridge must mount ModA and ModB (2 enabled mods)");

            // ReadImage rejects oversized WebP before decode and leaves LastError untouched.
            modBridge.ImportModZip(modsDir, Path.Combine(modsDir, "missing_sentinel.zip"));
            string sentinelErr = modBridge.LastError;
            Check(!string.IsNullOrEmpty(sentinelErr), "Setup sentinel LastError failed");
            using Image? rejectedModImg = modBridge.ReadImage("Picture/a.webp");
            Check(rejectedModImg == null, "ModVfsBridge.ReadImage must reject 16383x16383 WebP VP8X");
            Check(modBridge.LastError == sentinelErr,
                $"ModVfsBridge.ReadImage must not mutate LastError on failure (expected '{sentinelErr}', got '{modBridge.LastError}')");

            // Deleting unmounted/disabled ModC must NOT close active VFS.
            Check(modBridge.DeleteMod(modsDir, modCId), "DeleteMod on disabled ModC must succeed");
            Check(modBridge.MountedModCount == 2 && modBridge.HasFile("Picture/a.webp") && modBridge.HasFile("Picture/b.png"),
                "DeleteMod on unmounted ModC must keep active VFS mounted");

            // Deleting mounted ModA must close, delete, and re-mount remaining enabled ModB.
            Check(modBridge.DeleteMod(modsDir, modAId), "DeleteMod on mounted ModA must succeed");
            Check(modBridge.MountedModCount == 1 && !modBridge.HasFile("Picture/a.webp") && modBridge.HasFile("Picture/b.png"),
                "DeleteMod on mounted ModA must re-mount remaining enabled ModB");

            // Deleting mounted ModB while locked must fail and restore ModB mount.
            using (var lockB = new FileStream(Path.Combine(modB, "Picture", "b.png"), FileMode.Open, System.IO.FileAccess.ReadWrite, FileShare.None))
            {
                bool failedDel = modBridge.DeleteMod(modsDir, modBId);
                if (!failedDel)
                {
                    Check(modBridge.MountedModCount == 1 && modBridge.HasFile("Picture/b.png"),
                        "Failed DeleteMod on mounted ModB must restore active VFS");
                }
            }
            modBridge.Close();
        }
        finally
        {
            try { Directory.Delete(modsDir, true); } catch (IOException) { }
        }

        // 4. ImportStagingQueue quotas, reserved names, and lock-outside validation.
        Check(!ImportStagingQueue.TrySanitizeFileName("NUL.save.zip", out _, out _),
            "TrySanitizeFileName must reject NUL.save.zip");
        Check(!ImportStagingQueue.TrySanitizeFileName("CON.tar.gz", out _, out _),
            "TrySanitizeFileName must reject CON.tar.gz");
        Check(ImportStagingQueue.TrySanitizeFileName("save_01.tar.gz", out _, out _),
            "TrySanitizeFileName must allow safe multi-extension filename");

        static bool IsValidUtf16String(string s)
        {
            for (int idx = 0; idx < s.Length;)
            {
                if (System.Text.Rune.DecodeFromUtf16(s.AsSpan(idx), out _, out int consumed) != System.Buffers.OperationStatus.Done)
                {
                    return false;
                }
                idx += consumed;
            }
            return true;
        }

        string cjkRaw = string.Concat(System.Linq.Enumerable.Repeat("存档文件", 30)) + ".rpgsave";
        Check(ImportStagingQueue.TrySanitizeFileName(cjkRaw, out string cjkSafe, out string cjkErr)
              && Encoding.UTF8.GetByteCount(cjkSafe) <= 200
              && cjkSafe.EndsWith(".rpgsave", StringComparison.Ordinal)
              && IsValidUtf16String(cjkSafe),
            $"TrySanitizeFileName must truncate 120 CJK chars <= 200 UTF-8 bytes preserving .rpgsave: {cjkErr}");

        string emojiRaw = string.Concat(System.Linq.Enumerable.Repeat("\uD83D\uDE00", 80)) + ".sav";
        Check(ImportStagingQueue.TrySanitizeFileName(emojiRaw, out string emojiSafe, out string emojiErr)
              && Encoding.UTF8.GetByteCount(emojiSafe) == 200
              && emojiSafe.EndsWith(".sav", StringComparison.Ordinal)
              && IsValidUtf16String(emojiSafe),
            $"TrySanitizeFileName must truncate 80 emojis to 200 UTF-8 bytes preserving .sav and surrogate pairs: {emojiErr}");

        string unpairedRaw = "save_\uD83D_01.sav";
        Check(ImportStagingQueue.TrySanitizeFileName(unpairedRaw, out string unpairedSafe, out _)
              && IsValidUtf16String(unpairedSafe)
              && unpairedSafe == "save__01.sav",
            "TrySanitizeFileName must strip unpaired surrogates cleanly");

        string hugeExtRaw = "a." + new string('x', 240);
        Check(ImportStagingQueue.TrySanitizeFileName(hugeExtRaw, out string hugeExtSafe, out _)
              && Encoding.UTF8.GetByteCount(hugeExtSafe) <= 200,
            "TrySanitizeFileName must truncate ultra-long extensions <= 200 UTF-8 bytes");

        using (var iosBridge = new IosFilePickerBridge())
        {
            Godot.Collections.Dictionary empty1 = iosBridge.PollResult();
            Godot.Collections.Dictionary empty2 = iosBridge.PollResult();
            Check(empty1.Count == 0 && empty1.IsReadOnly,
                "IosFilePickerBridge.PollResult must return a read-only empty dictionary");
            Check(!ReferenceEquals(empty1, empty2),
                "IosFilePickerBridge.PollResult must not return a shared mutable dictionary instance");
            Check(IosFilePickerBridge.TryRegisterDllImportResolver(() => throw new InvalidOperationException("dup"), out bool alreadyReg, out string regErr)
                  && alreadyReg && string.IsNullOrEmpty(regErr),
                "TryRegisterDllImportResolver must handle duplicate resolver InvalidOperationException");
            Check(!IosFilePickerBridge.TryRegisterDllImportResolver(() => throw new PlatformNotSupportedException("unsupported"), out bool alreadyReg2, out string regErr2)
                  && !alreadyReg2 && regErr2.Contains("unsupported", StringComparison.Ordinal),
                "TryRegisterDllImportResolver must catch PlatformNotSupportedException cleanly");
        }

        string quotaRoot = Path.Combine(Path.GetTempPath(), "lwsmf-r4-quota-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(quotaRoot);
        try
        {
            var stageQ = new ImportStagingQueue();
            stageQ.SetStagingRoot(quotaRoot);
            byte[] smallJson = Encoding.UTF8.GetBytes("{\"schema\":\"lwsmf.save\",\"schema_version\":3}");
            for (int i = 0; i < ImportStagingQueue.MaxPendingBatches; i++)
            {
                var r = stageQ.StageBytes($"b_{i:D2}", "test", "save_01.json", smallJson, "application/json");
                Check(r["ok"].AsBool(), $"StageBytes batch {i} must succeed before MaxPendingBatches limit");
            }
            var overCountBytes = stageQ.StageBytes("b_overflow", "test", "save_01.json", smallJson, "application/json");
            Check(!overCountBytes["ok"].AsBool() && !string.IsNullOrWhiteSpace(overCountBytes["error"].AsString()),
                "StageBytes beyond MaxPendingBatches (16) must fail");

            using (var msSync = new MemoryStream(smallJson))
            {
                bool syncOk = ImportStagingQueue.StageStream(
                    msSync, quotaRoot, "b_overflow_stream", "save_01.json", "application/json",
                    smallJson.Length, out _, out string syncErr);
                Check(!syncOk && !string.IsNullOrWhiteSpace(syncErr),
                    "StageStream beyond MaxPendingBatches must fail");
            }

            // Byte quota check using an index batch near MaxTotalStagingBytes.
            long maxStagingBytes = ImportStagingQueue.GetEffectiveMaxTotalStagingBytes();
            string byteQuotaRoot = Path.Combine(Path.GetTempPath(), "lwsmf-r4-bytes-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(byteQuotaRoot);
            try
            {
                string fullFile = Path.Combine(byteQuotaRoot, "b_big", "big.bin");
                Directory.CreateDirectory(Path.GetDirectoryName(fullFile)!);
                File.WriteAllBytes(fullFile, new byte[] { 1, 2, 3, 4 });
                var bigIndex = new PendingImportsIndex
                {
                    SchemaVersion = ImportStagingQueue.CurrentSchemaVersion,
                    Batches = new List<ImportBatchPayload>
                    {
                        new()
                        {
                            BatchId = "b_big",
                            Source = "test",
                            TimestampUtcMs = 1,
                            Files = new List<ImportBatchFilePayload>
                            {
                                new() { StagingPath = fullFile, DisplayName = "big.bin", SizeBytes = maxStagingBytes - 8 }
                            }
                        }
                    }
                };
                File.WriteAllText(
                    Path.Combine(byteQuotaRoot, ImportStagingQueue.IndexFileName),
                    System.Text.Json.JsonSerializer.Serialize(bigIndex, PresentationJsonContext.SaveIndented.PendingImportsIndex));

                var byteQ = new ImportStagingQueue();
                byteQ.SetStagingRoot(byteQuotaRoot);
                var overBytesRes = byteQ.StageBytes("b_next", "test", "save_01.json", smallJson, "application/json");
                Check(!overBytesRes["ok"].AsBool() && !string.IsNullOrWhiteSpace(overBytesRes["error"].AsString()),
                    "StageBytes exceeding MaxTotalStagingBytes must fail");

                using var msOver = new MemoryStream(smallJson);
                var overAsync = ImportStagingQueue.StageStreamAsync(
                    msOver, byteQuotaRoot, "b_next_async", "save_01.json", "application/json",
                    smallJson.Length, CancellationToken.None, TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                Check(!overAsync.Ok && !string.IsNullOrWhiteSpace(overAsync.Error),
                    "StageStreamAsync exceeding MaxTotalStagingBytes must fail");

                var overEnqueue = new ImportBatchPayload
                {
                    BatchId = "b_enq",
                    Source = "test",
                    Files = new List<ImportBatchFilePayload>
                    {
                        new() { StagingPath = fullFile, DisplayName = "big.bin", SizeBytes = 64 }
                    }
                };
                Check(!byteQ.EnqueueBatch(overEnqueue) && !string.IsNullOrWhiteSpace(byteQ.LastError),
                    "EnqueueBatch exceeding MaxTotalStagingBytes must fail");
            }
            finally
            {
                try { Directory.Delete(byteQuotaRoot, true); } catch (IOException) { }
            }
        }
        finally
        {
            try { Directory.Delete(quotaRoot, true); } catch (IOException) { }
        }

        // 5. GameSessionController.AdvanceFrame must not reuse stale LastError when entering failed without exception.
        string emptyProgDir = Path.Combine(Path.GetTempPath(), "lwsmf-r4-fault-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(emptyProgDir);
        try
        {
            string emptyProgPath = Path.Combine(emptyProgDir, "empty_programs.json");
            File.WriteAllText(emptyProgPath, "{\"common_events\":{},\"maps\":{}}");
            var faultVm = new VmController();
            AddChild(faultVm);
            faultVm.LoadPrograms(emptyProgPath);

            using var faultUiScript = new GDScript();
            faultUiScript.SourceCode =
                "extends Control\n"
                + "var last_fault := \"\"\n"
                + "func report_fault(reason: String) -> void:\n\tlast_fault = reason\n"
                + "func _on_message_closed() -> void:\n\tpass\n"
                + "func _on_choices_closed() -> void:\n\tpass\n"
                + "func _on_clear_pictures() -> void:\n\tpass\n"
                + "func _on_load_completed() -> void:\n\tpass\n"
                + "func _on_restore_pictures(_entries: Array) -> void:\n\tpass\n"
                + "func _on_restore_audio(_entries: Array) -> void:\n\tpass\n"
                + "func _on_snapshot_pictures() -> Array:\n\treturn []\n"
                + "func _on_snapshot_audio() -> Array:\n\treturn []\n"
                + "func _on_session_status(_line: String) -> void:\n\tpass\n"
                + "func _on_title_menu(_visible: bool) -> void:\n\tpass\n";
            faultUiScript.Reload();
            var faultUi = new Godot.Control();
            faultUi.SetScript(faultUiScript);
            AddChild(faultUi);

            var faultCtrl = new GameSessionController();
            AddChild(faultCtrl);
            faultCtrl.Setup(faultVm, faultUi, Path.Combine(emptyProgDir, "save_01.json"));
            // Seed a stale historical LastError before entering failed phase without exception.
            _ = faultCtrl.ImportRetailSaveToSlot(Path.Combine(emptyProgDir, "nonexistent_sentinel_r4.sav"), 1);
            Check(!string.IsNullOrEmpty(faultCtrl.LastError), "ImportRetailSaveToSlot sentinel must populate LastError");
            faultCtrl.InnerSession?.Fail("failed without exception");
            Check(faultCtrl.Phase == "failed", $"Fail() must enter failed phase (got: {faultCtrl.Phase})");
            faultCtrl.AdvanceFrame();
            string reportedNoVmFault = faultUi.Get("last_fault").AsString();
            Check(reportedNoVmFault == "session entered failed phase",
                $"AdvanceFrame without exception or VM fault must report default message, not stale LastError (got: {reportedNoVmFault})");

            // Also verify AdvanceFrame prefers redacted _vm.FaultReason when VM faulted without exception.
            var faultCtrl2 = new GameSessionController();
            AddChild(faultCtrl2);
            faultCtrl2.Setup(faultVm, faultUi, Path.Combine(emptyProgDir, "save_02.json"));
            _ = faultCtrl2.ImportRetailSaveToSlot(Path.Combine(emptyProgDir, "nonexistent_sentinel_r4_2.sav"), 1);
            Check(!string.IsNullOrEmpty(faultCtrl2.LastError), "Second sentinel must populate LastError");
            faultVm.Vm.StrictMode = false;
            faultVm.Vm.RegisterProgram(Program.FromSlots(95999, "FaultProbeR4", new List<Slot> { Slot.Command(9999) }));
            faultVm.Vm.CreateInstance(95999);
            faultVm.Vm.StepFrame();
            Check(!string.IsNullOrEmpty(faultVm.FaultReason), "FaultProbeR4 unhandled opcode must set FaultReason");
            faultCtrl2.InnerSession?.Fail("vm faulted");
            faultCtrl2.AdvanceFrame();
            string reportedVmFault = faultUi.Get("last_fault").AsString();
            Check(reportedVmFault == faultVm.FaultReason,
                $"AdvanceFrame without exception must prefer _vm.FaultReason (expected '{faultVm.FaultReason}', got '{reportedVmFault}')");

            // Also verify ProbeSaveFile redacts UNC path in Error.
            string probeUnc = faultCtrl.ProbeSaveFile(@"\\fileserver\alice\missing_r4.sav");
            Check(!probeUnc.Contains("fileserver", StringComparison.Ordinal)
                && !probeUnc.Contains("alice", StringComparison.Ordinal),
                $"ProbeSaveFile must redact UNC path (got: {probeUnc})");

            RemoveChild(faultCtrl2);
            faultCtrl2.Free();
            RemoveChild(faultCtrl);
            faultCtrl.Free();
            faultUi.SetScript(default(Variant));
            RemoveChild(faultUi);
            faultUi.Free();
            RemoveChild(faultVm);
            faultVm.Free();
        }
        finally
        {
            try { Directory.Delete(emptyProgDir, true); } catch (IOException) { }
        }

        // 6. LanPeerClient total wall-clock timeout vs user cancel message.
        TestLanPeerClientTotalTimeoutVsCancel();
        _ = bridge;
        _ = uiStub;
    }

    private void TestLanPeerClientTotalTimeoutVsCancel()
    {
        string stageRoot = Path.Combine(Path.GetTempPath(), "lwsmf-r4-timeout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stageRoot);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        using var serverCts = new CancellationTokenSource();
        Task? serverTask = null;
        var client = new LanPeerClient { AllowLoopbackForTesting = true };
        try
        {
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    TcpClient? accepted = null;
                    try
                    {
                        accepted = await listener.AcceptTcpClientAsync(serverCts.Token).ConfigureAwait(false);
                        _ = Task.Run(async () =>
                        {
                            using TcpClient c = accepted;
                            using NetworkStream ns = c.GetStream();
                            try
                            {
                                string head = await ReadHttpRequestHeadAsync(ns, serverCts.Token).ConfigureAwait(false);
                                if (head.Contains("/api/meta", StringComparison.Ordinal))
                                {
                                    byte[] metaBody = Encoding.UTF8.GetBytes("{\"device_name\":\"Peer\",\"save_count\":1}");
                                    byte[] hdr = Encoding.ASCII.GetBytes(
                                        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {metaBody.Length}\r\nConnection: close\r\n\r\n");
                                    await ns.WriteAsync(hdr, serverCts.Token).ConfigureAwait(false);
                                    await ns.WriteAsync(metaBody, serverCts.Token).ConfigureAwait(false);
                                }
                                else if (head.Contains("/api/pull/saves.zip", StringComparison.Ordinal))
                                {
                                    byte[] hdr = Encoding.ASCII.GetBytes(
                                        "HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nContent-Length: 4096\r\nConnection: close\r\n\r\nPK\x03\x04");
                                    await ns.WriteAsync(hdr, serverCts.Token).ConfigureAwait(false);
                                    await ns.FlushAsync(serverCts.Token).ConfigureAwait(false);
                                    await Task.Delay(5000, serverCts.Token).ConfigureAwait(false);
                                }
                            }
                            catch (Exception)
                            {
                            }
                        });
                    }
                    catch (OperationCanceledException)
                    {
                        accepted?.Dispose();
                        break;
                    }
                    catch (ObjectDisposedException)
                    {
                        accepted?.Dispose();
                        break;
                    }
                }
            });

            // Timeout branch (wall-clock deadline < IdleReadTimeout).
            client.TotalPullTimeoutOverride = TimeSpan.FromMilliseconds(250);
            Check(client.StartPullFromPeer("127.0.0.1", port, "123456", stageRoot),
                "StartPullFromPeer for total timeout test must start");
            Godot.Collections.Dictionary? timeoutRes = null;
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var polled = client.PollPullResult();
                if (polled.Count > 0)
                {
                    timeoutRes = polled;
                    break;
                }
                Thread.Sleep(20);
            }
            Check(timeoutRes != null && !timeoutRes["ok"].AsBool()
                && timeoutRes["error"].AsString() == "连接或传输超时，请重试",
                $"Total wall-clock timeout must report timeout message (got: {timeoutRes?["error"].AsString()})");

            // User cancellation branch: must abort cleanly without reporting timeout error.
            client.TotalPullTimeoutOverride = TimeSpan.FromSeconds(30);
            Check(client.StartPullFromPeer("127.0.0.1", port, "123456", stageRoot),
                "StartPullFromPeer for cancel test must start");
            Thread.Sleep(100);
            client.CancelPull();
            Check(!client.IsPulling(), "CancelPull must immediately clear IsPulling");
            Thread.Sleep(80);
            var afterCancel = client.PollPullResult();
            Check(afterCancel.Count == 0,
                $"User cancel must not emit timeout error (got: {afterCancel})");
        }
        finally
        {
            client.CancelPull();
            client.Dispose();
            serverCts.Cancel();
            listener.Stop();
            try { serverTask?.Wait(1000); } catch { }
            try { Directory.Delete(stageRoot, true); } catch (IOException) { }
        }
    }

    private static byte[] BuildWebpVp8x(int width, int height)
    {
        byte[] buf = new byte[100];
        "RIFF"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)(buf.Length - 8));
        "WEBP"u8.CopyTo(buf.AsSpan(8, 4));
        "VP8X"u8.CopyTo(buf.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), 10);
        int wMinus1 = width - 1;
        int hMinus1 = height - 1;
        buf[24] = (byte)(wMinus1 & 0xFF);
        buf[25] = (byte)((wMinus1 >> 8) & 0xFF);
        buf[26] = (byte)((wMinus1 >> 16) & 0xFF);
        buf[27] = (byte)(hMinus1 & 0xFF);
        buf[28] = (byte)((hMinus1 >> 8) & 0xFF);
        buf[29] = (byte)((hMinus1 >> 16) & 0xFF);
        return buf;
    }

    private static byte[] BuildWebpVp8l(int width, int height)
    {
        byte[] buf = new byte[100];
        "RIFF"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)(buf.Length - 8));
        "WEBP"u8.CopyTo(buf.AsSpan(8, 4));
        "VP8L"u8.CopyTo(buf.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), 10);
        buf[20] = 0x2F;
        uint packed = ((uint)(width - 1) & 0x3FFFu) | (((uint)(height - 1) & 0x3FFFu) << 14);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(21, 4), packed);
        return buf;
    }

    private static byte[] BuildWebpVp8(int width, int height)
    {
        byte[] buf = new byte[100];
        "RIFF"u8.CopyTo(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4, 4), (uint)(buf.Length - 8));
        "WEBP"u8.CopyTo(buf.AsSpan(8, 4));
        "VP8 "u8.CopyTo(buf.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(16, 4), 16);
        buf[20] = 0x00; // keyframe bit 0 == 0
        buf[23] = 0x9D; buf[24] = 0x01; buf[25] = 0x2A;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(26, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(28, 2), (ushort)height);
        return buf;
    }

    private static byte[] BuildJpegSof0(int width, int height)
    {
        byte[] buf = new byte[100];
        buf[0] = 0xFF; buf[1] = 0xD8; // SOI
        buf[2] = 0xFF; buf[3] = 0xE0; // APP0
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(4, 2), 16);
        buf[20] = 0xFF; buf[21] = 0xFF; buf[22] = 0xFF; // fill bytes
        buf[23] = 0xC0; // SOF0
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(24, 2), 11);
        buf[26] = 8; // precision
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(27, 2), (ushort)height);
        BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(29, 2), (ushort)width);
        buf[31] = 1;
        buf[35] = 0xFF; buf[36] = 0xD9; // EOI
        return buf;
    }

    private static byte[] BuildBmpV2(int width, int height)
    {
        byte[] buf = new byte[100];
        buf[0] = (byte)'B'; buf[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(14, 4), 12);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(18, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(20, 2), (ushort)height);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(24, 2), 24);
        return buf;
    }

    private static byte[] BuildPngIhdr(int width, int height)
    {
        byte[] buf = new byte[100];
        buf[0] = 0x89; buf[1] = 0x50; buf[2] = 0x4E; buf[3] = 0x47;
        buf[4] = 0x0D; buf[5] = 0x0A; buf[6] = 0x1A; buf[7] = 0x0A;
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(8, 4), 13);
        "IHDR"u8.CopyTo(buf.AsSpan(12, 4));
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(16, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(20, 4), (uint)height);
        return buf;
    }

    private static byte[] BuildTga(int width, int height)
    {
        byte[] buf = new byte[100];
        buf[2] = 2;
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(12, 2), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(14, 2), (ushort)height);
        buf[16] = 32;
        return buf;
    }

    private void TestLanBindAndUrlFollowAdapterScores()
    {
        void CheckAdapters(string first, string wifi, bool isAndroid, bool isIos)
        {
            int snapshots = 0;
            IEnumerable<LanSaveUploadServer.LanAdapterDescriptor> Adapters()
            {
                snapshots++;
                bool desktop = !isAndroid && !isIos;
                yield return new(first, "", desktop ? "10.0.0.5" : "192.168.1.1", true, false, isAndroid, !isAndroid, false);
                yield return new(wifi, "", "192.168.1.20", true, false, true, false, desktop);
            }

            var candidates = LanSaveUploadServer.CaptureLanCandidates([], isAndroid, isIos, Adapters());
            CheckLanBinding(candidates, "192.168.1.20", "wifi");
            Check(snapshots == 1 && candidates.Count == 2, $"{first}/{wifi} must use one snapshot of both adapters");
        }

        CheckAdapters("Ethernet", "Wi-Fi", isAndroid: false, isIos: false);
        CheckAdapters("ap0", "wlan0", isAndroid: true, isIos: false);
        CheckAdapters("bridge0", "en0", isAndroid: false, isIos: true);
    }

    private void TestLanExternalCandidatePriorityAndFallback()
    {
        var external = LanSaveUploadServer.ParseExternalLanCandidatesJson(
            """{"hotspot":"172.20.10.1","wifi":"10.0.0.8"}""");
        var candidates = LanSaveUploadServer.CaptureLanCandidates(external, isAndroid: false, isIos: true,
            adapters: [new("en0", "", "192.168.1.20", true, false, true, false, true)]);
        external.Clear();
        CheckLanBinding(candidates, "10.0.0.8", "wifi");
        CheckLanBinding(candidates, "172.20.10.1", "hotspot", "10.0.0.8");

        var native = LanSaveUploadServer.ParseExternalLanCandidatesJson("""["10.0.0.9","192.168.1.30"]""");
        CheckLanBinding(LanSaveUploadServer.CaptureLanCandidates(native, isAndroid: true, isIos: false, adapters: []),
            "192.168.1.30", "native", "10.0.0.9");
    }

    private void TestLanLoopbackOmitsAdvertisedUrls()
    {
        var candidates = LanSaveUploadServer.SelectPreferredLanCandidates(
            [new("eth0", "", "172.16.0.2", true, false, false, true, false),
             new("eth1", "", "10.0.0.5", true, false, false, true, false)],
            isAndroid: false, isIos: false);
        CheckLanBinding(candidates, "127.0.0.1", "none", "10.0.0.5", "172.16.0.2");
        CheckLanBinding([], "127.0.0.1", "none");
    }

    private void CheckLanBinding(IReadOnlyList<(string Ip, string Source)> candidates,
        string expectedIp, string expectedSource, params string[] unavailableIps)
    {
        var attempts = new List<string>();
        IPEndPoint? endpoint = null;
        SocketError Bind(IPAddress address)
        {
            string ip = address.ToString();
            attempts.Add(ip);
            if (unavailableIps.Contains(ip))
                return SocketError.AddressNotAvailable;
            endpoint = new IPEndPoint(address, 18083);
            return SocketError.Success;
        }

        SocketError result = LanSaveUploadServer.TryBindLanCandidates(candidates, Bind, out string source);
        Check(attempts.SequenceEqual(unavailableIps.Append(expectedIp)), $"Unexpected bind order for {expectedSource}");
        Check(result == SocketError.Success && endpoint?.Address.ToString() == expectedIp && source == expectedSource,
            $"Listener must bind the first available {expectedSource} address");
        if (endpoint == null)
            return;

        var start = LanSaveUploadServer.BuildStartSuccessResult(endpoint, source, "");
        var urls = start["all_urls"].AsGodotArray();
        var sources = start["url_sources"].AsGodotArray();
        string url = start["url"].AsString();
        bool hasLan = expectedIp != "127.0.0.1";
        Check(start["ok"].AsBool() && start["port"].AsInt32() == 18083 && start["has_lan_ip"].AsBool() == hasLan
            && start["lan_source"].AsString() == expectedSource, "LAN status must describe the bound endpoint");
        if (hasLan)
        {
            Check(url.StartsWith($"http://{expectedIp}:18083/", StringComparison.Ordinal)
                && urls.Count == 1 && urls[0].AsString() == url
                && sources.Count == 1 && sources[0].AsString() == expectedSource,
                $"Only the bound {expectedSource} address may appear in the QR URL and source lists");
        }
        else
        {
            Check(url == "" && urls.Count == 0 && sources.Count == 0, "Loopback must publish no LAN URLs or sources");
        }
    }

    private void TestLanAccessDeniedStopsBinding()
    {
        int attempts = 0;
        SocketError result = LanSaveUploadServer.TryBindLanCandidates(
            [("192.168.1.20", "wifi"), ("172.20.10.1", "hotspot")],
            _ => { attempts++; return SocketError.AccessDenied; }, out string source);
        Check(result == SocketError.AccessDenied && attempts == 1 && source == "none",
            "EACCES must stop binding before retrying another NIC or loopback");
    }

    private void TestPreferredPrivateBindAddressUsesAdapterScores()
    {
        LanSaveUploadServer.LanAdapterDescriptor[] adapters =
        [
            new("eth0", "", "192.168.1.20", true, false, false, true, false),
            new("eth1", "", "10.0.0.5", true, false, false, true, true),
        ];
        IPAddress Resolve(string external = "") =>
            LanSaveUploadServer.ResolvePreferredPrivateBindAddress(adapters, isAndroid: false, isIos: false, external);
        Check(Resolve().ToString() == "10.0.0.5", "Discovery must prefer the gateway over the first private NIC");
        Check(Resolve("""["172.16.0.8"]""").ToString() == "172.16.0.8", "Discovery must prefer a valid native address");
        Check(Resolve("""["127.0.0.1"]""").ToString() == "10.0.0.5", "Invalid native addresses must fall back to NIC scoring");
    }

    private void TestRound5LanSecurityRegressions()
    {
        // 1. LanNetworkInterfaceResolver strict RFC1918 allowlist (rejects public, CGNAT, link-local, loopback).
        var mixedNics = new[]
        {
            new LanSaveUploadServer.LanAdapterDescriptor("eth0", "Public", "8.8.8.8", true, false, false, true, true),
            new LanSaveUploadServer.LanAdapterDescriptor("eth1", "CGNAT", "100.64.0.10", true, false, false, true, true),
            new LanSaveUploadServer.LanAdapterDescriptor("eth2", "LinkLocal", "169.254.10.2", true, false, false, true, false),
            new LanSaveUploadServer.LanAdapterDescriptor("eth3", "Loopback", "127.0.0.1", true, false, false, true, false),
            new LanSaveUploadServer.LanAdapterDescriptor("eth4", "Private172", "172.16.5.20", true, false, false, true, true),
            new LanSaveUploadServer.LanAdapterDescriptor("eth5", "Outside172", "172.32.5.20", true, false, false, true, true),
        };
        var picked = LanSaveUploadServer.SelectPreferredLanCandidates(mixedNics, isAndroid: false, isIos: false);
        Check(picked.Count == 1 && picked[0].Ip == "172.16.5.20",
            $"SelectPreferredLanCandidates must enforce strict RFC1918 allowlist (got count={picked.Count})");

        var extParsed = LanSaveUploadServer.ParseExternalLanCandidatesJson("[\"8.8.8.8\",\"169.254.169.254\",\"127.0.0.1\",\"100.64.1.2\",\"192.168.10.5\"]");
        Check(extParsed.Count == 1 && extParsed[0].Ip == "192.168.10.5",
            "ParseExternalLanCandidatesJson must reject non-RFC1918 IPs");

        var bcastTargets = LanSaveUploadServer.GetActiveSubnetBroadcastTargets("[\"8.8.8.8\",\"169.254.1.1\",\"192.168.88.5\"]");
        Check(!bcastTargets.Any(t => !LanPeerDiscoveryProtocol.IsRfc1918Ipv4(t.LocalIp) || !LanPeerDiscoveryProtocol.IsRfc1918Ipv4(t.BroadcastIp)),
            "GetActiveSubnetBroadcastTargets must never emit public/link-local broadcast targets");

        // 2. LanPeerDiscovery rejects non-RFC1918 targets by default & enforces rate limits.
        var disc = new LanPeerDiscovery();
        try
        {
            Check(disc.Start(18090, 1, "ProbeTest", "windows", "0.1.1", "", 0),
                "LanPeerDiscovery.Start must succeed on ephemeral UDP port");
            Check(!disc.SendUnicastProbe("8.8.8.8"), "SendUnicastProbe must reject public IP");
            Check(!disc.SendUnicastProbe("169.254.169.254"), "SendUnicastProbe must reject link-local IP");
            Check(!disc.SendUnicastProbe("127.0.0.1"), "SendUnicastProbe must reject 127.0.0.1 by default");
            Check(!disc.SendUnicastProbe("::1"), "SendUnicastProbe must reject IPv6");
            Check(!disc.SendUnicastProbe("fe80::1%12"), "SendUnicastProbe must reject zone-ID IPv6");

            int inboundAllowed = 0;
            for (int i = 0; i < 200; i++)
            {
                if (disc.TryConsumeGlobalInboundBudget(10_000)) inboundAllowed++;
            }
            Check(inboundAllowed > 0 && inboundAllowed <= 120,
                $"Global inbound discovery rate limiter must cap flood (allowed={inboundAllowed})");

            int replyAllowed = 0;
            for (int i = 0; i < 50; i++)
            {
                if (disc.TryConsumeGlobalReplyBudget(10_000)) replyAllowed++;
            }
            Check(replyAllowed > 0 && replyAllowed <= 20,
                $"Global discovery reply rate limiter must cap flood (allowed={replyAllowed})");
        }
        finally
        {
            disc.Stop();
            disc.Dispose();
        }

        // 3. ImportStagingQueue: atomic quota reservation across 8 concurrent uploads + active lease protection against CleanupOrphanStagingDirs(0).
        string quotaRoot = Path.Combine(Path.GetTempPath(), "lwsmf-r5-quota-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(quotaRoot);
        long? prevOverride = ImportStagingQueue.MaxTotalStagingBytesOverrideForTesting;
        try
        {
            ImportStagingQueue.MaxTotalStagingBytesOverrideForTesting = 1024L * 1024L;
            using (var leaseRes = AcquireLeaseOrFail(quotaRoot, "active_leased_batch", out bool leaseOk))
            {
                Check(leaseOk && leaseRes != null, "TryAcquireBatchLease must succeed for active_leased_batch");
                string leasedDir = Path.Combine(quotaRoot, "active_leased_batch");
                Directory.CreateDirectory(leasedDir);
                File.WriteAllBytes(Path.Combine(leasedDir, "partial.bin"), new byte[1024]);
                string unleasedDir = Path.Combine(quotaRoot, "stale_unleased_batch");
                Directory.CreateDirectory(unleasedDir);
                File.WriteAllBytes(Path.Combine(unleasedDir, "orphan.bin"), new byte[512]);

                var q = new ImportStagingQueue();
                q.SetStagingRoot(quotaRoot);
                int cleaned = q.CleanupOrphanStagingDirs(0);
                Check(cleaned == 1 && Directory.Exists(leasedDir) && !Directory.Exists(unleasedDir),
                    $"CleanupOrphanStagingDirs(0) must preserve actively leased batch while deleting unleased orphan (cleaned={cleaned})");
            }

            // 8 concurrent uploads of 256 KiB each against 1 MiB cap -> at most 4 can succeed, total bytes <= 1 MiB.
            var tasks = new Task<StagingOperationResult>[8];
            byte[] chunk256k = new byte[256 * 1024];
            for (int i = 0; i < 8; i++)
            {
                string bid = $"conc_{i:D2}";
                tasks[i] = Task.Run(() =>
                {
                    using var ms = new MemoryStream(chunk256k, writable: false);
                    return ImportStagingQueue.StageStreamAsyncWithResult(
                        ms,
                        quotaRoot,
                        bid,
                        "save_01.json",
                        "application/octet-stream",
                        expectedBytes: -1,
                        CancellationToken.None,
                        TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                });
            }
            Task.WaitAll(tasks);
            int okCount = tasks.Count(t => t.Result.Ok);
            int quotaRejectCount = tasks.Count(t => !t.Result.Ok && t.Result.FailureKind == StagingFailureKind.TotalQuotaExceeded);
            long totalStaged = tasks.Where(t => t.Result.Ok && t.Result.StagedFile != null).Sum(t => t.Result.StagedFile!.SizeBytes);
            Check(okCount <= 4 && totalStaged <= 1024L * 1024L && quotaRejectCount >= 4,
                $"8 concurrent uploads must respect 1 MiB global reservation ledger (ok={okCount}, quotaReject={quotaRejectCount}, bytes={totalStaged})");
        }
        finally
        {
            ImportStagingQueue.MaxTotalStagingBytesOverrideForTesting = prevOverride;
            try { Directory.Delete(quotaRoot, true); } catch (IOException) { }
        }

        // 4. LanHttpProtocol smuggling guards + LanSaveUploadServer per-IP concurrency cap + .pull_tmp sibling path.
        Check(!LanSaveUploadServer.TryParseHttpHeaders(
            "POST /upload HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 5\r\nContent-Length: 5",
            out _, out _, out _, out _),
            "TryParseHttpHeaders must reject duplicate Content-Length");
        Check(!LanSaveUploadServer.TryParseHttpHeaders(
            "POST /upload HTTP/1.1\r\nHost: 127.0.0.1\r\nTransfer-Encoding: chunked\r\nContent-Length: 5",
            out _, out _, out _, out _),
            "TryParseHttpHeaders must reject Transfer-Encoding + Content-Length coexistence");
        Check(!LanSaveUploadServer.TryParseHttpHeaders(
            "POST /upload HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length : 5",
            out _, out _, out _, out _),
            "TryParseHttpHeaders must reject whitespace before header colon");

        string srvStageRoot = Path.Combine(Path.GetTempPath(), "lwsmf-r5-srv-" + Guid.NewGuid().ToString("N"));
        string pullTemp = ImportStagingQueue.GetPullTempDirectory(srvStageRoot);
        Check(!ImportStagingQueue.IsPathInsideDirectory(pullTemp, srvStageRoot),
            "GetPullTempDirectory must place pull temp directory outside stagingRoot");

        Directory.CreateDirectory(srvStageRoot);
        var srv = new LanSaveUploadServer();
        srv.SetStagingRoot(srvStageRoot);
        var heldSockets = new List<TcpClient>();
        try
        {
            var start = srv.StartServer();
            Check(start["ok"].AsBool(), "LanSaveUploadServer.StartServer must succeed for LAN security tests");
            int port = start["port"].AsInt32();

            // Smuggling over live TCP returns 400.
            string smuggleResp = SendRawHttpRequest("127.0.0.1", port,
                "POST /upload HTTP/1.1\r\nHost: 127.0.0.1\r\nTransfer-Encoding: chunked\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            Check(smuggleResp.StartsWith("HTTP/1.1 400 ", StringComparison.Ordinal),
                $"TE+CL smuggling must return 400 Bad Request (got: {smuggleResp.Split('\n')[0].Trim()})");

            // Per-IP concurrency cap (3): 4th idle connection from 127.0.0.1 receives 503 immediately without reading headers.
            for (int i = 0; i < 3; i++)
            {
                var c = new TcpClient();
                c.Connect(IPAddress.Loopback, port);
                heldSockets.Add(c);
            }
            Thread.Sleep(40);
            using (var fourth = new TcpClient())
            {
                fourth.Connect(IPAddress.Loopback, port);
                fourth.ReceiveTimeout = 2000;
                using NetworkStream ns = fourth.GetStream();
                byte[] buf = new byte[1024];
                int n = ns.Read(buf, 0, buf.Length);
                string fourthResp = Encoding.ASCII.GetString(buf, 0, Math.Max(0, n));
                Check(fourthResp.StartsWith("HTTP/1.1 503 ", StringComparison.Ordinal),
                    $"4th concurrent connection from same IP must get 503 before headers (got: '{fourthResp.Split('\n')[0].Trim()}')");
            }
        }
        finally
        {
            foreach (var c in heldSockets)
            {
                try { c.Dispose(); } catch { }
            }
            srv.StopServer();
            srv.Dispose();
            try { Directory.Delete(srvStageRoot, true); } catch (IOException) { }
            try { if (Directory.Exists(pullTemp)) Directory.Delete(pullTemp, true); } catch (IOException) { }
        }

        // 5. LanPeerClient rejects non-ZIP payload returned by /api/pull/saves.zip.
        TestLanPeerClientRejectsNonZipPayload();
    }

    private static StagingBatchLease? AcquireLeaseOrFail(string root, string batchId, out bool ok)
    {
        var res = ImportStagingQueue.TryAcquireBatchLease(root, batchId, out StagingBatchLease? lease);
        ok = res.Ok;
        return lease;
    }

    private void TestLanPeerClientRejectsNonZipPayload()
    {
        string stageRoot = Path.Combine(Path.GetTempPath(), "lwsmf-r5-nonzip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stageRoot);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        using var serverCts = new CancellationTokenSource();
        Task? serverTask = null;
        var client = new LanPeerClient { AllowLoopbackForTesting = true };
        try
        {
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            serverTask = Task.Run(async () =>
            {
                while (!serverCts.IsCancellationRequested)
                {
                    TcpClient? accepted = null;
                    try
                    {
                        accepted = await listener.AcceptTcpClientAsync(serverCts.Token).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        break;
                    }
                    _ = Task.Run(async () =>
                    {
                        using TcpClient conn = accepted;
                        try
                        {
                            using NetworkStream ns = conn.GetStream();
                            string req = await ReadHttpRequestHeadAsync(ns, serverCts.Token).ConfigureAwait(false);
                            if (req.Contains("/api/meta", StringComparison.Ordinal))
                            {
                                byte[] body = "{\"device_name\":\"FakeZipPeer\",\"save_count\":1}"u8.ToArray();
                                byte[] hdr = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");
                                await ns.WriteAsync(hdr, serverCts.Token).ConfigureAwait(false);
                                await ns.WriteAsync(body, serverCts.Token).ConfigureAwait(false);
                            }
                            else if (req.Contains("/api/pull/saves.zip", StringComparison.Ordinal))
                            {
                                byte[] fakeBody = "{\"not\":\"a_zip\"}"u8.ToArray();
                                byte[] hdr = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nContent-Length: {fakeBody.Length}\r\nConnection: close\r\n\r\n");
                                await ns.WriteAsync(hdr, serverCts.Token).ConfigureAwait(false);
                                await ns.WriteAsync(fakeBody, serverCts.Token).ConfigureAwait(false);
                            }
                        }
                        catch (Exception)
                        {
                        }
                    }, CancellationToken.None);
                }
            }, CancellationToken.None);

            Check(client.StartPullFromPeer("127.0.0.1", port, "123456", stageRoot),
                "StartPullFromPeer must start for non-ZIP validation test");
            Godot.Collections.Dictionary? res = null;
            DateTime deadline = DateTime.UtcNow.AddSeconds(5);
            while (DateTime.UtcNow < deadline)
            {
                var polled = client.PollPullResult();
                if (polled.Count > 0)
                {
                    res = polled;
                    break;
                }
                Thread.Sleep(20);
            }
            Check(res != null && !res["ok"].AsBool() && res["error"].AsString().Contains("ZIP", StringComparison.Ordinal),
                $"LanPeerClient must reject non-ZIP pull archive (got ok={res?["ok"]} err={res?["error"]})");
            Check(Directory.GetDirectories(stageRoot).Length == 0,
                "Rejected non-ZIP pull must clean up staging batch directory");
        }
        finally
        {
            client.CancelPull();
            client.Dispose();
            serverCts.Cancel();
            try { listener.Stop(); } catch { }
            try { serverTask?.Wait(1000); } catch { }
            try { Directory.Delete(stageRoot, true); } catch (IOException) { }
        }
    }

    private void RunPacingVfsAndRedactionRegressions()
    {
        TestWindowsFramePacingSpinLead();
        TestSpinOnlyFrameDecay();
        TestLateFrameSchedule();
        TestFramePacingAcquisition();
        TestWindowsFramePacingConcurrentDisposeStress();
        TestPathRedactorRuntimeCredentialsAndEnvDirs();
        TestMediaPakReaderConcurrentErrorIsolationAndStrictUtf8();
        TestModVfsBridgeConcurrentAudioErrorIsolation();
    }

    private void TestWindowsFramePacingSpinLead()
    {
        const long frequency = 1_000_000;
        double lead = WindowsFramePacing.InitialSpinLeadSeconds;
        double early = WindowsFramePacing.NextSpinLeadSeconds(lead, -100, frequency);
        Check(early == WindowsFramePacing.NextSpinLeadSeconds(lead, 0, frequency),
            "Early timer wakes count as zero overshoot");
        Check(early < lead && early > lead * 0.95, "A single clean wake only eases the initial lead");

        for (int i = 0; i < 240; i++)
            lead = WindowsFramePacing.NextSpinLeadSeconds(lead, 150, frequency);
        Check(lead >= 0.00050 && lead <= 0.00060, "Steady wake latency converges toward the sample plus margin");

        lead = WindowsFramePacing.NextSpinLeadSeconds(lead, 14_000, 10_000_000);
        Check(Math.Abs(lead - 0.00175) < 0.000001, "One late wake immediately covers the spike plus margin");
        double eased = WindowsFramePacing.NextSpinLeadSeconds(lead, 150, frequency);
        Check(eased < lead && eased > lead * 0.95, "The next clean wake preserves most of the spike protection");

        lead = WindowsFramePacing.NextSpinLeadSeconds(eased, 20_000, frequency);
        Check(lead == 0.00250, "A long stall caps the spin lead");
        for (int i = 0; i < 600; i++)
            lead = WindowsFramePacing.NextSpinLeadSeconds(lead, 0, frequency);
        Check(lead == 0.00040, "Accurate timer wakes reach the minimum spin lead after a stall");
    }

    private void TestSpinOnlyFrameDecay()
    {
        const long frequency = 1_000_000, remaining = frequency / 120 - 6000;
        var schedule = new WindowsFramePacing.FrameSchedule();
        schedule.Reset(1, 120);
        schedule.FinishWait(1, 1, frequency, 2500);
        Check(schedule.SpinLeadSeconds == 0.0025, "A late timer wake must still raise the spin lead immediately");
        using var timer = new Microsoft.Win32.SafeHandles.SafeWaitHandle(IntPtr.Zero, ownsHandle: false);
        for (int i = 0; i < 30; i++)
        {
            double previous = schedule.SpinLeadSeconds;
            long leadTicks = (long)(previous * frequency);
            if (leadTicks < remaining) break;
            long? sample = WindowsFramePacing.WaitForTimer(timer, remaining, leadTicks, 8333, frequency);
            schedule.FinishWait(8333, 8333, frequency, sample);
            Check(sample == 0 && schedule.SpinLeadSeconds < previous && schedule.SpinLeadSeconds > previous * 0.95,
                "Skipping timer sleep must gradually relax the spin lead");
        }
        Check(schedule.SpinLeadSeconds * frequency < remaining, "At 120 FPS a 6 ms workload must regain timer sleep");
    }

    private void TestLateFrameSchedule()
    {
        const long frequency = 1_200_000, anchor = 100_000, period = frequency / 120;
        foreach (long late in new[] { 0L, 100, period / 2, period / 2 + 1 })
        {
            var pre = new WindowsFramePacing.FrameSchedule();
            pre.Reset(anchor, 120);
            var post = pre;
            long now = anchor + period + late;
            Check(!pre.TryBeginFrame(now, 120, frequency, out _), "An expired deadline must skip waiting");
            Check(post.TryBeginFrame(anchor + 1, 120, frequency, out long deadline), "An early frame must wait");
            post.FinishWait(now, deadline, frequency, null);
            bool reset = late > period / 2;
            Check(pre.AnchorTicks == (reset ? now : anchor + late) && pre.FrameIndex == (reset ? 0 : 1)
                && post.AnchorTicks == pre.AnchorTicks && post.FrameIndex == pre.FrameIndex,
                $"Late by {late} ticks must adjust both schedules identically");
            Check(post.TryBeginFrame(now, 120, frequency, out long next) && next == now + period,
                $"Late by {late} ticks must leave a full period before the next deadline");
        }
    }

    private void TestFramePacingAcquisition()
    {
        using var script = new GDScript
        {
            SourceCode = """
                extends RefCounted
                var succeeds := true
                var resets := 0
                var releases := 0
                func Acquire(): return succeeds
                func ResetSchedule(): resets += 1
                func Release(): releases += 1
                """,
        };
        Check(script.Reload() == Error.Ok, "Frame pacing stub must load");
        using var pacer = script.New().AsGodotObject();
        var root = GD.Load<GDScript>("res://presentation_gd/GameRoot.gd").New().AsGodotObject();
        int originalFps = Engine.MaxFps;
        try
        {
            root.Set("_frame_pacing", pacer);
            var prefs = root.Get("_prefs").AsGodotObject();
            var policy = prefs.Get("_active_pacing_policy").AsGodotDictionary();
            policy["use_win_timer_period"] = true;
            policy["use_win_pacer"] = true;
            root.Call("_sync_frame_pacing_and_interp");
            Check(pacer.Get("resets").AsInt32() == 1 && pacer.Get("releases").AsInt32() == 0,
                "Acquiring the timer period must reset the schedule");
            pacer.Set("succeeds", false);
            root.Call("_sync_frame_pacing_and_interp");
            Check(pacer.Get("resets").AsInt32() == 1 && pacer.Get("releases").AsInt32() == 1
                && !prefs.Call("should_use_windows_frame_pacer").AsBool(),
                "Failed acquisition must release the timer and disable managed waits without another reset");
        }
        finally
        {
            root.Free();
            Engine.MaxFps = originalFps;
        }
    }

    private void TestWindowsFramePacingConcurrentDisposeStress()
    {
        var errors = new ConcurrentQueue<Exception>();
        for (int round = 0; round < 16; round++)
        {
            var pacing = new WindowsFramePacing();
            pacing.Acquire();
            pacing.WaitForNextFrame(120);
            using var start = new ManualResetEventSlim(false);
            var tasks = new Task[5];
            for (int w = 0; w < 4; w++)
            {
                tasks[w] = Task.Run(() =>
                {
                    try
                    {
                        start.Wait();
                        for (int i = 0; i < 6; i++)
                        {
                            pacing.WaitForNextFrame(120);
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Enqueue(ex);
                    }
                });
            }
            tasks[4] = Task.Run(() =>
            {
                try
                {
                    start.Wait();
                    Thread.Sleep(1);
                    pacing.Release();
                    pacing.Dispose();
                }
                catch (Exception ex)
                {
                    errors.Enqueue(ex);
                }
            });
            start.Set();
            Task.WaitAll(tasks);
        }
        Check(errors.IsEmpty,
            $"WindowsFramePacing concurrent WaitForNextFrame + Dispose must not throw (got {errors.Count} errors: {(errors.TryPeek(out var first) ? first.Message : "")})");
    }

    private void TestPathRedactorRuntimeCredentialsAndEnvDirs()
    {
        string jsonCred = PathRedactor.Redact("{\"token\":\"tok-987\",\"pin\":654321}");
        Check(!jsonCred.Contains("tok-987", StringComparison.Ordinal) && !jsonCred.Contains("654321", StringComparison.Ordinal),
            $"PathRedactor.Redact must redact JSON token/pin (got: {jsonCred})");

        string cookieHdr = PathRedactor.Redact("Cookie: sid=alpha123; lang=ja\r\nSet-Cookie: sid=beta456; HttpOnly");
        Check(!cookieHdr.Contains("alpha123", StringComparison.Ordinal) && !cookieHdr.Contains("beta456", StringComparison.Ordinal),
            $"PathRedactor.Redact must redact Cookie/Set-Cookie headers (got: {cookieHdr})");

        string[] keys = { "TEMP", "TMP", "LOCALAPPDATA", "APPDATA" };
        var saved = new Dictionary<string, string?>();
        try
        {
            foreach (string key in keys)
                saved[key] = System.Environment.GetEnvironmentVariable(key);

            string fakeAppData = OperatingSystem.IsWindows() ? @"Z:\SyntheticProfile\RoamingSecret" : "/tmp/SyntheticRoamingSecret";
            string fakeLocal = OperatingSystem.IsWindows() ? @"Z:\SyntheticProfile\LocalSecret" : "/tmp/SyntheticLocalSecret";
            string fakeTemp = OperatingSystem.IsWindows() ? @"Z:\SyntheticProfile\TempSecret" : "/tmp/SyntheticTempSecret";
            string fakeTmp = OperatingSystem.IsWindows() ? @"Z:\SyntheticProfile\TmpSecret" : "/tmp/SyntheticTmpSecret";

            System.Environment.SetEnvironmentVariable("APPDATA", fakeAppData);
            System.Environment.SetEnvironmentVariable("LOCALAPPDATA", fakeLocal);
            System.Environment.SetEnvironmentVariable("TEMP", fakeTemp);
            System.Environment.SetEnvironmentVariable("TMP", fakeTmp);

            Check(!PathRedactor.Redact(Path.Combine(fakeAppData, "cfg.json")).Contains("RoamingSecret", StringComparison.Ordinal),
                "PathRedactor.Redact must redact APPDATA directory");
            Check(!PathRedactor.Redact(Path.Combine(fakeLocal, "cache.bin")).Contains("LocalSecret", StringComparison.Ordinal),
                "PathRedactor.Redact must redact LOCALAPPDATA directory");
            Check(!PathRedactor.Redact(Path.Combine(fakeTemp, "a.tmp")).Contains("TempSecret", StringComparison.Ordinal),
                "PathRedactor.Redact must redact TEMP directory");
            Check(!PathRedactor.Redact(Path.Combine(fakeTmp, "b.tmp")).Contains("TmpSecret", StringComparison.Ordinal),
                "PathRedactor.Redact must redact TMP directory");
        }
        finally
        {
            foreach (var kv in saved)
                System.Environment.SetEnvironmentVariable(kv.Key, kv.Value);
        }
    }

    private void TestMediaPakReaderConcurrentErrorIsolationAndStrictUtf8()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "lwsmf-pak-iso-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            byte[] goodPayload = Encoding.UTF8.GetBytes("GOOD_MEDIA_PAYLOAD_12345");
            byte[] badPayload = Encoding.UTF8.GetBytes("BAD_MEDIA_PAYLOAD_99999");

            string pakPath = Path.Combine(tmpDir, "iso.pak");
            WriteSyntheticMediaPak(pakPath, new[]
            {
                ("Data/good.bin", goodPayload, MediaPakReader.Crc32(goodPayload)),
                ("Data/bad.bin", badPayload, MediaPakReader.Crc32(badPayload) ^ 0xFFFF_FFFFu),
            });

            using var pak = new MediaPakReader();
            Check(pak.Open(pakPath), $"synthetic media.pak must open (err={pak.LastError})");
            Check(pak.LastError == "", "MediaPakReader.LastError must start empty after Open");

            var errors = new ConcurrentQueue<string>();
            Parallel.For(0, 40, i =>
            {
                if (i % 3 == 0)
                {
                    byte[]? data = pak.Read("Data/good.bin", out string? err);
                    if (data == null || !data.SequenceEqual(goodPayload) || err != null)
                        errors.Enqueue($"good read failed: len={data?.Length ?? -1} err={err}");
                }
                else if (i % 3 == 1)
                {
                    byte[]? data = pak.Read("Data/bad.bin", out string? err);
                    if (data != null || err == null || !err.Contains("CRC mismatch", StringComparison.Ordinal))
                        errors.Enqueue($"bad read mismatch: dataNull={data == null} err={err}");
                }
                else
                {
                    byte[]? data = pak.Read("Data/missing.bin", out string? err);
                    if (data != null || err != null)
                        errors.Enqueue($"missing read polluted: dataNull={data == null} err={err}");
                }
            });
            Check(errors.IsEmpty, $"concurrent MediaPakReader.Read(out error) must stay isolated (first: {(errors.TryPeek(out var e) ? e : "")})");
            Check(pak.LastError == "", $"thread-safe Read overload must not mutate LastError (got '{pak.LastError}')");

            string badUtf8Pak = Path.Combine(tmpDir, "bad_utf8.pak");
            WriteSyntheticMediaPakRawPath(badUtf8Pak, [0x44, 0x61, 0x74, 0x61, 0x2F, 0xFF, 0xFE], goodPayload);
            using var utf8Reader = new MediaPakReader();
            Check(!utf8Reader.Open(badUtf8Pak) && utf8Reader.LastError.Contains("UTF-8", StringComparison.Ordinal),
                $"MediaPakReader.Open must reject invalid UTF-8 index paths (err='{utf8Reader.LastError}')");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    private void TestModVfsBridgeConcurrentAudioErrorIsolation()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "lwsmf-mod-aud-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        try
        {
            string zipPath = Path.Combine(tmpDir, "audio_iso.zip");
            byte[] validWav = BuildMinimalPcmWav(sampleRate: 8000, samples: 80);
            byte[] invalidOgg = Encoding.ASCII.GetBytes("OggS_CORRUPTED_DATA_NOT_VORBIS");
            using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                using (var s1 = zip.CreateEntry("Data/SE/good.wav", CompressionLevel.NoCompression).Open())
                    s1.Write(validWav, 0, validWav.Length);
                using (var s2 = zip.CreateEntry("Data/BGM/bad.ogg", CompressionLevel.NoCompression).Open())
                    s2.Write(invalidOgg, 0, invalidOgg.Length);
            }

            ModConfigStore.Save(tmpDir, new ModConfigFileDto
            {
                Mods =
                {
                    new ModEntryDto
                    {
                        Id = "audio_iso",
                        Name = "AudioIso",
                        SourcePath = "audio_iso.zip",
                        Enabled = true,
                        Order = 1,
                    }
                }
            });

            using var bridge = new ModVfsBridge();
            Check(bridge.MountFromModsDir(tmpDir), "ModVfsBridge must mount synthetic audio mod zip");
            var errors = new ConcurrentQueue<string>();
            Parallel.For(0, 24, i =>
            {
                if (i % 3 == 0)
                {
                    using AudioStream? stream = bridge.ReadAudioStream("SE/good.wav", out string? err);
                    if (stream == null || err != null)
                        errors.Enqueue($"good wav failed: streamNull={stream == null} err={err}");
                }
                else if (i % 3 == 1)
                {
                    using AudioStream? stream = bridge.ReadAudioStream("BGM/bad.ogg", out string? err);
                    if (stream != null || string.IsNullOrEmpty(err))
                        errors.Enqueue($"bad ogg mismatch: streamNull={stream == null} err={err}");
                }
                else
                {
                    using AudioStream? stream = bridge.ReadAudioStream("SE/missing.wav", out string? err);
                    if (stream != null || err != null)
                        errors.Enqueue($"missing wav mismatch: streamNull={stream == null} err={err}");
                }
            });
            Check(errors.IsEmpty, $"concurrent ModVfsBridge.ReadAudioStream(out error) must stay isolated (first: {(errors.TryPeek(out var e) ? e : "")})");
            Check(bridge.LastError == "", $"thread-safe ReadAudioStream overload must not mutate LastError (got '{bridge.LastError}')");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch (IOException) { }
        }
    }

    private static void WriteSyntheticMediaPak(string outPath, (string Path, byte[] Payload, uint Crc)[] entries)
    {
        var rawEntries = entries
            .Select(e => (Encoding.UTF8.GetBytes(e.Path), e.Payload, e.Crc))
            .ToArray();
        WriteSyntheticMediaPakRaw(outPath, rawEntries);
    }

    private static void WriteSyntheticMediaPakRawPath(string outPath, byte[] rawPath, byte[] payload)
    {
        WriteSyntheticMediaPakRaw(outPath, new[] { (rawPath, payload, MediaPakReader.Crc32(payload)) });
    }

    private static void WriteSyntheticMediaPakRaw(string outPath, (byte[] PathBytes, byte[] Payload, uint Crc)[] entries)
    {
        using var ms = new MemoryStream();
        ms.Write(new byte[32]); // header placeholder
        var offsets = new ulong[entries.Length];
        for (int i = 0; i < entries.Length; i++)
        {
            while ((ms.Position & 15) != 0)
                ms.WriteByte(0);
            offsets[i] = (ulong)ms.Position;
            byte[] encoded = (byte[])entries[i].Payload.Clone();
            MediaPakReader.XorBytes(encoded, offsets[i]);
            ms.Write(encoded);
        }
        while ((ms.Position & 15) != 0)
            ms.WriteByte(0);
        ulong indexOffset = (ulong)ms.Position;

        using var idxMs = new MemoryStream();
        Span<byte> hdr = stackalloc byte[22];
        for (int i = 0; i < entries.Length; i++)
        {
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(0, 2), (ushort)entries[i].PathBytes.Length);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(2, 8), offsets[i]);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(10, 8), (ulong)entries[i].Payload.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(18, 4), entries[i].Crc);
            idxMs.Write(hdr);
            idxMs.Write(entries[i].PathBytes);
        }
        byte[] indexBytes = idxMs.ToArray();
        MediaPakReader.XorBytes(indexBytes, indexOffset);
        ms.Write(indexBytes);

        byte[] full = ms.ToArray();
        "WOLFMPK1"u8.CopyTo(full.AsSpan(0, 8));
        BinaryPrimitives.WriteUInt16LittleEndian(full.AsSpan(8, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(full.AsSpan(10, 2), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(full.AsSpan(12, 4), (uint)entries.Length);
        BinaryPrimitives.WriteUInt64LittleEndian(full.AsSpan(16, 8), indexOffset);
        BinaryPrimitives.WriteUInt64LittleEndian(full.AsSpan(24, 8), (ulong)indexBytes.Length);
        File.WriteAllBytes(outPath, full);
    }

    private static byte[] BuildMinimalPcmWav(int sampleRate, int samples)
    {
        int dataBytes = samples * 2;
        byte[] wav = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(wav.AsSpan(0, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4, 4), 36 + dataBytes);
        "WAVE"u8.CopyTo(wav.AsSpan(8, 4));
        "fmt "u8.CopyTo(wav.AsSpan(12, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16, 4), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22, 2), 1);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24, 4), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28, 4), sampleRate * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32, 2), 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34, 2), 16);
        "data"u8.CopyTo(wav.AsSpan(36, 4));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40, 4), dataBytes);
        return wav;
    }
}
