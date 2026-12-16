using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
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

    private void Check(bool condition, string message)
    {
        if (!condition) _failures.Add(message);
    }

    public override void _Ready()
    {
        string dataPath = System.IO.Path.Combine(
            ProjectSettings.GlobalizePath("res://").TrimEnd('/', '\\'), "..", "game_data", "programs.json");
        string savePath = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "lwsmf-presentation-" + Guid.NewGuid().ToString("N") + ".json");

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

        if (_failures.Count > 0)
        {
            foreach (string failure in _failures) GD.PrintErr($"[PresentationTest] FAIL: {failure}");
            GetTree().Quit(1);
            return;
        }

        GD.Print($"PRESENTATION_TEST_OK phase={session.Phase} frames={frames}");
        GetTree().Quit();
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
        ctrl.Setup(bridge, uiStub, customSavePath);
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

        // 16. R2-B3 regressions: truncated multipart returns 400 + cleans staging, favicon bypasses 429,
        //     non-blocking StopServer, Zone-ID IPv6 failure restores _inFlight, ValidateExternalBatch locked file,
        //     corrupt index atomic move, PathRedactor, and MediaPakReader dimension cap.
        TestTruncatedMultipartAndFaviconBypass();
        TestLanPeerClientZoneIdIpv6RestoresInFlight();
        TestImportQueueLockedBatchAndCorruptRename();
        TestPathRedactorAndMediaPakDimensionCap(bridge);
        TestModVfsBridgeLockedConfigFallbacks();

        // 17. R3-B3 regressions: PathRedactor JSON/case-insensitive rules, LanPeerDiscovery TriggerScanNow+Stop stress,
        //     ImportStagingQueue directory failure safety, DefaultSavePath boundary, and MediaPak/Terrain/ModVfs/Session redaction.
        TestRound3PathRedactorRules();
        TestLanPeerDiscoveryScanStopStress();
        TestImportStagingQueueDirectoryErrorSafety();
        TestRound3BridgeErrorRedactionAndDefaultSavePath(bridge, uiStub);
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
        var client = new LanPeerClient();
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
        var client = new LanPeerClient();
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
            bool startedZone = client.StartPullFromPeer("fe80::1%12", 18080, "123456", stageRoot);
            Check(startedZone, "StartPullFromPeer should accept Zone-ID IPv6 syntax and attempt execution");

            Godot.Collections.Dictionary? zoneResult = null;
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < deadline)
            {
                Godot.Collections.Dictionary polled = client.PollPullResult();
                if (polled.Count > 0)
                {
                    zoneResult = polled;
                    break;
                }
                Thread.Sleep(20);
            }

            Check(zoneResult != null && !zoneResult["ok"].AsBool()
                && !string.IsNullOrEmpty(zoneResult["error"].AsString()),
                "Zone-ID IPv6 pull failure must report an error result instead of crashing background task");
            Check(!client.IsPulling(),
                "Zone-ID IPv6 pull failure must reset IsPulling/_inFlight to false");

            // Find an unused loopback port and verify a subsequent pull can start cleanly.
            var probeListener = new TcpListener(IPAddress.Loopback, 0);
            probeListener.Start();
            int unusedPort = ((IPEndPoint)probeListener.LocalEndpoint).Port;
            probeListener.Stop();

            bool restarted = client.StartPullFromPeer("127.0.0.1", unusedPort, "123456", stageRoot);
            Check(restarted, "Subsequent StartPullFromPeer must succeed after Zone-ID IPv6 pull failure");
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

    private void TestRound3PathRedactorRules()
    {
        // R3-17: JSON-escaped Windows double-backslash paths.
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

        // R3-17: Case-insensitive Unix /users and /home paths (macOS APFS).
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
            using (var terrain = new TerrainBridge())
            {
                Check(!terrain.LoadForMap(1, Path.Combine(winUserPrefix, "programs.json")),
                    "TerrainBridge.LoadForMap on missing path must return false cleanly");
                Check(!terrain.LoadMapFromTiles(1, Path.Combine(winUserPrefix, "map_tiles.json"), ""),
                    "TerrainBridge.LoadMapFromTiles on missing path must return false cleanly");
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

                // R3-10: DefaultSavePath must not throw across GodotSharp boundary if LWsmf_SAVE_DIR points to a file.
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
}
