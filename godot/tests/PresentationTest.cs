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
