using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using Godot;
using Lwsmf.Core;
using Lwsmf.Presentation;

namespace Lwsmf.Tests;

/// <summary>
/// Walks the core title/new-game chain into SampleMapA (artifact 1005), writes save slot 01, mutates the live
/// state, then reloads and checks that variables, leader and map came back. Also
/// checkpoints an open message and an open choice: reload must reopen the window
/// and resume the same instance at the same pc/wait instead of replaying opcode 101/102.
/// </summary>
public partial class SaveLoadTest : Node
{
    private static int _checks;
    private static int _failures;

    private static void Check(bool ok, string what)
    {
        _checks++;
        if (ok) return;
        _failures++;
        GD.PrintErr("[SaveLoadTest] FAIL: " + what);
    }

    public override void _Ready()
    {
        // Never touch the player's real slot: the whole run works inside a private dir.
        string saveDir = Path.Combine(Path.GetTempPath(), "lwsmf-save-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(saveDir);
        string savePath = Path.Combine(saveDir, "save_01.json");
        string dataPath = Path.Combine(
            ProjectSettings.GlobalizePath("res://").TrimEnd('/', '\\'), "..", "game_data", "programs.json");

        SessionHarness harness;
        try
        {
            harness = new SessionHarness(this, dataPath, savePath);
        }
        catch (Exception ex)
        {
            Check(false, "core session setup failed: " + ex.Message);
            GD.PrintErr($"SAVE_LOAD_TEST_FAILED {_failures}/{_checks}");
            GetTree().Quit(1);
            return;
        }

        GameSession session = harness.Session;
        VmController vm = harness.Vm;
        TestSessionView view = harness.View;

        Check(harness.RunToBedroom(4000), "title chain must reach the map (" + session.Phase + ")");
        if (session.Phase != "bedroom")
        {
            GD.PrintErr($"SAVE_LOAD_TEST_FAILED {_failures}/{_checks}");
            GetTree().Quit(1);
            return;
        }

        // A fresh slot so the test never depends on earlier runs.
        if (File.Exists(savePath)) File.Delete(savePath);
        Check(!session.HasSave, "slot 01 must start empty");

        var vars = vm.Vm.Vars;
        vars.Set(500, 7);
        vars.SetStr(3, "save-test");
        session.MoveLeader(-1, 0, 4);
        int savedX = session.LeaderX;
        int savedY = session.LeaderY;
        var commonSelf = new SelfVars();
        commonSelf.Set(600, 42);
        commonSelf.SetStr(605, "common");
        vm.Vm.CommonSelf[99] = commonSelf;

        Check(session.SaveGame(), "SaveGame must succeed on the map");
        Check(session.HasSave, "slot 01 must exist after SaveGame");
        Check(new FileInfo(savePath).Length > 0, "slot 01 must not be empty");
        Check(!File.Exists(savePath + ".tmp"), "atomic save must not leave a temp file");

        // Diverge from the saved state, then load it back.
        vars.Set(500, 99);
        vars.SetStr(3, "mutated");
        vm.Vm.CommonSelf[99]?.Set(600, 0);
        session.MoveLeader(3, 2, 2);
        Check(session.LoadGame(), "LoadGame must succeed on slot 01");
        Check(session.Phase == "bedroom", "load must land back on a map");
        Check(vars.Get(500) == 7, "number variable must come back as 7 (got " + vars.Get(500) + ")");
        Check(vars.GetStr(3) == "save-test", "string variable must come back");
        Check(session.LeaderX == savedX && session.LeaderY == savedY,
            $"leader must come back at {savedX},{savedY} (got {session.LeaderX},{session.LeaderY})");
        Check(session.MapRuntime != null && session.MapData != null && session.MapData.Id == 1005, "SampleMapA (1005) must be live after load");
        Check(vm.Vm.Instances.Count > 0, "automatic pages should restart after load");
        Check(vm.Vm.CommonSelf.TryGetValue(99, out var restoredCommon) && restoredCommon.Get(600) == 42,
            "common-event self bank must survive save/load");
        Check(vm.Vm.CommonSelf.TryGetValue(99, out var restoredCommonStr) && restoredCommonStr.GetStr(605) == "common",
            "common-event self strings must survive save/load");

        // Picture slots are part of the slot: the layer is rebuilt from the file, not from
        // whatever happened to be on screen when the player pressed load.
        view.DrawPicture(new PictureCmd
        {
            Number = 3, Action = PictureAction.Draw, File = "Picture/face01.png",
            Args = new[] { 0, 0, 0, 0, 200, 300, 400, 50 }, Anchor = 3
        });
        view.DrawPicture(new PictureCmd
        {
            Number = 12000, Action = PictureAction.Draw, File = "Picture/title01.jpg",
            Args = new[] { 0, 0, 0, 0, 255, 0, 0, 100 }
        });
        Check(view.PictureSnapshots().Count == 2, "scene and save-UI picture slots must be live before save");
        Check(session.SaveGame(), "SaveGame must succeed with pictures on screen");
        view.ClearPictures();
        Check(view.PictureSnapshots().Count == 0, "ClearPictures must drop the snapshot slots");
        Check(session.LoadGame(), "LoadGame must succeed with saved pictures");
        var restoredPics = view.PictureSnapshots();
        Check(restoredPics.Count == 1, $"only scene pictures must come back (got {restoredPics.Count})");
        var restored3 = restoredPics.FirstOrDefault(p => p.Number == 3);
        Check(restored3 != null && restored3.File == "Picture/face01.png" && restored3.Anchor == 3
              && restored3.Args.Count == 8 && restored3.Args[7] == 50,
            "restored picture must keep file, anchor and args");
        Check(restoredPics.All(p => p.Number < 12000 || p.Number > 12599),
            "save-UI picture slots must never be persisted");
        view.ClearPictures();

        // Menu coroutines are session UI, not gameplay. Their descendants must not leak
        // into a load, while an unrelated scene coroutine still does.
        var saveRoot = Program.FromSlots(14, "SaveMenu", new List<Slot> { Slot.Command(180, [10000]) });
        var saveChild = Program.FromSlots(131, "SaveSlot", new List<Slot> { Slot.Command(180, [10000]) });
        var saveCaller = Program.FromSlots(90013, "SaveCaller", new List<Slot> { Slot.Command(172) });
        vm.Vm.RegisterProgram(saveRoot);
        vm.Vm.RegisterProgram(saveChild);
        vm.Vm.RegisterProgram(saveCaller);
        Instance saveUi = vm.Vm.CreateInstance(14)!;
        Instance saveUiChild = vm.Vm.CreateInstance(131, saveUi.Id)!;
        Instance saveCallerInst = vm.Vm.CreateInstance(90013)!;
        saveCallerInst.Wait.WaitForChild(saveUi.Id);
        SaveState? filtered = session.BuildSaveState();
        Check(filtered != null, "save state must build with menu UI live");
        Check(filtered != null && filtered.Instances.All(i => i.EventId is not (14 or 131)),
            "CE14/CE131 and their descendants must be filtered from saved instances");
        SavedInstance? savedCaller = filtered?.Instances.FirstOrDefault(i => i.Id == saveCallerInst.Id);
        Check(savedCaller != null, "a non-save caller must survive the filter");
        Check(savedCaller?.WaitKind == (int)WaitStateKind.None && savedCaller.WaitChild == 0
              && savedCaller.WaitFrames == 0 && savedCaller.WaitBlock == 0,
            "a caller waiting on filtered save UI must not keep a dangling child wait");
        vm.Vm.StopInstance(saveCallerInst.Id);
        vm.Vm.StopInstance(saveUiChild.Id);
        vm.Vm.StopInstance(saveUi.Id);

        // Arm the map's conversation page and save in the middle of its message: the load
        // must resume the same coroutine instead of replaying the opcode that opened it.
        // SampleMapA event 4 page 4 (parallel): 63=1, 62=0, 464=0, 60=0 opens its
        // message; the same page later offers the two-option sleep choice (pc 102).
        vars.Set(63, 1);
        vars.Set(62, 0);
        vars.Set(464, 0);
        vars.Set(60, 0);
        int messageGuard = 0;
        while (!vm.IsWaitingForMessage() && messageGuard++ < 2000) session.AdvanceFrame();
        Check(vm.IsWaitingForMessage(), "event 4 must open a message");
        Check(view.HasMessage, "view must show the message window");
        string messageText = view.MessageText;
        MapEventState? event4 = session.MapRuntime?.Events.FirstOrDefault(e => e.Def.Id == 4 && e.InstanceId > 0);
        int liveId = event4?.InstanceId ?? -1;
        Instance? liveMessage = liveId > 0 ? vm.Vm.FindInstance(liveId) : null;
        Check(liveMessage != null, "event 4 must have a live instance while waiting");
        int savedPc = liveMessage?.Pc ?? -1;
        int savedWait = (int)(liveMessage?.Wait.Kind ?? WaitStateKind.None);
        Check(session.SaveGame(), "SaveGame must succeed while a message is open");

        session.DismissMessage();
        for (int i = 0; i < 8; i++) session.AdvanceFrame();
        Check(session.LoadGame(), "LoadGame must succeed from a message checkpoint");
        Check(view.HasMessage, "message must be visible again after load");
        Check(view.MessageText == messageText, "message text must be identical after load");
        Instance? resumed = vm.Vm.FindInstance(liveId);
        Check(resumed != null, "the same instance id must be live after load");
        Check(resumed?.Pc == savedPc, $"pc must resume at {savedPc} (got {resumed?.Pc})");
        Check((int)(resumed?.Wait.Kind ?? WaitStateKind.None) == savedWait, "wait state must resume unchanged");
        Check(session.MapRuntime?.Events.FirstOrDefault(e => e.Def.Id == 4 && e.InstanceId == liveId) != null,
            "map event 4 must point at the resumed instance");

        // Same checkpoint rule for a choice: reopen the options instead of rerunning the
        // opcode 102, and keep the waiting instance at its pc.
        session.DismissMessage();
        int choiceGuard = 0;
        while (!vm.IsWaitingForChoice() && choiceGuard++ < 2000) session.AdvanceFrame();
        Check(vm.IsWaitingForChoice(), "event 4 must open a choice");
        Check(view.HasChoices, "view must show the choice window");
        string choiceText = string.Join("|", vm.GetCurrentChoices());
        Instance? liveChoice = vm.Vm.FindInstance(liveId);
        int choicePc = liveChoice?.Pc ?? -1;
        int choiceWait = (int)(liveChoice?.Wait.Kind ?? WaitStateKind.None);
        Check(session.SaveGame(), "SaveGame must succeed while a choice is open");
        SaveState? choiceSlot = SaveCodec.Read(session.SavePath);
        Check(choiceSlot?.Dialogue != null, "choice checkpoint must save its dialogue block");
        if (choiceSlot?.Dialogue != null)
        {
            choiceSlot.Dialogue.AllowCancel = false;
            SaveCodec.Write(session.SavePath, choiceSlot);
        }

        vm.SelectChoice(0);
        for (int i = 0; i < 4; i++) session.AdvanceFrame();
        Check(session.LoadGame(), "LoadGame must succeed from a choice checkpoint");
        Check(view.HasChoices, "choice window must be visible again after load");
        Check(!session.ChoiceAllowsCancel, "a non-cancellable choice must stay locked after load");
        Check(string.Join("|", vm.GetCurrentChoices()) == choiceText, "choice options must be identical after load");
        Instance? resumedChoice = vm.Vm.FindInstance(liveId);
        Check(resumedChoice?.Pc == choicePc, $"choice pc must resume at {choicePc} (got {resumedChoice?.Pc})");
        Check((int)(resumedChoice?.Wait.Kind ?? WaitStateKind.None) == choiceWait, "choice wait state must resume unchanged");

        // Title menu row 1 (load) must restore the same slot from a fresh boot.
        SessionHarness harness2 = new(this, dataPath, savePath);
        harness2.Session.AutoPickChoice = false;
        GameSession session2 = harness2.Session;
        VmController vm2 = harness2.Vm;
        int titleGuard = 0;
        while (session2.Phase == "title" && !session2.HasChoices && titleGuard++ < 3000)
        {
            session2.AdvanceFrame();
        }
        Check(session2.HasChoices, "title menu must open");
        if (session2.HasChoices) session2.PickChoice(1);
        int loadGuard = 0;
        while (session2.Phase != "bedroom" && session2.Phase != "failed" && loadGuard++ < 2000)
        {
            session2.AdvanceFrame();
        }
        Check(session2.Phase == "bedroom", "title load must reach the map (" + session2.Phase + ")");
        Check(vm2.Vm.Vars.Get(500) == 7, "title load must restore variables");
        Check(session2.LeaderX == savedX && session2.LeaderY == savedY, "title load must restore the leader");

        // A teleport is queued and applied at the frame boundary, never during the VM step
        // (M1-P1-06): the map switch must not free instances the frame is still walking.
        vm2.EmitSignal(VmController.SignalName.TeleportRequested, 0, 1008, 5, 7, 0);
        Check(session2.MapData?.Id == 1005, "a teleport must not apply inside the VM frame");
        session2.AdvanceFrame();
        Check(session2.MapData?.Id == 1008, $"a teleport must switch maps at the frame boundary (got {session2.MapData?.Id})");
        Check(session2.LeaderX == 5 && session2.LeaderY == 7,
            $"a teleport must place the leader at 5,7 (got {session2.LeaderX},{session2.LeaderY})");
        session2.AdvanceFrame();
        Check(session2.MapData?.Id == 1008, "an applied teleport must not repeat");

        // Only the leader (target -1 or 0) may switch maps; a non-leader target is ignored.
        vm2.EmitSignal(VmController.SignalName.TeleportRequested, 5, 1, 1, 1, 0);
        session2.AdvanceFrame();
        Check(session2.MapData?.Id == 1008, "a non-leader teleport must not switch maps");
        Check(session2.LeaderX == 5 && session2.LeaderY == 7, "a non-leader teleport must not move the leader");

        // One programs.json parse must be shared by every loader (M1-P2-02).
        Check(ProgramLoader.CachedArtifactCount >= 1, "programs.json must be cached after the title chain");
        int cachedBefore = ProgramLoader.CachedArtifactCount;
        ProgramLoader.LoadMapEvents(dataPath, "Map001.mps", 1);
        Check(ProgramLoader.CachedArtifactCount == cachedBefore, "a repeated load must reuse the cached document");
        ProgramLoader.ClearCache();
        Check(ProgramLoader.CachedArtifactCount == 0, "ClearCache must drop parsed artifacts");

        // Sparse SelfVars: trailing zero slots and empty strings must not be written.
        var packed = EventSelfVars.Pack(9, new[] { 3, 4, 0, 0 }, new[] { "x", "", "" });
        Check(packed.NumMap?.Count == 2 && packed.StrMap?.Count == 1,
            $"sparse self vars must keep only used slots (nums={packed.NumMap?.Count} str={packed.StrMap?.Count})");
        var expanded = new SelfVars();
        expanded.Restore(packed);
        Check(expanded.Get(0) == 3 && expanded.Get(1) == 4 && expanded.GetStr(0) == "x",
            "sparse self vars must expand back into the dense bank");

        // The slot must stay small enough for a single-screen save; full 1000-slot
        // SelfVars snapshots used to push it past 700 KB.
        long saveBytes = new FileInfo(savePath).Length;
        Check(saveBytes < 50 * 1024, $"save slot must stay under 50 KB (got {saveBytes} bytes)");

        // Schema guard: negative and future versions are rejected; v1 and pre-versioned (0) slots migrate to current.
        string savedJson = File.ReadAllText(savePath);
        string currentSchemaToken = $"\"schema_version\": {SaveState.SchemaVersionNumber}";
        Check(SaveCodec.FromJson(savedJson.Replace(currentSchemaToken, "\"schema_version\": 99")) == null,
            "schema_version 99 must be rejected");
        SaveState? migratedV1 = SaveCodec.FromJson(savedJson.Replace(currentSchemaToken, "\"schema_version\": 1"));
        Check(migratedV1 != null && migratedV1.SchemaVersion == SaveState.SchemaVersionNumber && migratedV1.DbOverlays != null,
            "schema_version 1 must migrate to current schema version with DbOverlays initialized");
        SaveState? migratedV0 = SaveCodec.FromJson(savedJson.Replace(currentSchemaToken, "\"schema_version\": 0"));
        Check(migratedV0 != null && migratedV0.SchemaVersion == SaveState.SchemaVersionNumber,
            "schema_version 0 must migrate to current schema version");
        SaveState? rejectedNeg = SaveCodec.FromBytes(System.Text.Encoding.UTF8.GetBytes(
            savedJson.Replace(currentSchemaToken, "\"schema_version\": -1")));
        Check(rejectedNeg == null,
            "negative schema_version via FromBytes must be rejected");

        // Corrupt main + good .bak: ReadWithSource must fall back, and the backup must
        // survive a rewrite attempt from the corrupt file.
        var beforeBackup = SaveCodec.Read(savePath);
        Check(beforeBackup != null, "slot 01 must be readable before backup test");
        if (beforeBackup != null) SaveCodec.Write(savePath, beforeBackup);
        Check(File.Exists(savePath + ".bak"), "second save must rotate a .bak");
        if (beforeBackup != null)
        {
            File.WriteAllText(savePath, "{ broken");
            var readResult = SaveCodec.ReadWithSource(savePath);
            Check(readResult.State != null, "corrupt main must recover from .bak");
            Check(readResult.Source == SaveSlotSource.Backup, "read must report the backup source");
            Check(readResult.State?.MapId == 1005 && readResult.State?.Vars.Count > 0,
                "backup must restore the saved map and vars");
            // The live session must expose the source and remain playable after the fallback.
            Check(session.LoadGame(), "LoadGame must succeed from the .bak fallback");
            Check(session.LoadedFrom == SaveSlotSource.Backup && session.LoadedFromBackup,
                "session must report the backup slot");
            Check(session.Phase == "bedroom", "backup load must leave a playable bedroom");
            Check(view.Status.Contains("from backup"), "status must name the backup slot");

            var recovered = SaveCodec.Read(savePath);
            Check(recovered != null, "Read compatibility API must recover from .bak");
            if (recovered != null) SaveCodec.Write(savePath, recovered);

            // Both files corrupt: a failed load must not disturb the live bedroom.
            string phaseBefore = session.Phase;
            int mapBefore = session.MapData?.Id ?? -1;
            string leaderBefore = $"{session.LeaderX},{session.LeaderY}";
            File.WriteAllText(savePath, "{ broken");
            File.WriteAllText(savePath + ".bak", "{ broken");
            Check(!session.LoadGame(), "LoadGame must fail when both slots are corrupt");
            Check(session.Phase == phaseBefore && (session.MapData?.Id ?? -1) == mapBefore
                && $"{session.LeaderX},{session.LeaderY}" == leaderBefore,
                "a failed load must keep the live bedroom");
            // Restore both slots for the rotation-protection checks below.
            SaveCodec.Write(savePath, recovered!);
            SaveCodec.Write(savePath, recovered!);
        }

        // A corrupt main must never clobber the last good backup.
        var good = SaveCodec.Read(savePath);
        Check(good != null, "slot must be readable before bak-protection test");
        if (good != null && File.Exists(savePath + ".bak"))
        {
            string bakBefore = File.ReadAllText(savePath + ".bak");
            File.WriteAllText(savePath, "{ not json");
            SaveCodec.Write(savePath, good);
            Check(File.ReadAllText(savePath + ".bak") == bakBefore,
                "a corrupt main must not overwrite the good .bak during rotation");
            Check(!File.Exists(savePath + ".bak.tmp"), "backup rotation must not leave a temp file");
        }
        Check(SaveCodec.Read(savePath) != null, "slot must be writable again after corruption");
        File.Delete(savePath);
        Check(session.HasSave, "a lone .bak must still count as an existing slot");
        Check(SaveCodec.Read(savePath) != null, "a lone .bak must be loadable");
        var loneResult = SaveCodec.ReadWithSource(savePath);
        Check(loneResult.State != null && loneResult.Source == SaveSlotSource.Backup,
            "a missing main must load from the backup source");
        var restoredState = SaveCodec.Read(savePath);
        if (restoredState != null) SaveCodec.Write(savePath, restoredState);

        // Codec guards for hand-edited JSON: out-of-range sparse keys, duplicate
        // instance ids and unknown wait kinds must be rejected, not expanded.
        var probe = new SaveState { MapId = 1, MapFile = "Map001.mps", LeaderX = 2, LeaderY = 3 };
        Check(SaveCodec.FromJson(SaveCodec.ToJson(probe)) != null, "minimal state must validate");
        probe.MapFile = "../Map001.mps";
        Check(SaveCodec.FromJson(SaveCodec.ToJson(probe)) == null, "a map file escaping the asset root must be rejected");
        probe.MapFile = "Map001.mps";
        probe.SelfVars.Add(new EventSelfVars { Id = 4, NumMap = new Dictionary<int, int> { [-1] = 5 } });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(probe)) == null, "negative self-var key must be rejected");
        probe.SelfVars[0] = new EventSelfVars { Id = 4, NumMap = new Dictionary<int, int> { [1000] = 5 } };
        Check(SaveCodec.FromJson(SaveCodec.ToJson(probe)) == null, "self-var key 1000 must be rejected");
        probe.SelfVars[0] = new EventSelfVars { Id = 4, NumMap = new Dictionary<int, int> { [999] = 5 } };
        Check(SaveCodec.FromJson(SaveCodec.ToJson(probe)) != null, "self-var key 999 must be accepted");
        probe.SelfVars.Add(new EventSelfVars { Id = 4 });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(probe)) == null, "duplicate self-var ids must be rejected");

        // Picture slots follow the same rule: nullable JSON stays loadable, duplicates and
        // unknown actions reject the whole slot.
        var picProbe = new SaveState { MapId = 1, MapFile = "Map001.mps" };
        picProbe.Pictures.Add(new SavedPicture { Number = 1, Action = 0, File = "a.png", Args = new() { 1 } });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(picProbe)) != null, "a valid picture slot must serialize");
        picProbe.Pictures.Add(new SavedPicture { Number = 1, Action = 0 });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(picProbe)) == null, "duplicate picture numbers must be rejected");
        picProbe.Pictures.Clear();
        picProbe.Pictures.Add(new SavedPicture { Number = 1, Action = 9 });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(picProbe)) == null, "unknown picture action must be rejected");
        picProbe.Pictures.Clear();
        picProbe.Pictures.Add(new SavedPicture { Number = 2, Action = 0, Args = new() { 1, 2 } });
        picProbe.Pictures[0].File = null!;
        Check(SaveCodec.FromJson(SaveCodec.ToJson(picProbe)) != null, "null picture file must normalize to empty");
        picProbe.Pictures.Clear();
        picProbe.Pictures.Add(new SavedPicture { Number = 3, Action = 0, File = "../escape.png" });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(picProbe)) == null, "a picture path escaping the asset root must be rejected");
        picProbe.Pictures[0].File = "Picture/..\\evil.png";
        Check(SaveCodec.FromJson(SaveCodec.ToJson(picProbe)) == null, "a nested .. segment must be rejected");
        picProbe.Pictures[0].File = "C:/windows/evil.png";
        Check(SaveCodec.FromJson(SaveCodec.ToJson(picProbe)) == null, "an absolute drive path must be rejected");
        picProbe.Pictures[0].File = "Picture/face01.png";
        Check(SaveCodec.FromJson(SaveCodec.ToJson(picProbe)) != null, "a nested asset name must still load");

        // W4: audio tracks are part of the slot; channel/file/volume/loop/tempo are checked.
        var audioProbe = new SaveState { MapId = 1, MapFile = "Map001.mps" };
        audioProbe.Audio.Add(new SavedAudio { Channel = 0, File = "BGM/x.ogg", Volume = 70, Loop = true, LoopPoint = 120, Tempo = 100 });
        audioProbe.Audio.Add(new SavedAudio { Channel = 2, File = "Sound/x.ogg", Volume = 100 });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(audioProbe)) != null, "a valid audio track set must serialize");
        audioProbe.Audio.Add(new SavedAudio { Channel = 0, File = "BGM/y.ogg" });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(audioProbe)) == null, "duplicate audio channels must be rejected");
        audioProbe.Audio.RemoveAt(2);
        audioProbe.Audio[0].Channel = 3;
        Check(SaveCodec.FromJson(SaveCodec.ToJson(audioProbe)) == null, "an audio channel above BGS must be rejected");
        audioProbe.Audio[0].Channel = 0;
        audioProbe.Audio[0].Volume = 250;
        Check(SaveCodec.FromJson(SaveCodec.ToJson(audioProbe)) == null, "an out-of-range audio volume must be rejected");
        audioProbe.Audio[0].Volume = 70;
        audioProbe.Audio[0].Tempo = 500;
        Check(SaveCodec.FromJson(SaveCodec.ToJson(audioProbe)) == null, "an out-of-range tempo must be rejected");
        audioProbe.Audio[0].Tempo = 100;
        audioProbe.Audio[0].LoopPoint = 86_400 * 60 + 1;
        Check(SaveCodec.FromJson(SaveCodec.ToJson(audioProbe)) == null, "an unbounded audio loop point must be rejected");
        audioProbe.Audio[0].LoopPoint = 0;
        audioProbe.Audio[0].File = "../escape.ogg";
        Check(SaveCodec.FromJson(SaveCodec.ToJson(audioProbe)) == null, "an audio path escaping the asset root must be rejected");
        audioProbe.Audio[0].File = "BGM/x.ogg";
        audioProbe.Audio[0].PositionMs = -1;
        Check(SaveCodec.FromJson(SaveCodec.ToJson(audioProbe)) == null, "a negative audio position must be rejected");
        probe.SelfVars.RemoveAt(1);
        probe.Instances.Add(new SavedInstance { Id = 1, EventId = 1, Kind = "ce", Pc = 0 });
        probe.Instances.Add(new SavedInstance { Id = 1, EventId = 1, Kind = "ce", Pc = 0 });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(probe)) == null, "duplicate instance ids must be rejected");
        probe.Instances.Clear();
        probe.Instances.Add(new SavedInstance { Id = 1, EventId = 1, Kind = "ce", Pc = 0, WaitKind = 9 });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(probe)) == null, "unknown wait kind must be rejected");
        probe.Instances.Clear();
        probe.Instances.Add(new SavedInstance { Id = 2, ParentId = 9, EventId = 1, Kind = "ce", Pc = 0 });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(probe)) == null, "orphan parent id must be rejected");

        // D1: opcodes 220/221/222 reach the session that owns the slot files. Before this
        // the host answered null, so the retail title's system-data probes all read 0.
        string sysPath = Path.Combine(saveDir, "System.json");
        if (File.Exists(sysPath)) File.Delete(sysPath);
        Check(session.HandleSaveLoad(new SaveOp
        {
            Opcode = 221,
            File = new SaveTarget("Save/System.sav"),
            Address = 2_000_300,
        }) == 0, "221 on a missing tier must answer 0");
        Check(session.HandleSaveLoad(new SaveOp
        {
            Opcode = 222,
            File = new SaveTarget("Save/System.sav"),
            Address = 2_000_300,
            Value = 7,
        }) == null, "222 must write without a VM result");
        Check(File.Exists(sysPath), "a path operand must map beside slot 01 (" + sysPath + ")");
        Check(session.HandleSaveLoad(new SaveOp
        {
            Opcode = 221,
            File = new SaveTarget("Save/System.sav"),
            Address = 2_000_300,
        }) == 7, "221 must read back what 222 wrote");
        Check(session.HandleSaveLoad(new SaveOp
        {
            Opcode = 221,
            File = new SaveTarget("save/system.sav"),
            Address = 2_000_300,
        }) == 7, "221 must resolve save/system.sav case-insensitively to System.json");

        // 222/221 also persists StrVar and SysVar above index 12.
        session.HandleSaveLoad(new SaveOp
        {
            Opcode = 222,
            File = new SaveTarget("Save/System.sav"),
            Address = Magic.StrBase + 5,
            StringValue = "persist-str",
            IsString = true,
        });
        var readStrOp = new SaveOp
        {
            Opcode = 221,
            File = new SaveTarget("Save/System.sav"),
            Address = Magic.StrBase + 5,
            Destination = Magic.StrBase + 5,
        };
        session.HandleSaveLoad(readStrOp);
        Check(readStrOp.LoadedString == "persist-str",
            $"221/222 StrVar roundtrip failed (got '{readStrOp.LoadedString}')");
        session.HandleSaveLoad(new SaveOp
        {
            Opcode = 222,
            File = new SaveTarget("Save/System.sav"),
            Address = Magic.SysBase + 100,
            Value = 80,
        });
        Check(session.HandleSaveLoad(new SaveOp
        {
            Opcode = 221,
            File = new SaveTarget("Save/System.sav"),
            Address = Magic.SysBase + 100,
        }) == 80, "221/222 must support SysVar > 12 (Sys[100])");

        // 220 with a path operand is the retail system-data file: banks only, no map and
        // no coroutine state, and the load is deferred to the frame boundary.
        vars.Set(300, 41);
        Check(session.HandleSaveLoad(new SaveOp
        {
            Opcode = 220,
            Mode = 0,
            File = new SaveTarget("Save/System.sav"),
        }) == null, "220 save of system data must answer null");
        vars.Set(300, 0);
        Check(session.HandleSaveLoad(new SaveOp
        {
            Opcode = 220,
            Mode = 1,
            File = new SaveTarget("Save/System.sav"),
        }) == null, "220 load of system data must defer to the frame boundary");
        session.AdvanceFrame();
        Check(vars.Get(300) == 41, "220 system load must restore the normal bank (got " + vars.Get(300) + ")");
        Check(session.Phase == "bedroom", "220 system load must not leave the live map (" + session.Phase + ")");

        // 221 with flag == 1 indirect address + CData (1_100_000_000) numeric and string cells
        // (CE94 pc 335/345/348 save-card party & hero icon lookup). Use slot 2 so slot 1 stays untouched.
        var op221Prog = Program.FromSlots(940, "Op221CData", new List<Slot>
        {
            Slot.Command(221, [1_600_011, 2, 1_600_062, 1]),
            Slot.Command(221, [1_600_007, 2, 1_600_064, 1]),
            Slot.Command(172)
        });
        vm.Vm.RegisterProgram(op221Prog);
        Instance? op221Inst = vm.Vm.CreateInstance(940);
        Check(op221Inst != null, "221 CData test instance must start");
        if (op221Inst != null)
        {
            vm.Database(new DbOp
            {
                Container = DbContainer.CData,
                Direction = DbDirection.Write,
                DbType = 6,
                DataId = 0,
                ItemId = 1,
                Source = new DbValue(12)
            });
            string slot2Path = session.SlotSavePath(2);
            Check(session.SaveGameTo(slot2Path, 2), "SaveGameTo(slot 2) must persist op250 CData overlays");
            // Mutate live CData after saving so 221 proves it reads slot 2's overlay, not live memory.
            vm.Database(new DbOp
            {
                Container = DbContainer.CData,
                Direction = DbDirection.Write,
                DbType = 6,
                DataId = 0,
                ItemId = 1,
                Source = new DbValue(77)
            });
            op221Inst.Self.Set(662, 1_106_000_001); // CData[6][0][1] -> hero id 12 from slot 2
            op221Inst.Self.Set(664, 1_100_001_203); // CData[0][12][3] -> "SystemFile/charicon.png"
            int budget = 32;
            vm.Vm.StepInstance(op221Inst, ref budget);
            Check(op221Inst.Self.Get(611) == 12,
                $"221 flag==1 CData numeric must return 12 from saved overlay (got {op221Inst.Self.Get(611)})");
            Check(op221Inst.Self.GetStr(607) == "SystemFile/charicon.png",
                $"221 flag==1 CData string must store into cself[7] (got '{op221Inst.Self.GetStr(607)}')");

            // LoadGameFrom(slot 2) must clear live overlay (77) and restore saved overlay (12).
            Check(session.LoadGameFrom(slot2Path), "LoadGameFrom(slot 2) must restore persisted op250 overlays");
            DbValue? restoredCell = vm.Database(new DbOp
            {
                Container = DbContainer.CData,
                Direction = DbDirection.Read,
                DbType = 6,
                DataId = 0,
                ItemId = 1
            });
            Check(restoredCell != null && !restoredCell.IsString && restoredCell.Num == 12,
                $"LoadGameFrom must restore CData[6][0][1]==12 and wipe stale live 77 (got {restoredCell?.Num})");
        }

        // Strict gate: the whole title -> new game -> load chain must not meet an
        // unimplemented opcode; either it threw already or this counter caught it.
        Check(!vm.Vm.Faulted, "save-load chain must not fault the VM (" + vm.Vm.FaultReason + ")");
        Check(vm.Vm.UnhandledOpcodeCount == 0,
            $"save-load chain saw {vm.Vm.UnhandledOpcodeCount} unhandled opcodes");
        Check(!vm2.Vm.Faulted, "title-load chain must not fault the VM (" + vm2.Vm.FaultReason + ")");
        Check(vm2.Vm.UnhandledOpcodeCount == 0,
            $"title-load chain saw {vm2.Vm.UnhandledOpcodeCount} unhandled opcodes");

        // Legacy slots may still name a child that the save-UI filter removed. Restore
        // must release that waiter rather than parking the caller forever.
        SaveState? dangling = session.BuildSaveState();
        Check(dangling != null, "save state must build for the dangling-wait probe");
        const int danglingCallerId = 9100;
        dangling?.Instances.Add(new SavedInstance
        {
            Id = danglingCallerId,
            EventId = 90013,
            Kind = "ce",
            Pc = 0,
            WaitKind = (int)WaitStateKind.Child,
            WaitChild = 999_999
        });
        string danglingPath = Path.Combine(saveDir, "save_dangling.json");
        if (dangling != null) SaveCodec.Write(danglingPath, dangling);
        Check(session.LoadGameFrom(danglingPath), "a slot with a missing child wait must still load");
        Instance? restoredCaller = vm.Vm.FindInstance(danglingCallerId);
        Check(restoredCaller != null && restoredCaller.Wait.Kind == WaitStateKind.None,
            "restore must release a caller whose saved child no longer exists");
        Check(restoredCaller?.JustResumedFromChild == true,
            "a released child waiter must resume like a normal child return");

        // Save/Load must filter transient universal/menu popup slots (15000..16999, e.g. CE64/CE101).
        SaveState? filteredState = session.BuildSaveState();
        filteredState?.Pictures.Add(new SavedPicture { Number = 15000, Kind = 4, File = "SystemFile/WindowBase.png", Args = [0, 1, 1, 1, 255, 512, 288, 100, 0] });
        filteredState?.Pictures.Add(new SavedPicture { Number = 16000, Kind = 4, File = "SystemFile/WindowBase.png", Args = [0, 1, 1, 1, 255, 512, 384, 100, 0] });
        if (filteredState != null)
        {
            filteredState.PlayFrames = -5;
            filteredState.Audio.Add(new SavedAudio { Channel = 2, File = "SE/cancel1.mp3", Volume = 80, Loop = false });
            filteredState.Audio.Add(new SavedAudio { Channel = 0, File = "BGM/title.ogg", Volume = 70, Loop = true });
        }
        string filteredPath = Path.Combine(saveDir, "save_filtered.json");
        if (filteredState != null) SaveCodec.Write(filteredPath, filteredState);
        SaveReadResult migratedRead = SaveCodec.ReadWithSource(filteredPath);
        Check(migratedRead.State != null && migratedRead.State.PlayFrames == 0,
            "SaveMigrator must clamp negative play frames at ReadWithSource");
        Check(migratedRead.State != null && !migratedRead.State.Pictures.Any(p => p.Number is 15000 or 16000),
            "SaveMigrator must strip transient UI pictures at ReadWithSource");
        Check(migratedRead.State != null && migratedRead.State.Audio.Count == 1 && migratedRead.State.Audio[0].Channel == 0,
            "SaveMigrator must drop transient SE audio while keeping BGM/BGS");
        Check(session.LoadGameFrom(filteredPath), "filtered UI picture slot must load cleanly");
        Check(!view.SnapshotPictures().Any(p => p.Number is 15000 or 16000),
            "load must exclude transient menu/popup picture slots 15000 and 16000");

        // Loading a save during an input-denied cutscene or with pending 211 reservations must
        // wipe both opcode 126 permissions and queued reservations so the loaded save is interactive.
        vm.Vm.ApplyInputPermission(0x0201);      // deny OK
        vm.Vm.ApplyInputPermission(0x1000_0200); // device deny
        vm.Reserve(4);
        Check(vm.PendingReserveCount == 1, "test setup must queue one 211 reservation");
        Check(session.LoadGameFrom(filteredPath), "reload with active deny/reserve must succeed");
        Check(session.BasicAllDeny == 0 && !vm.Vm.DeviceDeny,
            "load must reset opcode 126 input permissions from prior cutscene");
        Check(vm.PendingReserveCount == 0, "load must clear queued 211 reservations from prior state");

        // Killing a coroutine while waiting on choice/message must resync VmController wait flags
        // and let GameSession close the stale UI overlay immediately.
        Check(session.LoadGame(), "reload slot while choice wait is open");
        Check(vm.IsWaitingForChoice() && view.HasChoices, "loaded slot must reopen choice UI");
        Instance? killedWaiter = vm.Vm.FindInstance(liveId);
        Check(killedWaiter != null, "choice waiter must exist before force-stop");
        if (killedWaiter != null) vm.Vm.StopInstance(killedWaiter.Id);
        session.AdvanceFrame();
        Check(!vm.IsWaitingForChoice() && !view.HasChoices,
            "killing a choice-waiting coroutine must clear IsWaitingForChoice and close choices");

        // Audio tracks saved with tempo <= 0 normalize cleanly to 100 instead of failing validation,
        // and WaitStateKind.KeyInput round-trips across save/load.
        SaveState? audioAndKeyState = session.BuildSaveState();
        Check(audioAndKeyState != null, "save state must build for tempo/keywait probe");
        if (audioAndKeyState != null)
        {
            audioAndKeyState.Audio.Add(new SavedAudio { Channel = 0, File = "BGM/sparrows.mp3", Volume = 80, Loop = true, Tempo = 0 });
            audioAndKeyState.Instances.Add(new SavedInstance
            {
                Id = 9200,
                EventId = 90013,
                Kind = "ce",
                Pc = 1,
                WaitKind = (int)WaitStateKind.KeyInput,
                WaitKeyTarget = 2_000_055,
                WaitKeyMask = 177
            });
            string zeroTempoPath = Path.Combine(saveDir, "save_zero_tempo.json");
            SaveCodec.Write(zeroTempoPath, audioAndKeyState);
            Check(session.LoadGameFrom(zeroTempoPath), "slot with tempo=0 BGM and KeyInput wait must load cleanly");
            SaveState? normalized = SaveCodec.Read(zeroTempoPath);
            Check(normalized != null && normalized.Audio.Count == 1 && normalized.Audio[0].Tempo == 100,
                "SaveCodec must normalize tempo == 0 to 100");
            Instance? keyWaiter = vm.Vm.FindInstance(9200);
            Check(keyWaiter != null && keyWaiter.Wait.Kind == WaitStateKind.KeyInput && keyWaiter.Wait.KeyMask == 177,
                "KeyInput wait state must round-trip across save/load");
        }

        // SaveMigrator & SaveCodec boundaries: >256 transient UI pictures stripped before MaxPictures,
        // negative screen-layer pic.Number preserved, null JSON elements/arrays safe, negative tempo
        // rejected, O(N) instance cycle/chain validation, dangling references, and FromBytes size cap.
        var uiOverflow = new SaveState { MapId = 1, MapFile = "Map001.mps", SchemaVersion = 0 };
        for (int i = 0; i < 270; i++)
        {
            uiOverflow.Pictures.Add(new SavedPicture { Number = SaveMigrator.UiPictureFirst + i, Action = 0 });
        }
        uiOverflow.Pictures.Add(new SavedPicture { Number = -2, Action = 0, File = "Picture/bg.png" });
        uiOverflow.Pictures.Add(new SavedPicture { Number = 5, Action = 0, File = "Picture/fg.png" });
        SaveState? migratedOverflow = SaveCodec.FromJson(SaveCodec.ToJson(uiOverflow));
        Check(migratedOverflow != null && migratedOverflow.SchemaVersion == SaveState.SchemaVersionNumber
              && migratedOverflow.Pictures.Count == 2
              && migratedOverflow.Pictures.Any(p => p.Number == -2)
              && migratedOverflow.Pictures.Any(p => p.Number == 5),
            "SaveMigrator must strip >256 transient UI pictures before MaxPictures check while keeping negative screen-layer numbers");

        string nullStringsSelf = "{\"schema\":\"lwsmf.save\",\"schema_version\":1,\"self_vars\":[{\"id\":1,\"nums\":null,\"strings\":null}]}";
        Check(SaveCodec.FromJson(nullStringsSelf) != null,
            "EventSelfVars with null nums/strings arrays must load without throwing");
        string nullStringElem = "{\"schema\":\"lwsmf.save\",\"schema_version\":1,\"self_vars\":[{\"id\":1,\"strings\":[\"ok\",null]}]}";
        Check(SaveCodec.FromJson(nullStringElem) == null,
            "EventSelfVars with null element inside strings must be rejected cleanly");

        foreach (string field in new[] { "audio", "pictures", "instances", "map_events" })
        {
            string corruptNullElem = $"{{\"schema\":\"lwsmf.save\",\"schema_version\":1,\"{field}\":[null]}}";
            Check(SaveCodec.FromJson(corruptNullElem) == null,
                $"null element in {field} must be rejected without throwing");
        }

        // Corrupt main with null array element must fall back to .bak and never crash Write.
        string nullElemPath = Path.Combine(saveDir, "save_null_elem.json");
        SaveCodec.Write(nullElemPath, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps" });
        SaveCodec.Write(nullElemPath, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps" });
        File.WriteAllText(nullElemPath, "{\"schema\":\"lwsmf.save\",\"schema_version\":1,\"pictures\":[null]}");
        SaveReadResult nullFallback = SaveCodec.ReadWithSource(nullElemPath);
        Check(nullFallback.Ok && nullFallback.Source == SaveSlotSource.Backup,
            "null element in main save must trigger .bak fallback without NRE");
        SaveCodec.Write(nullElemPath, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps" });
        Check(SaveCodec.Read(nullElemPath) != null, "Write must succeed over a main slot containing null elements");

        var negTempo = new SaveState { MapId = 1, MapFile = "Map001.mps" };
        negTempo.Audio.Add(new SavedAudio { Channel = 0, File = "BGM/x.ogg", Tempo = -10 });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(negTempo)) == null,
            "negative audio tempo must be rejected rather than normalized to 100");

        var refProbe = new SaveState { MapId = 1, MapFile = "Map001.mps" };
        refProbe.Instances.Add(new SavedInstance { Id = 1, EventId = 1, Kind = "ce", Pc = 0 });
        refProbe.MapEvents.Add(new SavedMapEvent { Id = 1, InstanceId = 999 });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(refProbe)) == null,
            "dangling MapEvent.InstanceId must be rejected");
        refProbe.MapEvents.Clear();
        refProbe.Instances[0] = new SavedInstance { Id = 1, EventId = 1, Kind = "ce", WaitKind = (int)WaitStateKind.KeyInput, WaitKeyTarget = -1 };
        Check(SaveCodec.FromJson(SaveCodec.ToJson(refProbe)) == null,
            "negative WaitKeyTarget on KeyInput wait must be rejected");
        refProbe.Instances[0] = new SavedInstance { Id = 1, EventId = 1, Kind = "ce", WaitKind = (int)WaitStateKind.Child, WaitChild = 1 };
        Check(SaveCodec.FromJson(SaveCodec.ToJson(refProbe)) == null,
            "self-referential WaitChild must be rejected");
        refProbe.Instances[0] = new SavedInstance { Id = 1, EventId = 1, Kind = "ce", WaitKind = (int)WaitStateKind.Child, WaitChild = 0 };
        Check(SaveCodec.FromJson(SaveCodec.ToJson(refProbe)) == null,
            "zero WaitChild must be rejected");
        refProbe.Instances.Clear();
        refProbe.Instances.Add(new SavedInstance { Id = 1, EventId = 1, Kind = "ce", WaitKind = (int)WaitStateKind.Child, WaitChild = 77 });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(refProbe)) != null,
            "missing WaitChild must load so GameSession.ClearMissingChildWaits can release legacy callers");
        Check(SaveCodec.FromJson("{\"schema\":\"" + "\uD800" + "\"}") == null,
            "a lone UTF-16 surrogate must fail validation instead of throwing");
        Check(!GameSession.ValidateSaveJson("{\"schema\":\"lwsmf.save\",\"schema_version\":1,\"map_file\":\"" + "\uD800" + "\"}", out string surrogateErr)
              && surrogateErr.Length > 0,
            "ValidateSaveJson must reject lone UTF-16 surrogates without throwing");
        Check(!GameSession.ValidateSaveJson(new string('\uD800', SaveCodec.MaxSaveBytes), out string bigSurrogateErr)
              && bigSurrogateErr.Length > 0,
            "ValidateSaveJson must reject oversized lone UTF-16 surrogates without throwing");
        Check(!GameSession.ValidateSaveJson(new string(' ', SaveCodec.MaxSaveBytes) + "{}", out string oversizeErr)
              && oversizeErr.Length > 0,
            "ValidateSaveJson must reject payloads above MaxSaveBytes before parsing");
        var strVars = new Variables();
        strVars.SetStr(1, null!);
        strVars.SetSysStr(1, null!);
        Check(strVars.GetStr(1) == "" && strVars.GetSysStr(1) == "", "SetStr/SetSysStr must coerce null to empty");
        var selfBank = new SelfVars();
        selfBank.SetStr(605, null!);
        Check(selfBank.GetStr(605) == "", "SelfVars.SetStr must coerce null to empty");

        var cycleProbe = new SaveState { MapId = 1, MapFile = "Map001.mps" };
        cycleProbe.Instances.Add(new SavedInstance { Id = 1, ParentId = 2, EventId = 1, Kind = "ce" });
        cycleProbe.Instances.Add(new SavedInstance { Id = 2, ParentId = 1, EventId = 1, Kind = "ce" });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(cycleProbe)) == null,
            "2-node parent cycle must be rejected");

        var chainProbe = new SaveState { MapId = 1, MapFile = "Map001.mps" };
        for (int i = 1; i <= 2000; i++)
        {
            chainProbe.Instances.Add(new SavedInstance { Id = i, ParentId = i == 1 ? null : i - 1, EventId = 1, Kind = "ce" });
        }
        Check(SaveCodec.FromJson(SaveCodec.ToJson(chainProbe)) != null,
            "deep 2000-node acyclic instance chain must validate cleanly");

        byte[] oversized = new byte[SaveCodec.MaxSaveBytes + 1];
        Check(SaveCodec.FromBytes(oversized) == null, "FromBytes must reject payloads above MaxSaveBytes");
        Check(SaveCodec.FromBytes(new byte[] { 0xFF, 0xFE }) == null, "FromBytes must reject invalid UTF-8");
        Check(SaveCodec.FromBytes(Array.Empty<byte>()) == null, "FromBytes must reject empty byte arrays");

        // Slot save + System.json sync + CE131 cself helper checks.
        vars.Set(531, 42);
        string slot6Path = Path.Combine(saveDir, "save_06.json");
        string systemJsonPath = Path.Combine(saveDir, "System.json");
        if (File.Exists(slot6Path)) File.Delete(slot6Path);
        if (File.Exists(systemJsonPath)) File.Delete(systemJsonPath);
        Check(session.SlotSavePath(6) == slot6Path, "SlotSavePath(6) must resolve to save_06.json");
        Check(!session.SlotExists(6) && !session.SlotExists(7), "slots 6 and 7 must start empty");
        Check(session.SaveGameToSlot(6), "SaveGameToSlot(6) must succeed on the map");
        Check(File.Exists(slot6Path) && session.SlotExists(6) && !session.SlotExists(7),
            "SaveGameToSlot(6) must create save_06.json without touching slot 7");
        SaveState? syncedSystem = SaveCodec.Read(systemJsonPath);
        Check(syncedSystem != null && syncedSystem.Vars.Count > 626
              && syncedSystem.Vars[0] == 6 && syncedSystem.Vars[546] == 6 && syncedSystem.Vars[626] == 42,
            "SaveGameToSlot(6) must sync System.json vars 0, 546 and 626");

        Instance? ce131 = vm2.Vm.CreateInstance(131);
        Check(ce131 != null, "CE131 must exist in programs.json");
        if (ce131 != null)
        {
            ce131.Self.Set(Magic.SelfArgBase + 0, 1);
            ce131.Self.Set(Magic.SelfArgBase + 27, 4);
            Check(vm2.GetCommonEventSelf(131, 0) == 1 && vm2.GetCommonEventSelf(131, -1) == -1,
                "GetCommonEventSelf must read cself[argIndex] and return -1 for negative indices");
            session2.RefreshSaveUiForSlot(6);
            Check(vm2.GetCommonEventSelf(131, 10) == 1 && vm2.GetCommonEventSelf(131, 11) == 1
                  && vm2.GetCommonEventSelf(131, 12) == 6,
                "RefreshSaveUiForSlot(6) must sync CE131 row/page/slot cself args");
            Check(vm2.Vm.Instances.Any(i => i.EventId == 94),
                "RefreshSaveUiForSlot must start CE94 to repaint the save UI");
            foreach (Instance ce94 in vm2.Vm.Instances.Where(i => i.EventId == 94).ToList())
                vm2.Vm.StopInstance(ce94.Id);
            Check(session2.SaveGameToSlot(6, false), "SaveGameToSlot(6, false) must succeed on the map");
            Check(!vm2.Vm.Instances.Any(i => i.EventId == 94),
                "SaveGameToSlot(6, false) must not start CE94 when refreshUi is false");
            Check(session2.SaveGameToSlot(6, true), "SaveGameToSlot(6, true) must succeed on the map");
            Check(vm2.Vm.Instances.Any(i => i.EventId == 94),
                "SaveGameToSlot(6, true) must start CE94 when refreshUi is true");
            foreach (Instance ce94 in vm2.Vm.Instances.Where(i => i.EventId == 94).ToList())
                vm2.Vm.StopInstance(ce94.Id);
            vm2.Vm.StopInstance(ce131.Id);
        }

        string ioTempDir = Path.Combine(Path.GetTempPath(), "lwsmf-jsonio-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(ioTempDir);
        try
        {
            string jsonFile = Path.Combine(ioTempDir, "artifact.json");
            string brFile = jsonFile + ".br";
            File.WriteAllText(jsonFile, "{}");
            File.WriteAllBytes(brFile, new byte[] { 0x06 });
            DateTime baseUtc = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

            File.SetLastWriteTimeUtc(brFile, baseUtc);
            File.SetLastWriteTimeUtc(jsonFile, baseUtc.AddSeconds(10));
            Check(JsonArtifactIo.ResolvePath(jsonFile) == Path.GetFullPath(jsonFile),
                "JsonArtifactIo.ResolvePath must prefer newer plaintext .json over stale .json.br");

            File.SetLastWriteTimeUtc(jsonFile, baseUtc);
            File.SetLastWriteTimeUtc(brFile, baseUtc);
            Check(JsonArtifactIo.ResolvePath(jsonFile) == Path.GetFullPath(brFile),
                "JsonArtifactIo.ResolvePath must prefer .json.br when timestamps are equal");

            File.SetLastWriteTimeUtc(brFile, baseUtc.AddSeconds(10));
            Check(JsonArtifactIo.ResolvePath(jsonFile) == Path.GetFullPath(brFile),
                "JsonArtifactIo.ResolvePath must prefer newer .json.br over older plaintext .json");
        }
        finally
        {
            try { Directory.Delete(ioTempDir, true); }
            catch (IOException) { }
        }

        // Opcode 220 autosave (CE435, slot 1) succeeds on map and reports [AutoSave] status,
        // while refusing during "title" and "failed" phases.
        if (File.Exists(savePath)) File.Delete(savePath);
        session.HandleSaveLoad(new SaveOp { Opcode = 220, Mode = 0, File = new SaveTarget(1), Owner = 435 });
        Check(File.Exists(savePath) && session.SlotExists(1),
            "opcode 220 autosave (Owner=435) must write slot 1 on the map");
        Check(view.Status == "[AutoSave] slot=1 ok",
            $"opcode 220 autosave must report '[AutoSave] slot=1 ok' (got '{view.Status}')");

        string titleSaveDir = Path.Combine(saveDir, "title_autosave");
        Directory.CreateDirectory(titleSaveDir);
        string titleSavePath = Path.Combine(titleSaveDir, "save_01.json");
        SessionHarness harnessTitle = new(this, dataPath, titleSavePath);
        harnessTitle.Session.HandleSaveLoad(new SaveOp { Opcode = 220, Mode = 0, File = new SaveTarget(1), Owner = 435 });
        Check(!File.Exists(titleSavePath) && harnessTitle.View.Status == "[AutoSave] slot=1 fail",
            $"opcode 220 autosave must refuse during title phase (got '{harnessTitle.View.Status}')");
        harnessTitle.Session.Fail("autosave-guard-probe");
        harnessTitle.Session.HandleSaveLoad(new SaveOp { Opcode = 220, Mode = 0, File = new SaveTarget(1), Owner = 435 });
        Check(!File.Exists(titleSavePath) && harnessTitle.View.Status == "[AutoSave] slot=1 fail",
            $"opcode 220 autosave must refuse during failed phase (got '{harnessTitle.View.Status}')");

        // SaveCodec hardening: PlayFrames > int.MaxValue, NUL path, DbOverlays bounds, and SavedPicture.Flags bounds.
        Check(SaveCodec.FromJson("{\"schema\":\"lwsmf.save\",\"schema_version\":2,\"play_frames\":2147483648}") == null,
            "SaveCodec must reject play_frames > int.MaxValue");
        Check(SaveCodec.FromJson("{\"schema\":\"lwsmf.save\",\"schema_version\":2,\"map_file\":\"bad\\u0000.mps\"}") == null,
            "SaveCodec must reject NUL byte in map_file");
        Check(SaveCodec.FromJson("{\"schema\":\"lwsmf.save\",\"schema_version\":2,\"db_overlays\":{\"nums\":[{\"c\":0,\"t\":0,\"r\":100001,\"k\":0,\"v\":1}]}}") == null,
            "SaveCodec must reject out-of-bounds db_overlays cell coordinates");

        var flagsProbe = new SaveState { MapId = 1, MapFile = "Map001.mps" };
        flagsProbe.Pictures.Add(new SavedPicture
        {
            Number = 1,
            Action = 0,
            File = "cg/a.png",
            Flags = new Dictionary<string, int> { ["blend"] = 1, [new string('k', 32)] = 2 }
        });
        Check(SaveCodec.FromJson(SaveCodec.ToJson(flagsProbe)) != null,
            "SaveCodec must accept valid SavedPicture.Flags within count and key length limits");
        flagsProbe.Pictures[0].Flags = new Dictionary<string, int> { [""] = 1 };
        Check(SaveCodec.FromJson(SaveCodec.ToJson(flagsProbe)) == null,
            "SaveCodec must reject empty SavedPicture.Flags key");
        flagsProbe.Pictures[0].Flags = new Dictionary<string, int> { [new string('k', 33)] = 1 };
        Check(SaveCodec.FromJson(SaveCodec.ToJson(flagsProbe)) == null,
            "SaveCodec must reject SavedPicture.Flags key longer than 32 chars");
        var tooManyFlags = new Dictionary<string, int>();
        for (int i = 0; i < 17; i++) tooManyFlags[$"f{i}"] = i;
        flagsProbe.Pictures[0].Flags = tooManyFlags;
        Check(SaveCodec.FromJson(SaveCodec.ToJson(flagsProbe)) == null,
            "SaveCodec must reject SavedPicture.Flags with more than 16 entries");

        // Opcode 221 Sys24 existence probe must reject corrupt JSON when no valid .bak exists,
        // while still returning 1 for valid saves or corrupt main + valid .bak.
        string probeSlot9Path = session.SlotSavePath(9);
        if (File.Exists(probeSlot9Path)) File.Delete(probeSlot9Path);
        if (File.Exists(probeSlot9Path + ".bak")) File.Delete(probeSlot9Path + ".bak");
        session.InvalidateSaveCache(probeSlot9Path);
        var sys24Slot9 = new SaveOp { Opcode = 221, File = new SaveTarget(9), Address = Magic.SysBase + 24 };
        Check(session.HandleSaveLoad(sys24Slot9) == 0,
            "op 221 Sys24 must return 0 for empty slot");
        File.WriteAllText(probeSlot9Path, "{ corrupted");
        Check(session.HandleSaveLoad(sys24Slot9) == 0,
            "op 221 Sys24 must return 0 when main slot is corrupt and .bak is missing");
        File.WriteAllText(probeSlot9Path + ".bak", "{ also corrupted");
        Check(session.HandleSaveLoad(sys24Slot9) == 0,
            "op 221 Sys24 must return 0 when both main slot and .bak are corrupt");
        SaveCodec.Write(probeSlot9Path, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps" });
        SaveCodec.Write(probeSlot9Path, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps" });
        session.InvalidateSaveCache(probeSlot9Path);
        Check(session.HandleSaveLoad(sys24Slot9) == 1,
            "op 221 Sys24 must return 1 for a valid slot");
        File.WriteAllText(probeSlot9Path, "{ corrupted");
        Check(session.HandleSaveLoad(sys24Slot9) == 1,
            "op 221 Sys24 must return 1 when main slot is corrupt but .bak is valid");
        File.Delete(probeSlot9Path);
        Check(session.HandleSaveLoad(sys24Slot9) == 1,
            "op 221 Sys24 must return 1 when main slot is missing but .bak is valid");
        File.Delete(probeSlot9Path + ".bak");
        session.InvalidateSaveCache(probeSlot9Path);

        // StartNewGameNow must merge System.json vars 503/626 when system2.json is absent,
        // and skip disk sync entirely when ScriptedInput is true.
        string ngSyncDir = Path.Combine(saveDir, "ng_sync");
        Directory.CreateDirectory(ngSyncDir);
        string ngSlotPath = Path.Combine(ngSyncDir, "save_01.json");
        var ngSysState = new SaveState { Vars = new List<int>(new int[700]) };
        ngSysState.Vars[503] = 9;
        ngSysState.Vars[626] = 14;
        SaveCodec.Write(Path.Combine(ngSyncDir, "System.json"), ngSysState);
        var ngHarness = new SessionHarness(this, dataPath, ngSlotPath);
        ngHarness.Session.StartTitle();
        ngHarness.Vm.Vm.Vars.Set(503, 0);
        ngHarness.Vm.Vm.Vars.Set(626, 0);
        ngHarness.Session.ScriptedInput = true;
        ngHarness.Session.QueueTeleport(0, 3, 0, 0, 0);
        ngHarness.Session.AdvanceFrame();
        Check(ngHarness.Vm.Vm.Vars.Get(503) == 0 && ngHarness.Vm.Vm.Vars.Get(626) == 0,
            $"StartNewGameNow must skip System.json disk sync when ScriptedInput is true (got 503={ngHarness.Vm.Vm.Vars.Get(503)} 626={ngHarness.Vm.Vm.Vars.Get(626)})");
        ngHarness.Session.StartTitle();
        ngHarness.Vm.Vm.Vars.Set(503, 0);
        ngHarness.Vm.Vm.Vars.Set(626, 0);
        ngHarness.Session.SetLiveInputMode(scripted: false);
        ngHarness.Session.QueueTeleport(0, 3, 0, 0, 0);
        ngHarness.Session.AdvanceFrame();
        Check(ngHarness.Vm.Vm.Vars.Get(503) == 9 && ngHarness.Vm.Vm.Vars.Get(626) == 14,
            $"StartNewGameNow must merge vars 503 and 626 from System.json when system2.json is absent (got 503={ngHarness.Vm.Vm.Vars.Get(503)} 626={ngHarness.Vm.Vm.Vars.Get(626)})");

        using (var iconGuard = new WindowIcons())
        {
            Check(!iconGuard.Apply(0, Array.Empty<byte>(), Array.Empty<byte>()),
                "WindowIcons.Apply must reject zero window handle and empty ICO payloads");
            Check(!iconGuard.Refresh(0),
                "WindowIcons.Refresh must reject a zero window handle before icons are applied");
            iconGuard.Release();
        }

        // Retail toilet-DLC leaked #-6 eye overlay must be stripped on bedroom saves (no #-8 body),
        // while preserved when paired with #-8 DLC_data/dlc_imouto01_01.jpg.
        var leakedEyeSave = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps" };
        leakedEyeSave.Pictures.Add(new SavedPicture { Number = -7, Action = 0, File = "cg/bg_01_home_d.jpg" });
        leakedEyeSave.Pictures.Add(new SavedPicture { Number = -6, Action = 0, File = "DLC_data/dlc_imouto01_eye.png", Anchor = 5 });
        SaveState? cleanedEye = SaveCodec.FromJson(SaveCodec.ToJson(leakedEyeSave));
        Check(cleanedEye != null && !cleanedEye.Pictures.Any(p => p.Number == -6) && cleanedEye.Pictures.Any(p => p.Number == -7),
            "SaveMigrator must strip leaked #-6 DLC_data/dlc_imouto01_eye.png when #-8 toilet CG body is absent");

        var pairedToiletPictures = new List<SavedPicture>
        {
            new() { Number = -8, Action = 0, File = "DLC_data/dlc_imouto01_01.jpg" },
            new() { Number = -6, Action = 0, File = "DLC_data/dlc_imouto01_eye.png", Anchor = 5 },
        };
        List<SavedPicture> sanitizedPaired = SaveMigrator.SanitizeRestoredPictures(pairedToiletPictures);
        Check(sanitizedPaired.Any(p => p.Number == -6) && sanitizedPaired.Any(p => p.Number == -8),
            "SaveMigrator.SanitizeRestoredPictures must preserve #-6 eye overlay when #-8 toilet body is present");

        // Retail post-load normalization: coroutine-less SampleMapA saves with v302==1 (manual save) or
        // v302==0 && v68==1 && v9==1 (AutoSave) normalize v302=2 so SampleMapA Ev3 unlocks bedroom clicks;
        // native saves carrying live Instances stay untouched.
        var retailManual = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", Vars = new List<int>(new int[310]) };
        retailManual.Vars[302] = 1;
        SaveMigrator.ApplyRetailPostLoadTriggerIfNeeded(retailManual);
        Check(retailManual.Vars[302] == 2, "coroutine-less retail manual save (v302==1) must normalize to v302=2");

        var retailAuto = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", Vars = new List<int>(new int[310]) };
        retailAuto.Vars[68] = 1;
        retailAuto.Vars[9] = 1;
        SaveMigrator.ApplyRetailPostLoadTriggerIfNeeded(retailAuto);
        Check(retailAuto.Vars[302] == 2, "coroutine-less retail AutoSave (v68==1,v9==1) must normalize to v302=2");

        var nativeWithInst = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", Vars = new List<int>(new int[310]) };
        nativeWithInst.Vars[302] = 1;
        nativeWithInst.Instances.Add(new SavedInstance { Id = 1, EventId = 15, Kind = "map", Page = 0, Pc = 18 });
        SaveMigrator.ApplyRetailPostLoadTriggerIfNeeded(nativeWithInst);
        Check(nativeWithInst.Vars[302] == 1, "native save with live Instances must not alter v302");

        // SaveAuditReport: captures schema migration, stripped transient artifacts, post-load trigger,
        // encoding warnings, and read-only suspicious locks without mutating any game variables.
        var auditedState = new SaveState
        {
            SchemaVersion = 1,
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            Vars = new List<int>(new int[600]),
        };
        auditedState.Vars[302] = 1;
        auditedState.Vars[545] = 3;
        auditedState.Vars[439] = 1;
        auditedState.Vars[464] = 2;
        auditedState.Vars[60] = 1;
        auditedState.Vars[127] = 4;
        auditedState.Pictures.Add(new SavedPicture { Number = 12050, Action = 0, File = "SystemFile/WindowBase.png" });
        auditedState.Pictures.Add(new SavedPicture { Number = 15001, Action = 0, File = "SystemFile/WindowBase.png" });
        auditedState.Pictures.Add(new SavedPicture { Number = -6, Action = 0, File = "DLC_data/dlc_imouto01_eye.png" });
        auditedState.Pictures.Add(new SavedPicture { Number = -7, Action = 0, File = "cg/bg_01_home_d.jpg" });
        auditedState.Audio.Add(new SavedAudio { Channel = 2, File = "SE/cancel1.mp3", Volume = 80 });
        auditedState.Audio.Add(new SavedAudio { Channel = 0, File = "BGM/title.ogg", Volume = 70, Loop = true });

        var audit = new SaveAuditReport { SourceKind = SaveAuditSource.NativeMain };
        audit.EncodingWarnings.Add("str_var[0] at 0x0010: invalid UTF-8, replacement applied");
        SaveMigrator.Normalize(auditedState, audit);
        SaveMigrator.ApplyRetailPostLoadTriggerIfNeeded(auditedState, audit);
        Check(audit.MigratedFromSchema == 1, $"audit must record schema 1 migration (got {audit.MigratedFromSchema})");
        Check(audit.StrippedTransientPictures == 2, $"audit must count 2 stripped transient pics (got {audit.StrippedTransientPictures})");
        Check(audit.StrippedLeakedToiletEye, "audit must record leaked toilet eye stripping");
        Check(audit.StrippedTransientSe == 1, $"audit must count 1 stripped SE track (got {audit.StrippedTransientSe})");
        Check(audit.RetailPostLoadTriggerApplied, "audit must record retail post-load trigger application");
        Check(audit.EncodingWarnings.Count == 1, "audit must preserve encoding warnings");
        Check(audit.SuspiciousLocks.Count == 4, $"audit must detect all 4 suspicious locks (got {audit.SuspiciousLocks.Count})");
        Check(auditedState.Vars[545] == 3 && auditedState.Vars[439] == 1 && auditedState.Vars[464] == 2
              && auditedState.Vars[60] == 1 && auditedState.Vars[127] == 4,
            "SaveAuditReport suspicious lock inspection must stay strictly read-only and never mutate game vars");
        string auditSummary = audit.FormatSummary();
        Check(auditSummary.Contains("source=NativeMain") && auditSummary.Contains($"schema=1->{SaveState.SchemaVersionNumber}")
              && auditSummary.Contains("stripped_pics=2") && auditSummary.Contains("stripped_eye=true")
              && auditSummary.Contains("stripped_se=1") && auditSummary.Contains("post_load_trigger=true")
              && auditSummary.Contains("encoding_warnings=1") && auditSummary.Contains("var[545]=3")
              && auditSummary.Contains("var[439]=1") && auditSummary.Contains("var[464]=2")
              && auditSummary.Contains("var[60]=1,var[127]=4"),
            $"FormatSummary missing expected fields: {auditSummary}");

        // Schema v3 backward compatibility (v2 -> v3 migration, v4 rejection) and v3 optional field bounds.
        var v2Audit = new SaveAuditReport { SourceKind = SaveAuditSource.NativeMain };
        SaveState? migratedV2 = SaveCodec.FromJson(savedJson.Replace(currentSchemaToken, "\"schema_version\": 2"), v2Audit);
        Check(migratedV2 != null && migratedV2.SchemaVersion == SaveState.SchemaVersionNumber && v2Audit.MigratedFromSchema == 2,
            "schema_version 2 must migrate cleanly to schema_version 3");
        Check(SaveCodec.FromJson(savedJson.Replace(currentSchemaToken, "\"schema_version\": 4")) == null,
            "schema_version 4 (above current) must be rejected");

        var v3Probe = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            Part1BitmapWords = [0u, 15u, 768u],
            Part2TrailerBase64 = Convert.ToBase64String(new byte[276]),
            SourceFormat = SaveFormatIds.DlsiteWolf,
            SourceVersion = 0x008E,
            OpaquePayloadBase64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"@c\":1}")),
            LossManifest = new SaveLossManifest
            {
                Categories = ["map_position", "rng"],
                Details = ["safe bedroom landing"]
            }
        };
        SaveState? v3Roundtrip = SaveCodec.FromJson(SaveCodec.ToJson(v3Probe));
        Check(v3Roundtrip != null
              && v3Roundtrip.SchemaVersion == 3
              && v3Roundtrip.Part1BitmapWords is { Length: 3 } && v3Roundtrip.Part1BitmapWords[2] == 768u
              && v3Roundtrip.Part2TrailerBase64 == v3Probe.Part2TrailerBase64
              && v3Roundtrip.SourceFormat == SaveFormatIds.DlsiteWolf
              && v3Roundtrip.SourceVersion == 0x008E
              && v3Roundtrip.OpaquePayloadBase64 == v3Probe.OpaquePayloadBase64
              && v3Roundtrip.LossManifest is { Categories.Count: 2, Details.Count: 1 },
            "schema v3 optional fields must round-trip cleanly");

        v3Probe.Part1BitmapWords = new uint[SaveCodec.MaxPart1BitmapWords + 1];
        Check(SaveCodec.FromJson(SaveCodec.ToJson(v3Probe)) == null,
            "Part1BitmapWords exceeding MaxPart1BitmapWords must be rejected");
        v3Probe.Part1BitmapWords = null;
        v3Probe.Part2TrailerBase64 = Convert.ToBase64String(new byte[SaveCodec.MaxPart2TrailerBytes + 1]);
        Check(SaveCodec.FromJson(SaveCodec.ToJson(v3Probe)) == null,
            "Part2TrailerBase64 exceeding MaxPart2TrailerBytes must be rejected");
        v3Probe.Part2TrailerBase64 = "!!!not-base64!!!";
        Check(SaveCodec.FromJson(SaveCodec.ToJson(v3Probe)) == null,
            "invalid Base64 in Part2TrailerBase64 must be rejected");
        v3Probe.Part2TrailerBase64 = null;
        v3Probe.OpaquePayloadBase64 = "!!!not-base64!!!";
        Check(SaveCodec.FromJson(SaveCodec.ToJson(v3Probe)) == null,
            "invalid Base64 in OpaquePayloadBase64 must be rejected");
        v3Probe.OpaquePayloadBase64 = null;
        v3Probe.SourceFormat = new string('x', SaveCodec.MaxSourceFormatLength + 1);
        Check(SaveCodec.FromJson(SaveCodec.ToJson(v3Probe)) == null,
            "oversized SourceFormat must be rejected");

        // Night-raid lock requires both var[60]!=0 and var[127]!=0; var[60]!=0 alone must not flag.
        var nightOnly = new List<int>(new int[600]);
        nightOnly[60] = 1;
        var nightAudit = new SaveAuditReport();
        SaveMigrator.InspectSuspiciousLocks(nightOnly, nightAudit);
        Check(nightAudit.SuspiciousLocks.Count == 0 && nightOnly[60] == 1,
            "var[60]!=0 without var[127]!=0 must not flag night_raid_lock");

        // End-to-end GameSession.LoadGameFrom updates LastSaveAudit for both NativeMain and NativeBackupFallback.
        var sessionAuditSave = session.BuildSaveState();
        Check(sessionAuditSave != null, "save state must build for session SaveAudit probe");
        if (sessionAuditSave != null)
        {
            while (sessionAuditSave.Vars.Count <= 545) sessionAuditSave.Vars.Add(0);
            sessionAuditSave.Vars[545] = 9;
            sessionAuditSave.Pictures.Add(new SavedPicture { Number = 12010, Action = 0, File = "SystemFile/WindowBase.png" });
            sessionAuditSave.Audio.Add(new SavedAudio { Channel = 2, File = "SE/click.mp3", Volume = 80 });
            string auditSlotPath = Path.Combine(saveDir, "save_audit.json");
            SaveCodec.Write(auditSlotPath, sessionAuditSave);
            Check(session.LoadGameFrom(auditSlotPath), "LoadGameFrom must succeed on audit slot");
            Check(session.LastSaveAudit != null
                  && session.LastSaveAudit.SourceKind == SaveAuditSource.NativeMain
                  && session.LastSaveAudit.StrippedTransientPictures == 1
                  && session.LastSaveAudit.StrippedTransientSe == 1
                  && session.LastSaveAudit.SuspiciousLocks.Any(l => l.Contains("var[545]=9")),
                $"LoadGameFrom must populate LastSaveAudit (got {session.LastSaveAudit?.FormatSummary() ?? "null"})");
            Check(vm.Vm.Vars.Get(545) == 9, "LoadGameFrom must not mutate var[545] during lock inspection");

            // Corrupt main with valid .bak -> LastSaveAudit reports NativeBackupFallback.
            SaveCodec.Write(auditSlotPath, sessionAuditSave);
            File.WriteAllText(auditSlotPath, "{ broken");
            Check(session.LoadGameFrom(auditSlotPath), "LoadGameFrom must recover audit slot from .bak");
            Check(session.LastSaveAudit != null
                  && session.LastSaveAudit.SourceKind == SaveAuditSource.NativeBackupFallback,
                $"backup fallback must report NativeBackupFallback (got {session.LastSaveAudit?.SourceKind})");
        }

        // MapRuntime must not abort an in-flight autorun/child-waiting page (such as battle Ev8 p1 calling CE242)
        // when its own pc=0 clears self[9]=0 and makes lower-priority p0 eligible (want == 0, not null).
        var battleVm = new EventVm();
        var childCe = Program.FromSlots(901, "child-ce", new List<Slot>
        {
            Slot.Command(180, [2]),
            Slot.Command(121, [Magic.VarBase + 77, 123, 0, 0x0C]),
        });
        battleVm.RegisterProgram(childCe);
        var page0Prog = Program.FromSlots(8, "p0", new List<Slot> { Slot.Command(104) });
        var page1Prog = Program.FromSlots(8, "p1", new List<Slot>
        {
            Slot.Command(121, [1_100_000, 0, 0, 0x0C]),
            Slot.Command(210, [500901, 0]),
        });
        var ev8Def = new MapEventDef { Id = 8, Name = "battle-click", PageCount = 2 };
        ev8Def.Pages.Add(new MapEventPage { Page = 0, Trigger = MapTrigger.Parallel, Program = page0Prog });
        var p1Page = new MapEventPage { Page = 1, Trigger = MapTrigger.Autorun, Program = page1Prog };
        p1Page.Conditions[0] = new PageCondition { Enabled = true, Operator = 2, Variable = 1_100_000, Value = 1 };
        ev8Def.Pages.Add(p1Page);
        var battleMap = new MapDefinition { Id = 1005, File = "SampleMapA.mps", Width = 10, Height = 10 };
        battleMap.Events.Add(ev8Def);
        var battleRt = new MapRuntime(battleMap);
        battleRt.Find(8)!.SelfVars.Set(100, 1);
        battleRt.StartPending(battleVm);
        for (int f = 0; f < 6; f++)
        {
            battleVm.StepFrame();
            battleRt.StartPending(battleVm);
        }
        Check(battleVm.Vars.Get(77) == 123,
            $"in-flight autorun page calling child CE must finish even when lower-priority p0 matches (got v77={battleVm.Vars.Get(77)} active={battleRt.Find(8)?.Active} starts={battleRt.Find(8)?.Starts} insts={battleVm.Instances.Count} fault={battleVm.FaultReason})");

        // Negative schema_version rejection, IsSafeAssetPath, AtomicFileIo no-BOM, WriteVarDb null collections,
        // and MediaPakReader Slicing-by-8 CRC32 / 8-byte ulong XOR parity.
        Check(SaveCodec.FromJson("{\"schema\":\"lwsmf.save\",\"schema_version\":-1}") == null,
            "SaveCodec must reject negative schema_version rather than migrating to v2");
        Check(SaveCodec.IsSafeAssetPath("Picture/face01.png")
              && !SaveCodec.IsSafeAssetPath("bad\0.png")
              && !SaveCodec.IsSafeAssetPath("../evil.png")
              && !SaveCodec.IsSafeAssetPath("/abs/evil.png")
              && !SaveCodec.IsSafeAssetPath("C:/evil.png"),
            "SaveCodec.IsSafeAssetPath must enforce relative path invariants");

        Check(!SaveCodec.TryDecodeBase64Bounded(new string('A', 200), 16, out _),
            "SaveCodec.TryDecodeBase64Bounded must reject inputs exceeding maxEncodedEstimate even below MaxSaveBytes");
        Check(SaveCodec.TryDecodeBase64Bounded("AQID", 3, out byte[] boundedOk)
              && boundedOk.Length == 3 && boundedOk[0] == 1 && boundedOk[1] == 2 && boundedOk[2] == 3,
            "SaveCodec.TryDecodeBase64Bounded must decode valid bounded Base64");
        Check(!SaveCodec.TryDecodeBase64Bounded("AQIDBA==", 3, out _),
            "SaveCodec.TryDecodeBase64Bounded must reject decoded payload exceeding maxDecodedBytes");

        string bomCheckPath = Path.Combine(saveDir, "atomic_nobom.json");
        SaveCodec.Write(bomCheckPath, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps" });
        byte[] writtenBytes = File.ReadAllBytes(bomCheckPath);
        Check(writtenBytes.Length > 0 && !(writtenBytes.Length >= 3 && writtenBytes[0] == 0xEF && writtenBytes[1] == 0xBB && writtenBytes[2] == 0xBF),
            "AtomicFileIo/SaveCodec must write UTF-8 without BOM");

        var nullOverlayColsState = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            DbOverlays = new SavedDbOverlays { Nums = null!, Texts = null!, RowCounts = null! }
        };
        byte[] exportedNullOverlay = LegacySaveExporter.ExportSaveState(nullOverlayColsState);
        Check(exportedNullOverlay.Length > 0,
            "LegacySaveExporter.WriteVarDb must tolerate null DbOverlays collections");

        static uint ReferenceCrc32(ReadOnlySpan<byte> span)
        {
            uint crc = 0xFFFF_FFFFu;
            foreach (byte b in span)
            {
                crc ^= b;
                for (int bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB8_8320u : (crc >> 1);
                }
            }
            return crc ^ 0xFFFF_FFFFu;
        }
        var rng = new Random(12345);
        foreach (int len in new[] { 0, 1, 7, 8, 9, 15, 63, 64, 65, 137 })
        {
            byte[] sampleBytes = new byte[len];
            rng.NextBytes(sampleBytes);
            Check(MediaPakReader.Crc32(sampleBytes) == ReferenceCrc32(sampleBytes),
                $"MediaPakReader Slicing-by-8 Crc32 mismatch at length {len}");

            byte[] a = (byte[])sampleBytes.Clone();
            byte[] b = (byte[])sampleBytes.Clone();
            MediaPakReader.XorBytes(a, 13);
            MediaPakReader.XorBytes(a, 13);
            Check(a.AsSpan().SequenceEqual(b),
                $"MediaPakReader 8-byte XorBytes involution mismatch at length {len}");
        }

        var iosPicker = new IosFilePickerBridge();
        if (!OperatingSystem.IsIOS())
        {
            Check(!iosPicker.IsAvailable(), "IosFilePickerBridge.IsAvailable() must be false on non-iOS hosts");
            Check(!iosPicker.PickImportFile(), "IosFilePickerBridge.PickImportFile() must return false on non-iOS hosts");
            Check(!iosPicker.ExportFile(savePath, "save.zip"), "IosFilePickerBridge.ExportFile() must return false on non-iOS hosts");
            Check(iosPicker.PollResult().Count == 0, "IosFilePickerBridge.PollResult() must return an empty dictionary on non-iOS hosts");
        }

        using (var pakAudioReader = new MediaPakReader())
        {
            Check(pakAudioReader.Open("res://tests/fixtures/media_pack_tiny.pak"),
                "MediaPakReader must open tiny fixture pack for audio/size checks");
            if (pakAudioReader.IsOpen)
            {
                Check(pakAudioReader.GetEntrySize("SE/test.wav") > 0,
                    "MediaPakReader.GetEntrySize must return positive byte length for SE/test.wav");
                Check(pakAudioReader.GetEntrySize("no/such.wav") == 0,
                    "MediaPakReader.GetEntrySize must return 0 for absent entry");
                using AudioStream? wavStream = pakAudioReader.ReadAudioStream("SE/test.wav");
                Check(wavStream is AudioStreamWav,
                    $"MediaPakReader.ReadAudioStream must decode SE/test.wav to AudioStreamWav (got {wavStream?.GetType().Name ?? "null"} err={pakAudioReader.LastError})");
                Check(pakAudioReader.ReadAudioStream("no/such.wav") == null,
                    "MediaPakReader.ReadAudioStream must return null for absent entry");
            }
        }

        var trimProbe = new GameSessionController();
        trimProbe.TrimManagedMemory(false);
        trimProbe.TrimManagedMemory(true);
        trimProbe.Free();
        Check(true, "GameSessionController.TrimManagedMemory(false/true) completed cleanly");

        // Domain isolation, RefreshSaveUiForSlot, SelfVars/CommonSelf op221/222, Base64 folding, and cache key normalization checks.
        // 1. Live Map Event #14 must be persisted (not mistaken for CE14) and load back cleanly.
        if (session.LoadGame())
        {
            var mapProg14 = Program.FromSlots(14, "map-ev-14", new List<Slot> { Slot.Command(180, [10]) });
            mapProg14.SelfBase = Program.MapSelfBase;
            var mapEv14 = vm.Vm.CreateInstance(mapProg14)!;
            var existingMap14 = session.MapRuntime?.Find(14);
            bool addedTempMap14 = existingMap14 == null;
            int? prevMap14Inst = existingMap14?.InstanceId;
            int? prevMap14Active = existingMap14?.Active;
            var mapState14 = existingMap14 ?? new MapEventState { Def = new MapEventDef { Id = 14, Name = "ev14" } };
            mapState14.Active = 0;
            mapState14.InstanceId = mapEv14.Id;
            if (addedTempMap14) session.MapRuntime?.Events.Add(mapState14);

            var map14Save = session.BuildSaveState();
            Check(map14Save != null
                  && map14Save.Instances.Any(i => i.Id == mapEv14.Id && i.Kind == "map")
                  && map14Save.MapEvents.Any(e => e.Id == 14 && e.InstanceId == mapEv14.Id),
                "BuildSaveState must retain live Map Event #14 and its InstanceId");
            if (map14Save != null)
            {
                Check(SaveCodec.FromJson(SaveCodec.ToJson(map14Save)) != null,
                    "SaveState with live Map Event #14 must pass SaveCodec validation");
            }

            if (addedTempMap14) session.MapRuntime?.Events.Remove(mapState14);
            else
            {
                mapState14.Active = prevMap14Active;
                mapState14.InstanceId = prevMap14Inst;
            }
            vm.Vm.StopInstance(mapEv14.Id);

            // 2. RefreshSaveUiForSlot stops CE94 + descendants safely and skips map event 94.
            var ce131Prog = vm.Vm.GetProgram(131);
            var ce94Prog = vm.Vm.GetProgram(94);
            if (ce131Prog != null && ce94Prog != null)
            {
                var ce131Inst = vm.Vm.CreateInstance(131)!;
                var ce94a = vm.Vm.CreateInstance(94)!;
                var ce94b = vm.Vm.CreateInstance(94)!;
                var ce94Child = vm.Vm.CreateInstance(94, parentId: ce94a.Id)!;
                var map94Prog = Program.FromSlots(94, "map-ev-94", new List<Slot> { Slot.Command(180, [10]) });
                map94Prog.SelfBase = Program.MapSelfBase;
                var map94Inst = vm.Vm.CreateInstance(map94Prog)!;
                session.RefreshSaveUiForSlot(2);
                Check(vm.Vm.FindInstance(map94Inst.Id) != null
                      && vm.Vm.FindInstance(ce94a.Id) == null
                      && vm.Vm.FindInstance(ce94Child.Id) == null
                      && vm.Vm.FindInstance(ce94b.Id) == null
                      && vm.Vm.HasCommonEvent(94),
                    "RefreshSaveUiForSlot must stop old CE94+children, restart CE94, and preserve map event 94");
                vm.Vm.StopInstance(ce131Inst.Id);
                vm.Vm.StopCommonEvents(94);
                vm.Vm.StopInstance(map94Inst.Id);
            }
        }

        // 3. SaveSlotStore strict separation of CommonSelf vs SelfVars on op221/op222.
        string selfSepPath = session.SlotSavePath(98);
        var selfSepState = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            SelfVars = [new EventSelfVars { Id = 1, NumMap = new Dictionary<int, int> { [100] = 111 } }],
            CommonSelf = [new EventSelfVars { Id = 1, NumMap = new Dictionary<int, int> { [600] = 222 } }]
        };
        SaveCodec.Write(selfSepPath, selfSepState);
        int addrMap100 = Magic.SelfBase + 1 * Magic.SelfGroupStride;
        int addrCe600 = Magic.SelfBase + 6 * Magic.SelfGroupStride;
        Check(session.HandleSaveLoad(new SaveOp { Opcode = 221, File = new SaveTarget(98), Owner = 1, OwnerIsCommon = false, Address = addrMap100 }) == 111
              && session.HandleSaveLoad(new SaveOp { Opcode = 221, File = new SaveTarget(98), Owner = 1, OwnerIsCommon = true, Address = addrCe600 }) == 222
              && session.HandleSaveLoad(new SaveOp { Opcode = 221, File = new SaveTarget(98), Owner = 1, OwnerIsCommon = true, Address = addrMap100 }) == 0,
            "op221 must isolate CommonSelf from SelfVars for matching owner ID");
        session.HandleSaveLoad(new SaveOp { Opcode = 222, File = new SaveTarget(98), Owner = 2, OwnerIsCommon = true, Address = addrCe600, Value = 333 });
        var afterWriteSep = SaveCodec.Read(selfSepPath);
        Check(afterWriteSep != null
              && afterWriteSep.CommonSelf.Any(b => b.Id == 2)
              && !afterWriteSep.SelfVars.Any(b => b.Id == 2),
            "op222 with OwnerIsCommon=true must write to CommonSelf instead of SelfVars");

        // 4. Folded multi-line Base64 within maxDecodedBytes and SaveCodec.Validate(SaveState).
        byte[] foldedPayload = new byte[128];
        new Random(77).NextBytes(foldedPayload);
        string rawB64 = Convert.ToBase64String(foldedPayload);
        string foldedB64 = string.Join("\r\n", Enumerable.Range(0, (rawB64.Length + 75) / 76)
            .Select(idx => rawB64.Substring(idx * 76, Math.Min(76, rawB64.Length - idx * 76))));
        Check(SaveCodec.TryDecodeBase64Bounded(foldedB64, 128, out byte[] foldedDecoded)
              && foldedDecoded.AsSpan().SequenceEqual(foldedPayload),
            "SaveCodec.TryDecodeBase64Bounded must accept folded multi-line Base64");
        Check(SaveCodec.Validate(new SaveState { MapId = 1005, MapFile = "SampleMapA.mps" })
              && !SaveCodec.Validate(new SaveState { PlayFrames = (long)int.MaxValue + 1 }),
            "SaveCodec.Validate(SaveState) must validate in-memory state directly");

        // 5. SaveSlotStore cache key normalization across relative/dot path variants.
        var storeNorm = new SaveSlotStore(vm, view, Path.Combine(saveDir, ".", "save_01.json"));
        string nonCanonicalSlot98 = Path.Combine(saveDir, ".", "save_98.json");
        Check(storeNorm.ReadCachedSave(nonCanonicalSlot98).Exists,
            "ReadCachedSave must resolve non-canonical path");
        storeNorm.InvalidateSaveCache(Path.GetFullPath(selfSepPath));
        storeNorm.InvalidateSaveCache(Path.Combine(saveDir, ".", "save_01.json"));
        Check(storeNorm.HasSave == SaveCodec.Exists(savePath),
            "InvalidateSaveCache must normalize cache keys against _savePath");

        // 6. SaveBatchTransaction stages rollback backups before commit and preserves .txbak when rollback fails.
        string txStageDir = Path.Combine(saveDir, "tx_stage_atomic");
        Directory.CreateDirectory(txStageDir);
        string txFileA = Path.Combine(txStageDir, "save_01.json");
        string txFileB = Path.Combine(txStageDir, "System.json");
        SaveCodec.Write(txFileA, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", LeaderX = 21 });
        var txAtomic = new SaveBatchTransaction();
        txAtomic.StageSave(txFileA, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", LeaderX = 42 });
        txAtomic.StageSave(txFileB, new SaveState { MapId = 0, MapFile = "", PlayFrames = 123 });
        bool sawLiveTargetAndBackupBeforeCommit = false;
        txAtomic.Commit(
            null,
            target =>
            {
                if (string.Equals(target, Path.GetFullPath(txFileA), StringComparison.OrdinalIgnoreCase))
                {
                    string[] baks = Directory.GetFiles(txStageDir, "*.txbak.*");
                    SaveState? liveBefore = SaveCodec.Read(txFileA);
                    SaveState? bakContent = baks.Length == 1 ? SaveCodec.FromJson(File.ReadAllText(baks[0])) : null;
                    sawLiveTargetAndBackupBeforeCommit = File.Exists(txFileA)
                        && liveBefore?.LeaderX == 21
                        && bakContent?.LeaderX == 21;
                }
            });
        Check(sawLiveTargetAndBackupBeforeCommit,
            "SaveBatchTransaction must flush .txbak during staging while keeping target intact until atomic replace");
        Check(SaveCodec.Read(txFileA)?.LeaderX == 42 && File.Exists(txFileB)
              && Directory.GetFiles(txStageDir, "*.stage.*").Length == 0
              && Directory.GetFiles(txStageDir, "*.txbak.*").Length == 0,
            "SaveBatchTransaction must commit atomically and clean up stage/backup files on success");

        string txRollbackFailDir = Path.Combine(saveDir, "tx_rollback_fail");
        Directory.CreateDirectory(txRollbackFailDir);
        string rbFileA = Path.Combine(txRollbackFailDir, "save_01.json");
        string rbFileB = Path.Combine(txRollbackFailDir, "System.json");
        SaveCodec.Write(rbFileA, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", LeaderX = 33 });
        var txRollbackFail = new SaveBatchTransaction();
        txRollbackFail.StageSave(rbFileA, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", LeaderX = 88 });
        txRollbackFail.StageSave(rbFileB, new SaveState { MapId = 0, MapFile = "", PlayFrames = 456 });
        bool rbThrew = false;
        try
        {
            txRollbackFail.Commit(
                null,
                target =>
                {
                    if (string.Equals(target, Path.GetFullPath(rbFileB), StringComparison.OrdinalIgnoreCase))
                    {
                        // Replace committed target file with a directory so restoring .txbak fails cross-platform.
                        File.Delete(rbFileA);
                        Directory.CreateDirectory(rbFileA);
                        throw new IOException("simulated commit failure after save_01.json committed");
                    }
                });
        }
        catch (IOException)
        {
            rbThrew = true;
        }
        string[] preservedTxbaks = Directory.GetFiles(txRollbackFailDir, "*.txbak.*");
        Check(rbThrew
              && Directory.GetFiles(txRollbackFailDir, "*.stage.*").Length == 0
              && preservedTxbaks.Length == 1
              && SaveCodec.FromJson(File.ReadAllText(preservedTxbaks[0]))?.LeaderX == 33,
            "SaveBatchTransaction must keep .txbak intact with original save data when rollback restore fails");

        // 7. SaveSlotStore / SaveCodec / SaveBatchTransaction reject lone UTF-16 surrogates and > MaxSaveBytes before overwriting.
        string guardPath = Path.Combine(saveDir, "save_97.json");
        SaveCodec.Write(guardPath, new SaveState { MapId = 1005, MapFile = "SampleMapA.mps", LeaderX = 55 });

        var loneSurrogateState = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            StrVars = ["valid", "broken\uD800tail"]
        };
        Check(!SaveSlotStore.ValidateSaveState(loneSurrogateState, out _, out string surrogateStateErr)
              && surrogateStateErr.Length > 0,
            "ValidateSaveState must reject lone UTF-16 surrogates");
        Check(!storeNorm.WriteSlot(guardPath, 97, loneSurrogateState)
              && SaveCodec.Read(guardPath)?.LeaderX == 55,
            "WriteSlot must reject lone UTF-16 surrogates without overwriting existing slot");
        bool codecSurrogateThrew = false;
        try { SaveCodec.Write(guardPath, loneSurrogateState); }
        catch (IOException) { codecSurrogateThrew = true; }
        bool txSurrogateThrew = false;
        try { new SaveBatchTransaction().StageSave(guardPath, loneSurrogateState); }
        catch (IOException) { txSurrogateThrew = true; }
        Check(codecSurrogateThrew && txSurrogateThrew && SaveCodec.Read(guardPath)?.LeaderX == 55,
            "SaveCodec.Write and SaveBatchTransaction.StageSave must reject lone surrogates before overwriting");

        var validPairState = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            StrVars = ["ok-\uD83D\uDE00"]
        };
        Check(SaveSlotStore.ValidateSaveState(validPairState, out byte[] validPairBytes, out string pairErr)
              && validPairBytes.Length > 0 && pairErr.Length == 0,
            "ValidateSaveState must accept valid UTF-16 surrogate pairs and return serialized bytes");

        var oversizedState = new SaveState { MapId = 1005, MapFile = "SampleMapA.mps" };
        string oneMegChunk = new string('a', 1_000_000);
        for (int i = 0; i < 9; i++) oversizedState.StrVars.Add(oneMegChunk);
        Check(!SaveSlotStore.ValidateSaveState(oversizedState, out _, out string oversizedStateErr)
              && oversizedStateErr.Length > 0,
            "ValidateSaveState must reject SaveState exceeding SaveCodec.MaxSaveBytes");
        Check(!storeNorm.WriteSlot(guardPath, 97, oversizedState)
              && SaveCodec.Read(guardPath)?.LeaderX == 55,
            "WriteSlot must reject oversized SaveState without overwriting existing slot");
        bool codecOversizeThrew = false;
        try { SaveCodec.Write(guardPath, oversizedState); }
        catch (IOException) { codecOversizeThrew = true; }
        bool txOversizeThrew = false;
        try { new SaveBatchTransaction().StageSave(guardPath, oversizedState); }
        catch (IOException) { txOversizeThrew = true; }
        Check(codecOversizeThrew && txOversizeThrew && SaveCodec.Read(guardPath)?.LeaderX == 55,
            "SaveCodec.Write and SaveBatchTransaction.StageSave must reject oversized saves before overwriting");

        // 8. GameSession.HasCommonEvent and SetTitleMenuVisible preserve map-event domain isolation.
        var mapProg131 = Program.FromSlots(131, "map-ev-131", new List<Slot> { Slot.Command(180, [10]) });
        mapProg131.SelfBase = Program.MapSelfBase;
        Instance mapInst131 = vm.Vm.CreateInstance(mapProg131)!;
        Check(session.HasEvent(131) && !session.HasCommonEvent(131),
            "GameSession.HasCommonEvent(131) must ignore map event 131");
        Instance? ceInst131 = vm.Vm.CreateInstance(131);
        Check(ceInst131 != null && session.HasCommonEvent(131),
            "GameSession.HasCommonEvent(131) must report live CE131");
        if (ceInst131 != null) vm.Vm.StopInstance(ceInst131.Id);
        vm.Vm.StopInstance(mapInst131.Id);

        var mapProgTitle = Program.FromSlots(WolfIds.TitleMenu, "map-ev-43", new List<Slot> { Slot.Command(180, [10]) });
        mapProgTitle.SelfBase = Program.MapSelfBase;
        Instance mapInstTitle = vm.Vm.CreateInstance(mapProgTitle)!;
        Check(session.SetTitleMenuVisible(true) && session.HasCommonEvent(WolfIds.TitleMenu),
            "SetTitleMenuVisible(true) must start CE43");
        Check(session.SetTitleMenuVisible(false)
              && !session.HasCommonEvent(WolfIds.TitleMenu)
              && vm.Vm.FindInstance(mapInstTitle.Id) != null,
            "SetTitleMenuVisible(false) must stop CE43 via StopCommonEvents while preserving map event 43");
        vm.Vm.StopInstance(mapInstTitle.Id);

        // 9. HboxRmmvSaveAdapter.ImportSlotJson clears OpaquePayload when oversized template is omitted.
        string hboxBigSlot = "{\"system\":{\"@\":\"Game_System\",\"_framesOnSave\":60},\"variables\":{\"_data\":[null,7]},\"pad\":\""
            + new string('z', HboxRmmvSaveAdapter.MaxOpaqueTemplateBytes + 2048) + "\"}";
        SaveImportResult hboxBigRes = SaveFormatRegistry.HboxRmmv.ImportSlotJson(hboxBigSlot, new SaveImportContext());
        Check(hboxBigRes.Ok && hboxBigRes.State != null
              && hboxBigRes.State.OpaquePayloadBase64 == null
              && hboxBigRes.OpaquePayload == null,
            "ImportSlotJson must clear both OpaquePayloadBase64 and OpaquePayload when oversized template is omitted");

        // 10. LegacySaveExporter.WriteVarDb counts tTexts UTF-8 payload bytes against SaveCodec.MaxSaveBytes.
        var bigVarDbTextState = new SaveState
        {
            MapId = 1005,
            MapFile = "SampleMapA.mps",
            DbOverlays = new SavedDbOverlays()
        };
        for (int row = 0; row < 9; row++)
        {
            bigVarDbTextState.DbOverlays.Texts.Add(new SavedDbTextCell
            {
                Container = (int)DbContainer.CData,
                Type = 0,
                Row = row,
                Column = 0,
                Value = oneMegChunk
            });
        }
        bool varDbTextThrew = false;
        try { LegacySaveExporter.ExportSaveState(bigVarDbTextState); }
        catch (InvalidDataException) { varDbTextThrew = true; }
        Check(varDbTextThrew,
            "LegacySaveExporter.WriteVarDb must reject text overlays whose UTF-8 byte budget exceeds MaxSaveBytes");

        // 11. Event RNG reload policy: deterministic by default, clock-reseeded when ReseedRngOnLoad=true,
        // and rollback preserves the pre-failure RNG state.
        string rngSlotPath = Path.Combine(saveDir, "save_rng_policy.json");
        vm.Vm.Rng.RestoreState(12345u, 77777u, 55555u, 42UL);
        Check(session.SaveGameTo(rngSlotPath), "save_rng_policy slot write must succeed");

        session.SetLiveInputMode(scripted: false);
        session.ReseedRngOnLoad = false;
        vm.Vm.Rng.RestoreState(99999u, 88888u, 66666u, 9UL);
        Check(session.LoadGameFrom(rngSlotPath), "deterministic reload with ReseedRngOnLoad=false must succeed");
        Check(vm.Vm.Rng.State == 12345u && vm.Vm.Rng.EventState == 77777u
              && vm.Vm.Rng.EventSeed == 55555u && vm.Vm.Rng.Draws == 42UL,
            $"ReseedRngOnLoad=false must restore exact RNG state (got s={vm.Vm.Rng.State}, es={vm.Vm.Rng.EventState}, seed={vm.Vm.Rng.EventSeed}, d={vm.Vm.Rng.Draws})");

        session.ReseedRngOnLoad = true;
        Check(session.LoadGameFrom(rngSlotPath), "first live SL reload must succeed");
        uint liveState1 = vm.Vm.Rng.EventState;
        Check(liveState1 != 0u && liveState1 != 77777u && vm.Vm.Rng.State == 12345u,
            $"first live SL reload must reseed event RNG while preserving raw state (es={liveState1}, s={vm.Vm.Rng.State})");
        Check(session.LoadGameFrom(rngSlotPath), "second live SL reload must succeed");
        uint liveState2 = vm.Vm.Rng.EventState;
        Check(liveState2 != 0u && liveState2 != liveState1,
            $"consecutive live SL reloads must yield distinct non-zero RNG states ({liveState1} vs {liveState2})");

        // Imported save with zeroed RNG fields must not lock onto fixed seed 1.
        SaveState? importedZeroRng = SaveCodec.Read(rngSlotPath);
        Check(importedZeroRng != null, "rngSlotPath must deserialize cleanly");
        if (importedZeroRng != null)
        {
            importedZeroRng.RngEventState = 0u;
            importedZeroRng.RngEventSeed = 0u;
            string zeroRngPath = Path.Combine(saveDir, "save_zero_rng_import.json");
            SaveCodec.Write(zeroRngPath, importedZeroRng);

            // Even with ReseedRngOnLoad=false (live non-scripted session), a zero-RNG import keeps live RNG rather than resetting to seed=1.
            session.ReseedRngOnLoad = false;
            vm.Vm.Rng.SetEventSeed(919191u);
            Check(session.LoadGameFrom(zeroRngPath), "loading zero-RNG imported save with ReseedRngOnLoad=false must succeed");
            Check(vm.Vm.Rng.EventState == 919191u,
                $"zero-RNG import with ReseedRngOnLoad=false must preserve live RNG instead of resetting to 1 (got {vm.Vm.Rng.EventState})");

            session.ReseedRngOnLoad = true;
            Check(session.LoadGameFrom(zeroRngPath), "loading zero-RNG imported save with ReseedRngOnLoad=true must succeed");
            uint importedLive1 = vm.Vm.Rng.EventState;
            Check(session.LoadGameFrom(zeroRngPath), "second reload of zero-RNG imported save must succeed");
            uint importedLive2 = vm.Vm.Rng.EventState;
            Check(importedLive1 != 0u && importedLive2 != 0u && importedLive1 != importedLive2
                  && !(importedLive1 == WolfRng.EventReseed && importedLive2 == WolfRng.EventReseed),
                $"zero-RNG import under ReseedRngOnLoad=true must reseed cleanly without locking to seed=1 ({importedLive1}, {importedLive2})");

            // Failed load rollback must preserve exact RNG state instead of reseeding.
            importedZeroRng.MapId = 999999;
            importedZeroRng.MapFile = "MissingMap_RollbackCheck.mps";
            string badMapPath = Path.Combine(saveDir, "save_bad_map_rollback.json");
            SaveCodec.Write(badMapPath, importedZeroRng);
            vm.Vm.Rng.RestoreState(54321u, 33333u, 44444u, 77UL);
            Check(!session.LoadGameFrom(badMapPath), "loading a save with missing map must fail cleanly");
            Check(vm.Vm.Rng.State == 54321u && vm.Vm.Rng.EventState == 33333u
                  && vm.Vm.Rng.EventSeed == 44444u && vm.Vm.Rng.Draws == 77UL,
                $"failed load must leave prior RNG intact (got s={vm.Vm.Rng.State}, es={vm.Vm.Rng.EventState}, seed={vm.Vm.Rng.EventSeed}, d={vm.Vm.Rng.Draws})");

            // Explicit RestoreAfterFailedLoad (isRollback: true) must restore snapshot RNG exactly even when ReseedRngOnLoad=true.
            SaveState? rollbackSnap = SaveCodec.Read(rngSlotPath);
            Check(rollbackSnap != null, "rngSlotPath snapshot must deserialize for rollback test");
            if (rollbackSnap != null)
            {
                vm.Vm.Rng.RestoreState(11111u, 22222u, 33333u, 5UL);
                Check(session.RestoreAfterFailedLoad(rollbackSnap), "RestoreAfterFailedLoad must succeed");
                Check(vm.Vm.Rng.State == 12345u && vm.Vm.Rng.EventState == 77777u
                      && vm.Vm.Rng.EventSeed == 55555u && vm.Vm.Rng.Draws == 42UL,
                    $"RestoreAfterFailedLoad must restore snapshot RNG without reseeding (got s={vm.Vm.Rng.State}, es={vm.Vm.Rng.EventState}, seed={vm.Vm.Rng.EventSeed}, d={vm.Vm.Rng.Draws})");
            }
        }
        session.ReseedRngOnLoad = false;

        // 12. Silent retail .sav load must clear previously playing audio and reset RNG in deterministic mode.
        SaveState? silentRetailState = session.BuildSaveState();
        Check(silentRetailState != null, "BuildSaveState must succeed before silent retail export");
        if (silentRetailState != null)
        {
            silentRetailState.Audio.Clear();
            string silentRetailSavPath = Path.Combine(saveDir, "silent_retail.sav");
            LegacySaveExporter.WriteAtomic(
                silentRetailSavPath,
                LegacySaveExporter.ExportSaveState(silentRetailState, vm.DatabaseStore));
            view.RestoreAudio(new List<SavedAudio>
            {
                new() { Channel = (int)SoundChannel.Bgm, File = "BGM/title.ogg", Volume = 80, Tempo = 100 }
            });
            Check(view.SnapshotAudio().Count == 1, "stale BGM must be live before silent retail load");
            vm.Vm.Rng.RestoreState(55555u, 44444u, 33333u, 19UL);
            session.ScriptedInput = true;
            session.ReseedRngOnLoad = false;
            Check(session.LoadRetailSave(silentRetailSavPath), "loading silent retail .sav must succeed");
            Check(view.SnapshotAudio().Count == 0,
                $"silent retail .sav load must clear previously playing audio (got {view.SnapshotAudio().Count})");
            Check(vm.Vm.Rng.State == WolfRng.DefaultSeed
                  && vm.Vm.Rng.EventState == WolfRng.EventSeedDefault
                  && vm.Vm.Rng.EventSeed == WolfRng.EventSeedDefault
                  && vm.Vm.Rng.Draws == 0UL,
                $"deterministic retail load must reset RNG to default state (got s={vm.Vm.Rng.State}, es={vm.Vm.Rng.EventState}, seed={vm.Vm.Rng.EventSeed}, d={vm.Vm.Rng.Draws})");
        }

        // 13. Shift-JIS picture text decoding must not swallow 0x01 control escapes as trail bytes.
        byte[] strayLeadBeforeEscape = [0x82, 0x01, 0x02, 0x05, 0x00];
        string decodedStray = LegacySaveImporter.DecodePictureText(strayLeadBeforeEscape, isUtf8: false);
        Check(decodedStray.EndsWith("\\E", StringComparison.Ordinal),
            $"Shift-JIS stray lead byte must not swallow 0x01 control escape (got '{decodedStray}')");
        byte[] validSjisBeforeEscape = [0x82, 0xA0, 0x01, 0x02, 0x05, 0x00];
        string decodedValid = LegacySaveImporter.DecodePictureText(validSjisBeforeEscape, isUtf8: false);
        Check(decodedValid == "あ\\E",
            $"valid Shift-JIS char followed by \\E must decode cleanly (got '{decodedValid}')");

        // 14. Monotonic System.json sync on manual slot saves (zero/low-progress saves must not downgrade clear/NG+ vars).
        var sysHighState = new SaveState();
        SaveSlotStore.MergeMaxSaveVar(sysHighState, 626, 42);
        SaveSlotStore.MergeMaxSaveVar(sysHighState, 550, 5);
        SaveSlotStore.MergeMaxSaveVar(sysHighState, 503, 9);
        SaveSlotStore.MergeMaxSaveVar(sysHighState, 300, 12);
        for (int v = 80; v <= 87; v++) SaveSlotStore.MergeMaxSaveVar(sysHighState, v, 1);
        for (int v = 324; v <= 328; v++) SaveSlotStore.MergeMaxSaveVar(sysHighState, v, 3);
        SaveCodec.Write(systemJsonPath, sysHighState);

        vars.Set(531, 0);
        vars.Set(550, 0);
        vars.Set(503, 0);
        vars.Set(300, 0);
        for (int v = 80; v <= 87; v++) vars.Set(v, 0);
        for (int v = 324; v <= 328; v++) vars.Set(v, 0);
        Check(session.SaveGameToSlot(3, false), "low-progress manual SaveGameToSlot(3) must succeed");
        SaveState? nonDowngradedSys = SaveCodec.Read(systemJsonPath);
        Check(nonDowngradedSys != null
              && nonDowngradedSys.Vars.Count > 626
              && nonDowngradedSys.Vars[0] == 3
              && nonDowngradedSys.Vars[546] == 3
              && nonDowngradedSys.Vars[626] == 42
              && nonDowngradedSys.Vars[550] == 5
              && nonDowngradedSys.Vars[503] == 9
              && nonDowngradedSys.Vars[300] == 12
              && nonDowngradedSys.Vars[80] == 1
              && nonDowngradedSys.Vars[87] == 1
              && nonDowngradedSys.Vars[324] == 3
              && nonDowngradedSys.Vars[328] == 3,
            "SyncSystemSlotMarkers must preserve higher System.json clear/NG+ variables on low-progress saves");

        vars.Set(531, 77);
        vars.Set(550, 8);
        vars.Set(82, 4);
        Check(session.SaveGameToSlot(4, false), "higher-progress manual SaveGameToSlot(4) must succeed");
        SaveState? upgradedSys = SaveCodec.Read(systemJsonPath);
        Check(upgradedSys != null
              && upgradedSys.Vars[626] == 77
              && upgradedSys.Vars[550] == 8
              && upgradedSys.Vars[82] == 4
              && upgradedSys.Vars[503] == 9,
            "SyncSystemSlotMarkers must advance System.json variables monotonically when higher values arrive");

        // 15. Direct LoadGame recovery from a faulted VM without Rebuild(), plus IsForegroundBusy(),
        // StartTitle() auto-event reset, and mobile MediaPakReader pool cap / TrimManagedMemory cleanup.
        Check(session.SaveGame(), "pre-fault SaveGame must succeed");
        var faultProg = Program.FromSlots(9991, "fault-probe", [Slot.Command(999999, [])]);
        vm.Vm.CreateInstance(faultProg);
        try { vm.StepFrame(); }
        catch (InvalidOperationException) { }
        Check(vm.Faulted && !string.IsNullOrEmpty(vm.FaultReason),
            "unimplemented opcode must latch Faulted before direct LoadGame check");
        bool strictRecovered = session.LoadGame();
        Check(strictRecovered && !vm.Faulted && string.IsNullOrEmpty(vm.FaultReason) && session.MapData != null,
            $"LoadGame directly from a faulted VM must reset diagnostics and load cleanly (recovered={strictRecovered} faulted={vm.Faulted} reason='{vm.FaultReason}')");

        vm.StopAll();
        var parallelProg = Program.FromSlots(9992, "parallel-idle", [Slot.Command(180, [10])]);
        var parallelInst = vm.Vm.CreateInstance(parallelProg);
        if (parallelInst != null) parallelInst.IsParallel = true;
        Check(parallelInst != null && vm.IsRunning() && !vm.IsForegroundBusy(),
            "IsForegroundBusy must return false when only parallel instances are running");
        var fgProg = Program.FromSlots(9993, "fg-wait", [Slot.Command(180, [5])]);
        var fgInst = vm.Vm.CreateInstance(fgProg);
        Check(fgInst != null && vm.IsForegroundBusy(),
            "IsForegroundBusy must return true when a non-parallel foreground coroutine is active");
        if (fgInst != null) vm.Vm.StopInstance(fgInst.Id);
        Check(vm.IsRunning() && !vm.IsForegroundBusy(),
            "IsForegroundBusy must drop back to false once foreground coroutine stops while parallel remains");
        vm.StopAll();

        Check(session.StartTitle() && session.Phase == "title",
            "StartTitle must reset auto-event state and return to title cleanly");

        Check(MediaPakReader.ResolveLargePoolMaxSlots(false) == 2
              && MediaPakReader.ResolveLargePoolMaxSlots(true) == 1,
            "MediaPakReader must resolve 2 large pool slots on desktop and 1 slot on mobile");
        Check(MediaPakReader.ResolveBaseImageCacheMaxSlots(false) == 4
              && MediaPakReader.ResolveBaseImageCacheMaxBytes(false) == 8L * 1024 * 1024
              && MediaPakReader.ResolveBaseImageCacheMaxSlots(true) == 3
              && MediaPakReader.ResolveBaseImageCacheMaxBytes(true) == 8L * 1024 * 1024,
            "MediaPakReader base LRU must resolve 4 desktop and 3 mobile slots with an 8 MiB budget");
        using (var mobilePak = new MediaPakReader(isMobile: true))
        {
            Check(mobilePak.LargeBufferPoolCapacity == 1,
                $"mobile MediaPakReader pool capacity must be 1 (got {mobilePak.LargeBufferPoolCapacity})");
            mobilePak.ReturnScratchBuffer(new byte[2 * 1024 * 1024]);
            mobilePak.ReturnScratchBuffer(new byte[3 * 1024 * 1024]);
            Check(mobilePak.RetainedLargeBufferCount() == 1,
                $"mobile MediaPakReader pool must retain at most 1 large buffer (got {mobilePak.RetainedLargeBufferCount()})");
            byte[] reusedLarge = mobilePak.RentScratchBuffer(2 * 1024 * 1024);
            Check(reusedLarge.Length == 3 * 1024 * 1024 && mobilePak.RetainedLargeBufferCount() == 0,
                "mobile MediaPakReader pool must retain the larger buffer across capped returns");
            mobilePak.ReturnScratchBuffer(reusedLarge);
            const int mobileLimit = 4 * 1024 * 1024;
            byte[] atLimit = mobilePak.RentScratchBuffer(mobileLimit);
            mobilePak.ReturnScratchBuffer(atLimit);
            byte[] temporaryScratch = mobilePak.RentScratchBuffer(mobileLimit + 1);
            Check(temporaryScratch.Length >= mobileLimit + 1, "Mobile scratch must allow requests above 4 MiB");
            mobilePak.ReturnScratchBuffer(temporaryScratch);
            byte[] retained = mobilePak.RentScratchBuffer(mobileLimit);
            Check(ReferenceEquals(atLimit, retained), "Oversized scratch must not displace the 4 MiB mobile buffer");
            mobilePak.ReturnScratchBuffer(retained);
            vm.SetMediaPak(mobilePak);
            vm.TrimManagedMemory(false);
            Check(mobilePak.RetainedLargeBufferCount() == 0,
                "VmController.TrimManagedMemory must trim retained MediaPakReader large buffers");
            vm.SetMediaPak(null);
        }
        using (var desktopPak = new MediaPakReader(isMobile: false))
        {
            const int desktopLimit = 16 * 1024 * 1024;
            byte[] atLimit = desktopPak.RentScratchBuffer(desktopLimit);
            desktopPak.ReturnScratchBuffer(atLimit);
            Check(ReferenceEquals(atLimit, desktopPak.RentScratchBuffer(desktopLimit)),
                "Desktop scratch must still reuse a 16 MiB buffer");
        }

        Check(ModVfsBridge.ResolveLargePoolMaxSlots(false) == 2
              && ModVfsBridge.ResolveLargePoolMaxSlots(true) == 1,
            "ModVfsBridge must resolve 2 large pool slots on desktop and 1 slot on mobile");
        using (var mobileBridge = new ModVfsBridge(ModVfsBridge.ResolveLargePoolMaxSlots(true)))
        {
            Check(mobileBridge.LargeBufferPoolCapacity == 1,
                $"mobile ModVfsBridge pool capacity must be 1 (got {mobileBridge.LargeBufferPoolCapacity})");
            mobileBridge.ReturnScratchBuffer(new byte[2 * 1024 * 1024]);
            mobileBridge.ReturnScratchBuffer(new byte[3 * 1024 * 1024]);
            Check(mobileBridge.RetainedLargeBufferCount() == 1,
                $"mobile ModVfsBridge pool must retain at most 1 large buffer (got {mobileBridge.RetainedLargeBufferCount()})");
        }
        using (var desktopBridge = new ModVfsBridge(ModVfsBridge.ResolveLargePoolMaxSlots(false)))
        {
            Check(desktopBridge.LargeBufferPoolCapacity == 2,
                $"desktop ModVfsBridge pool capacity must be 2 (got {desktopBridge.LargeBufferPoolCapacity})");
            desktopBridge.ReturnScratchBuffer(new byte[4 * 1024 * 1024 + 1]);
            Check(desktopBridge.RetainedLargeBufferCount() == 0,
                "ModVfsBridge must discard returned buffers larger than 4 MiB without retaining");
            desktopBridge.ReturnScratchBuffer(new byte[2 * 1024 * 1024]);
            desktopBridge.ReturnScratchBuffer(new byte[3 * 1024 * 1024]);
            Check(desktopBridge.RetainedLargeBufferCount() == 2,
                $"desktop ModVfsBridge pool must retain up to 2 buffers <= 4 MiB (got {desktopBridge.RetainedLargeBufferCount()})");
            desktopBridge.TrimCache();
            Check(desktopBridge.RetainedLargeBufferCount() == 0,
                "ModVfsBridge.TrimCache must release all retained large buffers");
        }

        // 16. WOLFDLT2 Mode 1 decoding, base LRU caching, TrimBufferPool eviction, and defensive rejections.
        RunWolfDelta2Tests(saveDir);
        RunWolfDelta2ParityAndPerfTests(saveDir);

        string sweepDeltaPak = System.Environment.GetEnvironmentVariable("LWsmf_DELTA_SWEEP_PAK") ?? "";
        string sweepBasePak = System.Environment.GetEnvironmentVariable("LWsmf_BASELINE_PAK") ?? "";
        if (!string.IsNullOrEmpty(sweepDeltaPak) && !string.IsNullOrEmpty(sweepBasePak))
        {
            RunWolfDelta2FullPackSweep(sweepBasePak, sweepDeltaPak);
        }

        try { Directory.Delete(saveDir, true); }
        catch (IOException) { }

        GD.Print($"[SaveLoadTest] phase={session.Phase} map={session.MapData?.Id} leader={session.LeaderX},{session.LeaderY} vars={vars.Get(500)} str='{vars.GetStr(3)}' titleLoadPhase={session2.Phase}");
        if (_failures == 0)
        {
            GD.Print($"SAVE_LOAD_TEST_OK {_checks}/{_checks}");
        }
        else
        {
            GD.PrintErr($"SAVE_LOAD_TEST_FAILED {_failures}/{_checks}");
        }
        GetTree().Quit(_failures == 0 ? 0 : 1);
    }

    private static byte[] BuildAstcPayload(int width, int height, byte blockSize)
    {
        byte[] raw = new byte[WolfAstcHeader.HeaderSize + WolfAstcHeader.ExpectedPayloadBytes(width, height, blockSize)];
        WolfAstcHeader.Magic.CopyTo(raw);
        raw[8] = 1;
        raw[9] = blockSize;
        raw[10] = 3;
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(12), (uint)width);
        BinaryPrimitives.WriteUInt32LittleEndian(raw.AsSpan(16), (uint)height);
        // LDR void-extent blocks encode constant opaque red using four little-endian UNORM16 channels.
        ReadOnlySpan<byte> red = [0xfc, 0xfd, 255, 255, 255, 255, 255, 255, 255, 255, 0, 0, 0, 0, 255, 255];
        for (int offset = WolfAstcHeader.HeaderSize; offset < raw.Length; offset += 16)
            red.CopyTo(raw.AsSpan(offset));
        return raw;
    }

    private static void CheckWolfAstcImages(string path, byte[] expected)
    {
        using var reader = new MediaPakReader();
        Check(reader.Open(path), $"ASTC fixture pack must open ({reader.LastError})");
        foreach (string name in new[] { "cg/truncated.png", "cg/extra.png", "cg/bad_flags.png", "cg/delta.png" })
        {
            using Image? rejected = reader.ReadImage(name);
            Check(rejected == null && reader.LastError.Contains("WOLFASTC"),
                $"Invalid ASTC entry or delta base must be rejected ({name})");
        }
        Check(!reader.HasAstcEntries(), "Invalid ASTC entries must not activate the compressed texture budget");
        using Image? art = reader.ReadImage("cg/art.png");
        Check(art == null && reader.LastError.Contains("6x6"),
            "Godot Image must reject unsupported 6x6 blocks without interpreting them as 4x4 or 8x8");
        using Image? image = reader.ReadImage("picture/ui");
        Check(image != null && image.GetWidth() == 16 && image.GetHeight() == 12
            && image.IsCompressed() && image.GetFormat() == Image.Format.Astc4X4
            && image.GetDataSize() == 192 && image.GetData().AsSpan().SequenceEqual(expected.AsSpan(20)),
            $"WOLFASTC must preserve the exact compressed block grid ({reader.LastError})");
        Check(reader.HasAstcEntries(), "A valid ASTC read must activate lazy pack detection");
        using Image? upload = reader.ReadImageForUpload("picture/ui.png");
        Check(upload != null && upload.GetWidth() == 16 && upload.GetHeight() == 12
            && upload.IsCompressed() == reader.SupportsHardwareAstc(),
            $"ASTC upload must match renderer capabilities ({reader.LastError})");
        if (upload != null && !upload.IsCompressed())
            Check(upload.GetPixel(0, 0).IsEqualApprox(Colors.Red), "ASTC software fallback must preserve constant red");
        using Image? png = reader.ReadImageForUpload("systemfile/logo.png");
        Check(png != null && !png.IsCompressed() && png.GetWidth() == 32 && png.GetHeight() == 32,
            "PNG fallback must remain readable in a mixed ASTC pack");
        reader.Close();
        Check(!reader.HasAstcEntries(), "Closing a pack must reset lazy ASTC detection");
    }

    private static void RunWolfDelta2Tests(string tempRoot)
    {
        static byte[] BuildDeltaPayload(
            string basePath,
            ushort canvasW,
            ushort canvasH,
            ushort patchX,
            ushort patchY,
            ushort patchW,
            ushort patchH,
            uint baseCrc32,
            byte[] patchBytes,
            byte mode = WolfDeltaHeader.ModeRectPatchOverBase)
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(basePath);
            byte[] blob = new byte[WolfDeltaHeader.HeaderSize + pathBytes.Length + patchBytes.Length];
            WolfDeltaHeader.Magic.CopyTo(blob);
            blob[8] = mode;
            blob[9] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(10, 2), (ushort)pathBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(12, 2), canvasW);
            BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(14, 2), canvasH);
            BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(16, 2), patchX);
            BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(18, 2), patchY);
            BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(20, 2), patchW);
            BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(22, 2), patchH);
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(24, 4), baseCrc32);
            pathBytes.CopyTo(blob, WolfDeltaHeader.HeaderSize);
            patchBytes.CopyTo(blob, WolfDeltaHeader.HeaderSize + pathBytes.Length);
            return blob;
        }

        static bool ImagesMatchExact(Image actual, Image expected)
        {
            using var a = (Image)actual.Duplicate();
            using var e = (Image)expected.Duplicate();
            if (a.GetWidth() != e.GetWidth() || a.GetHeight() != e.GetHeight())
                return false;
            if (a.GetFormat() != Image.Format.Rgba8) a.Convert(Image.Format.Rgba8);
            if (e.GetFormat() != Image.Format.Rgba8) e.Convert(Image.Format.Rgba8);
            return a.GetData().AsSpan().SequenceEqual(e.GetData());
        }

        static void WriteWolfMpk1(string pakPath, IReadOnlyList<(string Path, byte[] Data)> items)
        {
            using var ms = new MemoryStream();
            Span<byte> blankHeader = stackalloc byte[32];
            ms.Write(blankHeader);
            var toc = new List<(string Path, ulong Offset, ulong Size, uint Crc)>(items.Count);
            foreach ((string rel, byte[] raw) in items.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase))
            {
                long pad = (-ms.Position) & 15;
                for (int p = 0; p < pad; p++) ms.WriteByte(0);
                ulong off = (ulong)ms.Position;
                uint crc = MediaPakReader.Crc32(raw);
                byte[] enc = (byte[])raw.Clone();
                MediaPakReader.XorBytes(enc, off);
                ms.Write(enc);
                toc.Add((rel, off, (ulong)raw.Length, crc));
            }
            long idxPad = (-ms.Position) & 15;
            for (int p = 0; p < idxPad; p++) ms.WriteByte(0);
            ulong indexOffset = (ulong)ms.Position;
            using var idxStream = new MemoryStream();
            Span<byte> rec = stackalloc byte[22];
            foreach ((string rel, ulong off, ulong sz, uint crc) in toc)
            {
                byte[] pathBytes = Encoding.UTF8.GetBytes(rel);
                BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(0, 2), (ushort)pathBytes.Length);
                BinaryPrimitives.WriteUInt64LittleEndian(rec.Slice(2, 8), off);
                BinaryPrimitives.WriteUInt64LittleEndian(rec.Slice(10, 8), sz);
                BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(18, 4), crc);
                idxStream.Write(rec);
                idxStream.Write(pathBytes);
            }
            byte[] idxBytes = idxStream.ToArray();
            MediaPakReader.XorBytes(idxBytes, indexOffset);
            ms.Write(idxBytes);
            ms.Position = 0;
            Span<byte> hdr = stackalloc byte[32];
            "WOLFMPK1"u8.CopyTo(hdr);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(8, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(10, 2), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(12, 4), (uint)toc.Count);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(16, 8), indexOffset);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(24, 8), (ulong)idxBytes.Length);
            ms.Write(hdr);
            File.WriteAllBytes(pakPath, ms.ToArray());
        }

        // Base 1 (32x32 RGBA8) + Mode 1 patch + Mode 3 ZigZag residual (depth 2) + Mode 1 (depth 3) + Mode 1 (depth 4 -> rejected).
        using var base1 = Image.CreateEmpty(32, 32, false, Image.Format.Rgba8);
        base1.Fill(new Color(0.1f, 0.2f, 0.3f, 1.0f));
        byte[] base1Bytes = base1.SavePngToBuffer();
        uint base1Crc = MediaPakReader.Crc32(base1Bytes);

        using var expected1 = (Image)base1.Duplicate();
        using var patch1 = Image.CreateEmpty(10, 8, false, Image.Format.Rgba8);
        patch1.Fill(new Color(0.9f, 0.4f, 0.1f, 0.75f));
        patch1.SetPixel(2, 3, new Color(0.2f, 0.8f, 0.5f, 1.0f));
        expected1.BlitRect(patch1, new Rect2I(0, 0, 10, 8), new Vector2I(6, 5));
        byte[] patch1Webp = patch1.SaveWebpToBuffer(lossy: false, quality: 1.0f);

        byte[] astcUi = BuildAstcPayload(16, 12, 4);
        byte[] astcArt = BuildAstcPayload(13, 7, 6);
        byte[] badFlags = (byte[])astcUi.Clone();
        badFlags[10] = 4;
        string astcPath = Path.Combine(tempRoot, "media.pak");
        WriteWolfMpk1(astcPath, [
            ("picture/ui.png", astcUi),
            ("cg/art.png", astcArt),
            ("cg/truncated.png", astcUi[..^1]),
            ("cg/extra.png", [.. astcArt, 0]),
            ("cg/bad_flags.png", badFlags),
            ("cg/delta.png", BuildDeltaPayload("picture/ui.png", 16, 12, 0, 0, 10, 8, MediaPakReader.Crc32(astcUi), patch1Webp)),
            ("systemfile/logo.png", base1Bytes),
        ]);
        CheckWolfAstcImages(astcPath, astcUi);

        // Depth 2: Mode 3 ZigZag residual over delta1, including hidden RGB under alpha=0.
        using var expectedDepth2 = (Image)expected1.Duplicate();
        byte[] d2Data = expectedDepth2.GetData();
        // Set a transparent pixel with hidden non-zero RGB and modify an opaque pixel inside (2, 2, 12, 12).
        int pHidden = (3 * 32 + 3) * 4;
        d2Data[pHidden] = 173; d2Data[pHidden + 1] = 42; d2Data[pHidden + 2] = 211; d2Data[pHidden + 3] = 0;
        int pOpaque = (7 * 32 + 8) * 4;
        d2Data[pOpaque] = 12; d2Data[pOpaque + 1] = 249; d2Data[pOpaque + 2] = 88; d2Data[pOpaque + 3] = 255;
        expectedDepth2.SetData(32, 32, false, Image.Format.Rgba8, d2Data);

        byte[] e1Data = expected1.GetData();
        byte[] residBytes = new byte[12 * 12 * 4];
        for (int ry = 0; ry < 12; ry++)
        {
            for (int rx = 0; rx < 12; rx++)
            {
                int srcIdx = ((2 + ry) * 32 + (2 + rx)) * 4;
                int dstIdx = (ry * 12 + rx) * 4;
                for (int ch = 0; ch < 4; ch++)
                {
                    sbyte diff = unchecked((sbyte)(d2Data[srcIdx + ch] - e1Data[srcIdx + ch]));
                    residBytes[dstIdx + ch] = (byte)(diff >= 0 ? diff * 2 : (-diff) * 2 - 1);
                }
            }
        }
        using var patchResid = Image.CreateFromData(12, 12, false, Image.Format.Rgba8, residBytes);
        byte[] patchResidPng = patchResid.SavePngToBuffer();

        // Depth 3: Mode 1 over depth 2.
        using var expectedDepth3 = (Image)expectedDepth2.Duplicate();
        using var patchD3 = Image.CreateEmpty(4, 4, false, Image.Format.Rgba8);
        patchD3.Fill(new Color(0.5f, 0.25f, 0.75f, 1.0f));
        expectedDepth3.BlitRect(patchD3, new Rect2I(0, 0, 4, 4), new Vector2I(20, 20));
        byte[] patchD3Webp = patchD3.SaveWebpToBuffer(lossy: false, quality: 1.0f);

        // Mode 2 Masked Sparse RGBA over opaque RGB8 base covering all 256 byte values.
        using var baseRgb = Image.CreateEmpty(24, 24, false, Image.Format.Rgb8);
        baseRgb.Fill(new Color(0.25f, 0.5f, 0.75f, 1.0f));
        byte[] baseRgbBytes = baseRgb.SavePngToBuffer();
        uint baseRgbCrc = MediaPakReader.Crc32(baseRgbBytes);

        using var expectedCross = (Image)baseRgb.Duplicate();
        expectedCross.Convert(Image.Format.Rgba8);
        using var patchCross = Image.CreateEmpty(6, 6, false, Image.Format.Rgba8);
        patchCross.Fill(new Color(0.8f, 0.1f, 0.2f, 0.5f));
        expectedCross.BlitRect(patchCross, new Rect2I(0, 0, 6, 6), new Vector2I(4, 7));
        byte[] patchCrossWebp = patchCross.SaveWebpToBuffer(lossy: false, quality: 1.0f);

        using var expectedMasked = (Image)baseRgb.Duplicate();
        expectedMasked.Convert(Image.Format.Rgba8);
        byte[] expMaskData = expectedMasked.GetData();
        byte[] maskPatchData = new byte[16 * 16 * 4];
        for (int ry = 0; ry < 16; ry++)
        {
            for (int rx = 0; rx < 16; rx++)
            {
                int idx = ry * 16 + rx;
                if ((rx + ry) % 2 == 0)
                {
                    byte v = (byte)idx;
                    byte g = (byte)(255 - idx);
                    byte b = (byte)((idx * 7) & 0xFF);
                    int pIdx = idx * 4;
                    maskPatchData[pIdx] = v; maskPatchData[pIdx + 1] = g; maskPatchData[pIdx + 2] = b; maskPatchData[pIdx + 3] = 255;
                    int cIdx = ((4 + ry) * 24 + (4 + rx)) * 4;
                    expMaskData[cIdx] = v; expMaskData[cIdx + 1] = g; expMaskData[cIdx + 2] = b; expMaskData[cIdx + 3] = 255;
                }
            }
        }
        expectedMasked.SetData(24, 24, false, Image.Format.Rgba8, expMaskData);
        using var patchMasked = Image.CreateFromData(16, 16, false, Image.Format.Rgba8, maskPatchData);
        byte[] patchMaskedWebp = patchMasked.SaveWebpToBuffer(lossy: false, quality: 1.0f);

        using var base3 = Image.CreateEmpty(16, 16, false, Image.Format.Rgba8);
        base3.Fill(new Color(0.4f, 0.4f, 0.4f, 1.0f));
        byte[] base3Bytes = base3.SavePngToBuffer();
        uint base3Crc = MediaPakReader.Crc32(base3Bytes);
        using var patch3 = Image.CreateEmpty(4, 4, false, Image.Format.Rgba8);
        patch3.Fill(new Color(0.9f, 0.9f, 0.9f, 1.0f));
        byte[] patch3Webp = patch3.SaveWebpToBuffer(lossy: false, quality: 1.0f);

        byte[] delta1 = BuildDeltaPayload("cg/base1.png", 32, 32, 6, 5, 10, 8, base1Crc, patch1Webp, WolfDeltaHeader.ModeRectPatchOverBase);
        uint delta1Crc = MediaPakReader.Crc32(delta1);
        byte[] delta1b = BuildDeltaPayload("cg/base1.png", 32, 32, 0, 0, 10, 8, base1Crc, patch1Webp, WolfDeltaHeader.ModeRectPatchOverBase);
        byte[] deltaDepth2 = BuildDeltaPayload("cg/delta1.png", 32, 32, 2, 2, 12, 12, delta1Crc, patchResidPng, WolfDeltaHeader.ModeResidualPatchOverBase);
        uint deltaDepth2Crc = MediaPakReader.Crc32(deltaDepth2);
        byte[] deltaDepth3 = BuildDeltaPayload("cg/delta_d2.png", 32, 32, 20, 20, 4, 4, deltaDepth2Crc, patchD3Webp, WolfDeltaHeader.ModeRectPatchOverBase);
        uint deltaDepth3Crc = MediaPakReader.Crc32(deltaDepth3);
        byte[] deltaDepth4 = BuildDeltaPayload("cg/delta_d3.png", 32, 32, 0, 0, 4, 4, deltaDepth3Crc, patchD3Webp, WolfDeltaHeader.ModeRectPatchOverBase);

        byte[] deltaCross = BuildDeltaPayload("cg/base_rgb.png", 24, 24, 4, 7, 6, 6, baseRgbCrc, patchCrossWebp, WolfDeltaHeader.ModeRectPatchOverBase);
        byte[] deltaMasked = BuildDeltaPayload("cg/base_rgb.png", 24, 24, 4, 4, 16, 16, baseRgbCrc, patchMaskedWebp, WolfDeltaHeader.ModeMaskedPatchOverBase);
        byte[] delta3 = BuildDeltaPayload("cg/base3.png", 16, 16, 2, 2, 4, 4, base3Crc, patch3Webp, WolfDeltaHeader.ModeRectPatchOverBase);

        byte[] badCrcDelta = BuildDeltaPayload("cg/base1.png", 32, 32, 6, 5, 10, 8, base1Crc ^ 0x12345678u, patch1Webp);
        byte[] selfCycleDelta = BuildDeltaPayload("cg/self_cycle.png", 32, 32, 0, 0, 4, 4, 0u, patchD3Webp);
        byte[] missingBaseDelta = BuildDeltaPayload("cg/missing.png", 32, 32, 0, 0, 10, 8, 1u, patch1Webp);
        byte[] oobDelta = BuildDeltaPayload("cg/base1.png", 32, 32, 28, 5, 10, 8, base1Crc, patch1Webp);
        byte[] wrongPatchDimDelta = BuildDeltaPayload("cg/base1.png", 32, 32, 6, 5, 11, 8, base1Crc, patch1Webp);
        byte[] truncatedDelta = "WOLFDLT2\x01\x00"u8.ToArray();

        string deltaPakPath = Path.Combine(tempRoot, "wolfdlt2_test.pak");
        WriteWolfMpk1(deltaPakPath, [
            ("cg/base1.png", base1Bytes),
            ("cg/base_rgb.png", baseRgbBytes),
            ("cg/base3.png", base3Bytes),
            ("cg/delta1.png", delta1),
            ("cg/delta1b.png", delta1b),
            ("cg/delta_d2.png", deltaDepth2),
            ("cg/delta_d3.png", deltaDepth3),
            ("cg/delta_d4.png", deltaDepth4),
            ("cg/delta_cross.png", deltaCross),
            ("cg/delta_masked.png", deltaMasked),
            ("cg/delta3.png", delta3),
            ("cg/bad_crc.png", badCrcDelta),
            ("cg/self_cycle.png", selfCycleDelta),
            ("cg/missing_base.png", missingBaseDelta),
            ("cg/oob.png", oobDelta),
            ("cg/wrong_patch_dim.png", wrongPatchDimDelta),
            ("cg/truncated.png", truncatedDelta),
        ]);

        using (var mobile = new MediaPakReader(isMobile: true))
        {
            Check(mobile.BaseImageCacheCapacity == 3 && mobile.BaseImageCacheBudgetBytes == 8L * 1024 * 1024,
                "Mobile delta cache must retain at most three bases and 8 MiB");
            Check(mobile.Open(deltaPakPath), "Mobile delta depth fixture must open");
            using var cold = mobile.ReadImage("cg/delta_d4.png", out string? coldError);
            Check(cold == null && coldError == $"delta chain exceeds maximum depth {WolfDeltaHeader.MaxDeltaDepth}",
                "Cold cache must reject a fourth delta");
            using var middle = mobile.ReadImage("cg/delta_d2.png");
            using var limit = mobile.ReadImage("cg/delta_d3.png");
            Check(middle != null && limit != null && ImagesMatchExact(limit, expectedDepth3)
                  && mobile.BaseImageCacheCount() == 3, "Warm bases must reconstruct the maximum legal depth");
            using var warm = mobile.ReadImage("cg/delta_d4.png", out string? warmError);
            Check(warm == null && warmError == coldError && mobile.BaseImageCacheCount() == 3,
                "A cached delta chain must reject the same fourth delta without caching its parent");
            using var fourth = mobile.ReadImage("cg/delta3.png");
            Check(fourth != null && mobile.BaseImageCacheCount() == 3
                  && mobile.BaseImageCacheBytes() == (2 * 32 * 32 + 16 * 16) * 4,
                "A fourth distinct base must evict one mobile cache entry");
        }

        using (var bounded = new MediaPakReader(1, 3, 24 * 24 * 4))
        {
            Check(bounded.Open(deltaPakPath), "Byte-bounded delta fixture must open");
            using var fits = bounded.ReadImage("cg/delta_cross.png");
            using var exceeds = bounded.ReadImage("cg/delta1.png");
            Check(fits != null && exceeds != null && ImagesMatchExact(exceeds, expected1)
                  && bounded.BaseImageCacheCount() == 1 && bounded.BaseImageCacheBytes() == 24 * 24 * 4,
                "An oversized delta base must decode without evicting a base at the byte limit");
        }

        using var pak = new MediaPakReader(largePoolMaxSlots: 1, baseImageCacheMaxSlots: 2, baseImageCacheMaxBytes: 64 * 1024);
        Check(pak.Open(deltaPakPath), $"WOLFDLT2 fixture pak must open (err={pak.LastError})");

        using Image? recon1 = pak.ReadImage("cg/delta1.png");
        Check(recon1 != null && ImagesMatchExact(recon1, expected1),
            $"WOLFDLT2 Mode 1 must reconstruct pixels bit-exactly (err={pak.LastError})");
        Check(pak.BaseImageCacheCount() == 1 && pak.BaseImageCacheBytes() > 0,
            $"Base image cache must hold 1 entry after first delta read (got count={pak.BaseImageCacheCount()})");

        using Image? recon1b = pak.ReadImage("cg/delta1b.png");
        Check(recon1b != null && pak.BaseImageCacheCount() == 1,
            "Second delta sharing same base must hit base LRU cache without adding duplicate slot");

        using Image? reconD2 = pak.ReadImage("cg/delta_d2.png");
        Check(reconD2 != null && ImagesMatchExact(reconD2, expectedDepth2),
            $"WOLFDLT2 Depth-2 Mode 3 ZigZag residual (incl. alpha=0 RGB) must match bit-exactly (err={pak.LastError})");

        using Image? reconD3 = pak.ReadImage("cg/delta_d3.png");
        Check(reconD3 != null && ImagesMatchExact(reconD3, expectedDepth3),
            $"WOLFDLT2 Depth-3 chained delta must match bit-exactly (err={pak.LastError})");

        using Image? reconMasked = pak.ReadImage("cg/delta_masked.png");
        Check(reconMasked != null && ImagesMatchExact(reconMasked, expectedMasked),
            $"WOLFDLT2 Mode 2 masked sparse RGBA over RGB8 must match bit-exactly (err={pak.LastError})");

        using Image? reconCross = pak.ReadImage("cg/delta_cross.png");
        Check(reconCross != null && reconCross.GetFormat() == Image.Format.Rgba8 && ImagesMatchExact(reconCross, expectedCross),
            $"WOLFDLT2 cross-format RGB8+RGBA8 blit must match expected pixels (err={pak.LastError})");
        Check(pak.BaseImageCacheCount() == 2,
            $"Base cache must hold 2 entries up to the fixture slot cap (got {pak.BaseImageCacheCount()})");

        using Image? recon3 = pak.ReadImage("cg/delta3.png");
        Check(recon3 != null && pak.BaseImageCacheCount() <= 2,
            $"Base cache must evict LRU entry when exceeding max slots (got {pak.BaseImageCacheCount()})");
        Check(pak.BaseImageCacheBytes() == (24 * 24 + 16 * 16) * 4,
            "Two slots must retain the recently reused 24x24 base and the new 16x16 base");

        pak.TrimBufferPool();
        Check(pak.BaseImageCacheCount() == 0 && pak.BaseImageCacheBytes() == 0,
            "TrimBufferPool must clear cached delta base images");

        foreach (string badPath in new[] { "cg/bad_crc.png", "cg/delta_d4.png", "cg/self_cycle.png", "cg/missing_base.png", "cg/oob.png", "cg/wrong_patch_dim.png", "cg/truncated.png" })
        {
            using Image? rejected = pak.ReadImage(badPath);
            Check(rejected == null && pak.LastError.Length > 0,
                $"WOLFDLT2 malformed/unsafe entry {badPath} must return null and populate LastError");
        }
    }

    private static void RunWolfDelta2ParityAndPerfTests(string tempRoot)
    {
        static byte[] BuildDeltaPayload(
            string basePath,
            ushort canvasW,
            ushort canvasH,
            ushort patchX,
            ushort patchY,
            ushort patchW,
            ushort patchH,
            uint baseCrc32,
            byte[] patchBytes,
            byte mode)
        {
            byte[] pathBytes = Encoding.UTF8.GetBytes(basePath);
            byte[] blob = new byte[WolfDeltaHeader.HeaderSize + pathBytes.Length + patchBytes.Length];
            WolfDeltaHeader.Magic.CopyTo(blob);
            blob[8] = mode;
            blob[9] = 0;
            BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(10, 2), (ushort)pathBytes.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(12, 2), canvasW);
            BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(14, 2), canvasH);
            BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(16, 2), patchX);
            BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(18, 2), patchY);
            BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(20, 2), patchW);
            BinaryPrimitives.WriteUInt16LittleEndian(blob.AsSpan(22, 2), patchH);
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(24, 4), baseCrc32);
            pathBytes.CopyTo(blob, WolfDeltaHeader.HeaderSize);
            patchBytes.CopyTo(blob, WolfDeltaHeader.HeaderSize + pathBytes.Length);
            return blob;
        }

        static void WriteWolfMpk1(string pakPath, IReadOnlyList<(string Path, byte[] Data)> items)
        {
            using var ms = new MemoryStream();
            Span<byte> blankHeader = stackalloc byte[32];
            ms.Write(blankHeader);
            var toc = new List<(string Path, ulong Offset, ulong Size, uint Crc)>(items.Count);
            foreach ((string rel, byte[] raw) in items.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase))
            {
                long pad = (-ms.Position) & 15;
                for (int p = 0; p < pad; p++) ms.WriteByte(0);
                ulong off = (ulong)ms.Position;
                uint crc = MediaPakReader.Crc32(raw);
                byte[] enc = (byte[])raw.Clone();
                MediaPakReader.XorBytes(enc, off);
                ms.Write(enc);
                toc.Add((rel, off, (ulong)raw.Length, crc));
            }
            long idxPad = (-ms.Position) & 15;
            for (int p = 0; p < idxPad; p++) ms.WriteByte(0);
            ulong indexOffset = (ulong)ms.Position;
            using var idxStream = new MemoryStream();
            Span<byte> rec = stackalloc byte[22];
            foreach ((string rel, ulong off, ulong sz, uint crc) in toc)
            {
                byte[] pathBytes = Encoding.UTF8.GetBytes(rel);
                BinaryPrimitives.WriteUInt16LittleEndian(rec.Slice(0, 2), (ushort)pathBytes.Length);
                BinaryPrimitives.WriteUInt64LittleEndian(rec.Slice(2, 8), off);
                BinaryPrimitives.WriteUInt64LittleEndian(rec.Slice(10, 8), sz);
                BinaryPrimitives.WriteUInt32LittleEndian(rec.Slice(18, 4), crc);
                idxStream.Write(rec);
                idxStream.Write(pathBytes);
            }
            byte[] idxBytes = idxStream.ToArray();
            MediaPakReader.XorBytes(idxBytes, indexOffset);
            ms.Write(idxBytes);
            ms.Position = 0;
            Span<byte> hdr = stackalloc byte[32];
            "WOLFMPK1"u8.CopyTo(hdr);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(8, 2), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(10, 2), 0);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(12, 4), (uint)toc.Count);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(16, 8), indexOffset);
            BinaryPrimitives.WriteUInt64LittleEndian(hdr.Slice(24, 8), (ulong)idxBytes.Length);
            ms.Write(hdr);
            File.WriteAllBytes(pakPath, ms.ToArray());
        }

        static byte[] ReferenceApplyMode1Rgba8(byte[] baseRgba, int cw, int px, int py, int pw, int ph, byte[] patchRgba)
        {
            byte[] dst = (byte[])baseRgba.Clone();
            int rowBytes = pw * 4;
            for (int ry = 0; ry < ph; ry++)
            {
                int dstRow = ((py + ry) * cw + px) * 4;
                int srcRow = ry * rowBytes;
                Buffer.BlockCopy(patchRgba, srcRow, dst, dstRow, rowBytes);
            }
            return dst;
        }

        static byte[] ReferenceApplyMode2Rgba8(byte[] baseRgba, int cw, int px, int py, int pw, int ph, byte[] patchRgba)
        {
            byte[] dst = (byte[])baseRgba.Clone();
            int rowBytes = pw * 4;
            for (int ry = 0; ry < ph; ry++)
            {
                int dstRow = ((py + ry) * cw + px) * 4;
                int srcRow = ry * rowBytes;
                for (int k = 0; k < rowBytes; k += 4)
                {
                    byte a = patchRgba[srcRow + k + 3];
                    if (a != 0)
                    {
                        dst[dstRow + k] = patchRgba[srcRow + k];
                        dst[dstRow + k + 1] = patchRgba[srcRow + k + 1];
                        dst[dstRow + k + 2] = patchRgba[srcRow + k + 2];
                        dst[dstRow + k + 3] = a;
                    }
                }
            }
            return dst;
        }

        static byte[] ReferenceApplyMode3Rgba8(byte[] baseRgba, int cw, int px, int py, int pw, int ph, byte[] patchRgba)
        {
            byte[] dst = (byte[])baseRgba.Clone();
            int rowBytes = pw * 4;
            for (int ry = 0; ry < ph; ry++)
            {
                int dstRow = ((py + ry) * cw + px) * 4;
                int srcRow = ry * rowBytes;
                for (int k = 0; k < rowBytes; k++)
                {
                    int z = patchRgba[srcRow + k];
                    int diff = (z >> 1) ^ -(z & 1);
                    dst[dstRow + k] = unchecked((byte)(dst[dstRow + k] + diff));
                }
            }
            return dst;
        }

        static byte[] ExtractRgba8Bytes(Image img)
        {
            if (img.GetFormat() == Image.Format.Rgba8)
                return img.GetData();
            using var copy = (Image)img.Duplicate();
            copy.Convert(Image.Format.Rgba8);
            return copy.GetData();
        }

        var rng = new Random(20261220);
        const int cw = 67;
        const int ch = 43;
        byte[] baseRgba = new byte[cw * ch * 4];
        rng.NextBytes(baseRgba);
        using var baseRgbaImg = Image.CreateFromData(cw, ch, false, Image.Format.Rgba8, baseRgba);
        byte[] baseRgbaPng = baseRgbaImg.SavePngToBuffer();
        uint baseRgbaCrc = MediaPakReader.Crc32(baseRgbaPng);

        byte[] baseRgbRaw = new byte[cw * ch * 3];
        rng.NextBytes(baseRgbRaw);
        using var baseRgbImg = Image.CreateFromData(cw, ch, false, Image.Format.Rgb8, baseRgbRaw);
        byte[] baseRgbPng = baseRgbImg.SavePngToBuffer();
        uint baseRgbCrc = MediaPakReader.Crc32(baseRgbPng);
        byte[] baseRgbAsRgba = ExtractRgba8Bytes(baseRgbImg);

        var items = new List<(string Path, byte[] Data)>
        {
            ("cg/rand_rgba.png", baseRgbaPng),
            ("cg/rand_rgb.png", baseRgbPng),
        };
        var expectedByPath = new Dictionary<string, byte[]>(StringComparer.Ordinal);

        // Cover pure scalar widths (1, 3), sub-256-bit (7), unaligned SIMD + tail (17, 33), and aligned SIMD (16).
        (int px, int py, int pw, int ph)[] rects =
        [
            (1, 3, 1, 5),
            (3, 2, 3, 7),
            (5, 4, 7, 6),
            (7, 5, 17, 9),
            (0, 0, 16, 8),
            (13, 11, 33, 13),
        ];

        for (int i = 0; i < rects.Length; i++)
        {
            (int px, int py, int pw, int ph) = rects[i];

            byte[] p1 = new byte[pw * ph * 4];
            rng.NextBytes(p1);
            using var p1Img = Image.CreateFromData(pw, ph, false, Image.Format.Rgba8, p1);
            byte[] p1Png = p1Img.SavePngToBuffer();
            string m1Path = $"cg/m1_{i}.png";
            items.Add((m1Path, BuildDeltaPayload("cg/rand_rgba.png", cw, ch, (ushort)px, (ushort)py, (ushort)pw, (ushort)ph, baseRgbaCrc, p1Png, WolfDeltaHeader.ModeRectPatchOverBase)));
            expectedByPath[m1Path] = ReferenceApplyMode1Rgba8(baseRgba, cw, px, py, pw, ph, p1);

            byte[] p2 = new byte[pw * ph * 4];
            rng.NextBytes(p2);
            for (int pxIdx = 0; pxIdx < pw * ph; pxIdx++)
            {
                int aOff = pxIdx * 4 + 3;
                int roll = pxIdx % 5;
                if (roll == 0 || roll == 2)
                    p2[aOff] = 0;
                else if (roll == 1)
                    p2[aOff] = (byte)(1 + (pxIdx % 254));
                else
                    p2[aOff] = 255;
            }
            using var p2Img = Image.CreateFromData(pw, ph, false, Image.Format.Rgba8, p2);
            byte[] p2Png = p2Img.SavePngToBuffer();
            string m2Path = $"cg/m2_{i}.png";
            items.Add((m2Path, BuildDeltaPayload("cg/rand_rgba.png", cw, ch, (ushort)px, (ushort)py, (ushort)pw, (ushort)ph, baseRgbaCrc, p2Png, WolfDeltaHeader.ModeMaskedPatchOverBase)));
            expectedByPath[m2Path] = ReferenceApplyMode2Rgba8(baseRgba, cw, px, py, pw, ph, p2);

            byte[] p3 = new byte[pw * ph * 4];
            rng.NextBytes(p3);
            for (int b = 0; b < Math.Min(256, p3.Length); b++)
            {
                p3[b] = (byte)b;
            }
            using var p3Img = Image.CreateFromData(pw, ph, false, Image.Format.Rgba8, p3);
            byte[] p3Png = p3Img.SavePngToBuffer();
            string m3Path = $"cg/m3_{i}.png";
            items.Add((m3Path, BuildDeltaPayload("cg/rand_rgba.png", cw, ch, (ushort)px, (ushort)py, (ushort)pw, (ushort)ph, baseRgbaCrc, p3Png, WolfDeltaHeader.ModeResidualPatchOverBase)));
            expectedByPath[m3Path] = ReferenceApplyMode3Rgba8(baseRgba, cw, px, py, pw, ph, p3);
        }

        // Cross-format RGB8 base coverage across all 3 modes.
        byte[] rgbPatchBytes = new byte[17 * 9 * 3];
        rng.NextBytes(rgbPatchBytes);
        using var rgbPatchImg = Image.CreateFromData(17, 9, false, Image.Format.Rgb8, rgbPatchBytes);
        byte[] rgbPatchPng = rgbPatchImg.SavePngToBuffer();
        byte[] rgbPatchAsRgba = ExtractRgba8Bytes(rgbPatchImg);
        items.Add(("cg/m1_rgb_cross.png", BuildDeltaPayload("cg/rand_rgb.png", cw, ch, 9, 7, 17, 9, baseRgbCrc, rgbPatchPng, WolfDeltaHeader.ModeRectPatchOverBase)));
        expectedByPath["cg/m1_rgb_cross.png"] = ReferenceApplyMode1Rgba8(baseRgbAsRgba, cw, 9, 7, 17, 9, rgbPatchAsRgba);

        byte[] rgbaPatchForRgbBase = new byte[17 * 9 * 4];
        rng.NextBytes(rgbaPatchForRgbBase);
        for (int pxIdx = 0; pxIdx < 17 * 9; pxIdx++)
        {
            if (pxIdx % 3 == 0) rgbaPatchForRgbBase[pxIdx * 4 + 3] = 0;
        }
        using var rgbaPatchImg = Image.CreateFromData(17, 9, false, Image.Format.Rgba8, rgbaPatchForRgbBase);
        byte[] rgbaPatchPng = rgbaPatchImg.SavePngToBuffer();
        items.Add(("cg/m2_rgb_cross.png", BuildDeltaPayload("cg/rand_rgb.png", cw, ch, 9, 7, 17, 9, baseRgbCrc, rgbaPatchPng, WolfDeltaHeader.ModeMaskedPatchOverBase)));
        expectedByPath["cg/m2_rgb_cross.png"] = ReferenceApplyMode2Rgba8(baseRgbAsRgba, cw, 9, 7, 17, 9, rgbaPatchForRgbBase);
        items.Add(("cg/m3_rgb_cross.png", BuildDeltaPayload("cg/rand_rgb.png", cw, ch, 9, 7, 17, 9, baseRgbCrc, rgbaPatchPng, WolfDeltaHeader.ModeResidualPatchOverBase)));
        expectedByPath["cg/m3_rgb_cross.png"] = ReferenceApplyMode3Rgba8(baseRgbAsRgba, cw, 9, 7, 17, 9, rgbaPatchForRgbBase);

        // Chained depth 1 -> 2 -> 3 -> 4 (depth 4 must be rejected) and 2-node indirect cycle.
        byte[] d1Payload = items.First(x => x.Path == "cg/m2_3.png").Data;
        uint d1Crc = MediaPakReader.Crc32(d1Payload);
        byte[] d1Expected = expectedByPath["cg/m2_3.png"];

        byte[] d2Patch = new byte[19 * 7 * 4];
        rng.NextBytes(d2Patch);
        using var d2PatchImg = Image.CreateFromData(19, 7, false, Image.Format.Rgba8, d2Patch);
        byte[] d2PatchPng = d2PatchImg.SavePngToBuffer();
        byte[] d2Payload = BuildDeltaPayload("cg/m2_3.png", cw, ch, 3, 19, 19, 7, d1Crc, d2PatchPng, WolfDeltaHeader.ModeResidualPatchOverBase);
        uint d2Crc = MediaPakReader.Crc32(d2Payload);
        byte[] d2Expected = ReferenceApplyMode3Rgba8(d1Expected, cw, 3, 19, 19, 7, d2Patch);
        items.Add(("cg/chain_d2.png", d2Payload));
        expectedByPath["cg/chain_d2.png"] = d2Expected;

        byte[] d3Patch = new byte[11 * 5 * 4];
        rng.NextBytes(d3Patch);
        for (int pxIdx = 0; pxIdx < 11 * 5; pxIdx++)
        {
            if (pxIdx % 2 == 0) d3Patch[pxIdx * 4 + 3] = 0;
        }
        using var d3PatchImg = Image.CreateFromData(11, 5, false, Image.Format.Rgba8, d3Patch);
        byte[] d3PatchPng = d3PatchImg.SavePngToBuffer();
        byte[] d3Payload = BuildDeltaPayload("cg/chain_d2.png", cw, ch, 21, 15, 11, 5, d2Crc, d3PatchPng, WolfDeltaHeader.ModeMaskedPatchOverBase);
        uint d3Crc = MediaPakReader.Crc32(d3Payload);
        byte[] d3Expected = ReferenceApplyMode2Rgba8(d2Expected, cw, 21, 15, 11, 5, d3Patch);
        items.Add(("cg/chain_d3.png", d3Payload));
        expectedByPath["cg/chain_d3.png"] = d3Expected;

        byte[] d4Payload = BuildDeltaPayload("cg/chain_d3.png", cw, ch, 0, 0, 11, 5, d3Crc, d3PatchPng, WolfDeltaHeader.ModeRectPatchOverBase);
        items.Add(("cg/chain_d4.png", d4Payload));

        byte[] cycPatch = new byte[4 * 4 * 4];
        using var cycPatchImg = Image.CreateFromData(4, 4, false, Image.Format.Rgba8, cycPatch);
        byte[] cycPatchPng = cycPatchImg.SavePngToBuffer();
        byte[] cycB = BuildDeltaPayload("cg/cyc_a.png", cw, ch, 0, 0, 4, 4, 0u, cycPatchPng, WolfDeltaHeader.ModeRectPatchOverBase);
        uint cycBCrc = MediaPakReader.Crc32(cycB);
        byte[] cycA = BuildDeltaPayload("cg/cyc_b.png", cw, ch, 0, 0, 4, 4, cycBCrc, cycPatchPng, WolfDeltaHeader.ModeRectPatchOverBase);
        items.Add(("cg/cyc_a.png", cycA));
        items.Add(("cg/cyc_b.png", cycB));

        // Out-of-bounds rectangles, zero dimensions, and CRC mismatches across all modes.
        byte[] tinyPatch = new byte[4 * 4 * 4];
        using var tinyImg = Image.CreateFromData(4, 4, false, Image.Format.Rgba8, tinyPatch);
        byte[] tinyPng = tinyImg.SavePngToBuffer();
        string[] rejectPaths =
        [
            "cg/oob_x_m1.png",
            "cg/oob_y_m2.png",
            "cg/oob_zero_w_m3.png",
            "cg/oob_zero_canvas.png",
            "cg/crc_bad_m1.png",
            "cg/crc_bad_m2.png",
            "cg/crc_bad_m3.png",
            "cg/base_dim_mismatch.png",
            "cg/chain_d4.png",
            "cg/cyc_a.png",
        ];
        items.Add(("cg/oob_x_m1.png", BuildDeltaPayload("cg/rand_rgba.png", cw, ch, (ushort)(cw - 2), 0, 4, 4, baseRgbaCrc, tinyPng, WolfDeltaHeader.ModeRectPatchOverBase)));
        items.Add(("cg/oob_y_m2.png", BuildDeltaPayload("cg/rand_rgba.png", cw, ch, 0, (ushort)(ch - 2), 4, 4, baseRgbaCrc, tinyPng, WolfDeltaHeader.ModeMaskedPatchOverBase)));
        items.Add(("cg/oob_zero_w_m3.png", BuildDeltaPayload("cg/rand_rgba.png", cw, ch, 0, 0, 0, 4, baseRgbaCrc, tinyPng, WolfDeltaHeader.ModeResidualPatchOverBase)));
        items.Add(("cg/oob_zero_canvas.png", BuildDeltaPayload("cg/rand_rgba.png", 0, ch, 0, 0, 4, 4, baseRgbaCrc, tinyPng, WolfDeltaHeader.ModeRectPatchOverBase)));
        items.Add(("cg/crc_bad_m1.png", BuildDeltaPayload("cg/rand_rgba.png", cw, ch, 0, 0, 4, 4, baseRgbaCrc ^ 1u, tinyPng, WolfDeltaHeader.ModeRectPatchOverBase)));
        items.Add(("cg/crc_bad_m2.png", BuildDeltaPayload("cg/rand_rgba.png", cw, ch, 0, 0, 4, 4, baseRgbaCrc ^ 1u, tinyPng, WolfDeltaHeader.ModeMaskedPatchOverBase)));
        items.Add(("cg/crc_bad_m3.png", BuildDeltaPayload("cg/rand_rgba.png", cw, ch, 0, 0, 4, 4, baseRgbaCrc ^ 1u, tinyPng, WolfDeltaHeader.ModeResidualPatchOverBase)));
        items.Add(("cg/base_dim_mismatch.png", BuildDeltaPayload("cg/rand_rgba.png", cw + 1, ch, 0, 0, 4, 4, baseRgbaCrc, tinyPng, WolfDeltaHeader.ModeMaskedPatchOverBase)));

        // Direct SIMD vs scalar parity across widths 1..36 and unaligned offsets (covers 128/256/512-bit vectors + scalar tails).
        const int directCw = 71;
        const int directCh = 12;
        byte[] directBase = new byte[directCw * directCh * 4];
        rng.NextBytes(directBase);
        for (int pw = 1; pw <= 36; pw++)
        {
            int ph = 3;
            int px = pw % 5;
            int py = 2;
            byte[] srcM2 = new byte[pw * ph * 4];
            rng.NextBytes(srcM2);
            for (int p = 0; p < pw * ph; p++)
            {
                if (p % 3 == 0) srcM2[p * 4 + 3] = 0;
                else if (p % 3 == 1) srcM2[p * 4 + 3] = 1;
            }
            byte[] simdDstM2 = (byte[])directBase.Clone();
            byte[] refDstM2 = ReferenceApplyMode2Rgba8(directBase, directCw, px, py, pw, ph, srcM2);
            MediaPakReader.ApplyMaskedPatchRgba8(simdDstM2, srcM2, directCw, px, py, pw, ph);
            Check(simdDstM2.AsSpan().SequenceEqual(refDstM2),
                $"Direct SIMD Mode 2 parity mismatch at width={pw}, px={px}");

            byte[] srcM3 = new byte[pw * ph * 4];
            rng.NextBytes(srcM3);
            if (srcM3.Length >= 4)
            {
                srcM3[0] = 0;
                srcM3[1] = 1;
                srcM3[2] = 254;
                srcM3[3] = 255;
            }
            byte[] simdDstM3 = (byte[])directBase.Clone();
            byte[] refDstM3 = ReferenceApplyMode3Rgba8(directBase, directCw, px, py, pw, ph, srcM3);
            MediaPakReader.ApplyResidualPatchRgba8(simdDstM3, srcM3, directCw, px, py, pw, ph);
            Check(simdDstM3.AsSpan().SequenceEqual(refDstM3),
                $"Direct SIMD Mode 3 parity mismatch at width={pw}, px={px}");
        }

        // Large 640x512 base (> 1 MiB SharedPoolMaxBytes, LOH) with 64x64 (< 85 KB SOH) Mode 2/3 patches for pool reuse & zero-LOH audit.
        const int benchW = 640;
        const int benchH = 512;
        byte[] benchBase = new byte[benchW * benchH * 4];
        rng.NextBytes(benchBase);
        using var benchBaseImg = Image.CreateFromData(benchW, benchH, false, Image.Format.Rgba8, benchBase);
        byte[] benchBasePng = benchBaseImg.SavePngToBuffer();
        uint benchBaseCrc = MediaPakReader.Crc32(benchBasePng);
        items.Add(("cg/bench_base.png", benchBasePng));

        byte[] benchPatch2 = new byte[64 * 64 * 4];
        rng.NextBytes(benchPatch2);
        for (int p = 0; p < 64 * 64; p++)
        {
            if ((p & 1) == 0) benchPatch2[p * 4 + 3] = 0;
        }
        using var benchPatch2Img = Image.CreateFromData(64, 64, false, Image.Format.Rgba8, benchPatch2);
        byte[] benchPatch2Png = benchPatch2Img.SavePngToBuffer();

        byte[] benchPatch3 = new byte[64 * 64 * 4];
        rng.NextBytes(benchPatch3);
        using var benchPatch3Img = Image.CreateFromData(64, 64, false, Image.Format.Rgba8, benchPatch3);
        byte[] benchPatch3Png = benchPatch3Img.SavePngToBuffer();

        var benchEntries = new List<string>(16);
        for (int b = 0; b < 8; b++)
        {
            string m2Name = $"cg/bench_m2_{b}.png";
            string m3Name = $"cg/bench_m3_{b}.png";
            ushort bx = (ushort)(b * 32);
            ushort by = (ushort)(b * 24);
            items.Add((m2Name, BuildDeltaPayload("cg/bench_base.png", benchW, benchH, bx, by, 64, 64, benchBaseCrc, benchPatch2Png, WolfDeltaHeader.ModeMaskedPatchOverBase)));
            items.Add((m3Name, BuildDeltaPayload("cg/bench_base.png", benchW, benchH, bx, by, 64, 64, benchBaseCrc, benchPatch3Png, WolfDeltaHeader.ModeResidualPatchOverBase)));
            benchEntries.Add(m2Name);
            benchEntries.Add(m3Name);
        }

        string parityPakPath = Path.Combine(tempRoot, "wolfdlt2_parity.pak");
        WriteWolfMpk1(parityPakPath, items);

        using var pak = new MediaPakReader(largePoolMaxSlots: 2, baseImageCacheMaxSlots: 4, baseImageCacheMaxBytes: 8 * 1024 * 1024);
        Check(pak.Open(parityPakPath), $"WOLFDLT2 parity pak must open (err={pak.LastError})");

        foreach ((string path, byte[] expectedRgba) in expectedByPath)
        {
            using Image? decoded = pak.ReadImage(path);
            Check(decoded != null, $"WOLFDLT2 parity ReadImage({path}) must succeed (err={pak.LastError})");
            if (decoded != null)
            {
                byte[] actualRgba = ExtractRgba8Bytes(decoded);
                Check(actualRgba.AsSpan().SequenceEqual(expectedRgba),
                    $"WOLFDLT2 byte-for-byte parity mismatch for {path}");
            }
        }

        // Warmup base LRU and buffer pool with first decode, then benchmark cache-hit sequence.
        using (Image? warm = pak.ReadImage(benchEntries[0]))
        {
            Check(warm != null, $"WOLFDLT2 bench warmup must succeed (err={pak.LastError})");
        }
        Check(pak.RetainedLargeBufferCount() == 1,
            $"Warmup decode of 640x512 delta must retain 1 pooled large scratch buffer (got {pak.RetainedLargeBufferCount()})");

        long maxPerDecodeBytes = 0;
        long totalBenchBytes = 0;
        var sw = Stopwatch.StartNew();
        for (int iter = 0; iter < benchEntries.Count; iter++)
        {
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            using Image? img = pak.ReadImage(benchEntries[iter]);
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            totalBenchBytes += allocDelta;
            if (allocDelta > maxPerDecodeBytes) maxPerDecodeBytes = allocDelta;
            Check(img != null && img.GetWidth() == benchW && img.GetHeight() == benchH,
                $"WOLFDLT2 bench decode {benchEntries[iter]} must return 640x512 image");
        }
        sw.Stop();
        GD.Print($"WOLFDLT2_BENCH_STATS decodes={benchEntries.Count} elapsed_ms={sw.Elapsed.TotalMilliseconds:F2} total_alloc_bytes={totalBenchBytes} max_per_decode_bytes={maxPerDecodeBytes}");
        Check(maxPerDecodeBytes < 85_000,
            $"Cached Mode 2/3 delta decode must incur 0 LOH allocations (<85000 B/decode, got {maxPerDecodeBytes})");
        Check(pak.RetainedLargeBufferCount() == 1,
            $"Repeated Mode 2/3 delta decodes must reuse the single pooled large scratch buffer (got {pak.RetainedLargeBufferCount()})");

        pak.TrimBufferPool();
        Check(pak.BaseImageCacheCount() == 0 && pak.BaseImageCacheBytes() == 0 && pak.RetainedLargeBufferCount() == 0,
            "TrimBufferPool must clear both base image cache and retained large scratch buffers");

        foreach (string badPath in rejectPaths)
        {
            using Image? rejected = pak.ReadImage(badPath);
            Check(rejected == null && pak.LastError.Length > 0,
                $"WOLFDLT2 invalid entry {badPath} must return null and set LastError");
        }
    }

    private static void RunWolfDelta2FullPackSweep(string baselinePakPath, string deltaPakPath)
    {
        using var basePak = new MediaPakReader();
        using var deltaPak = new MediaPakReader();
        Check(basePak.Open(baselinePakPath), $"Baseline sweep pak must open: {baselinePakPath} ({basePak.LastError})");
        Check(deltaPak.Open(deltaPakPath), $"Delta sweep pak must open: {deltaPakPath} ({deltaPak.LastError})");
        if (!basePak.IsOpen || !deltaPak.IsOpen)
            return;

        int totalImages = 0;
        int deltaImages = 0;
        int maxPngDiff = 0;
        int maxJpgDiff = 0;

        foreach (string path in deltaPak.Paths())
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext is not (".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp"))
                continue;

            totalImages++;
            byte[]? rawDelta = deltaPak.Read(path);
            if (rawDelta != null && WolfDeltaHeader.HasMagic(rawDelta))
                deltaImages++;

            using Image? expectedImg = basePak.ReadImage(path);
            using Image? actualImg = deltaPak.ReadImage(path);
            Check(expectedImg != null && actualImg != null,
                $"Sweep ReadImage must decode {path} (baseErr='{basePak.LastError}' deltaErr='{deltaPak.LastError}')");
            if (expectedImg == null || actualImg == null)
                continue;

            Check(expectedImg.GetWidth() == actualImg.GetWidth() && expectedImg.GetHeight() == actualImg.GetHeight(),
                $"Sweep dimensions must match for {path}: {expectedImg.GetWidth()}x{expectedImg.GetHeight()} vs {actualImg.GetWidth()}x{actualImg.GetHeight()}");
            if (expectedImg.GetWidth() != actualImg.GetWidth() || expectedImg.GetHeight() != actualImg.GetHeight())
                continue;

            if (expectedImg.GetFormat() != Image.Format.Rgba8)
                expectedImg.Convert(Image.Format.Rgba8);
            if (actualImg.GetFormat() != Image.Format.Rgba8)
                actualImg.Convert(Image.Format.Rgba8);

            byte[] expBytes = expectedImg.GetData();
            byte[] actBytes = actualImg.GetData();
            int entryMaxDiff = 0;
            for (int i = 0; i < expBytes.Length; i++)
            {
                int d = Math.Abs(expBytes[i] - actBytes[i]);
                if (d > entryMaxDiff)
                    entryMaxDiff = d;
            }

            if (ext is ".png" or ".bmp")
            {
                if (entryMaxDiff > maxPngDiff)
                    maxPngDiff = entryMaxDiff;
                Check(entryMaxDiff == 0, $"Sweep PNG {path} must have 0 pixel diff (got {entryMaxDiff})");
            }
            else
            {
                if (entryMaxDiff > maxJpgDiff)
                    maxJpgDiff = entryMaxDiff;
                Check(entryMaxDiff <= 2, $"Sweep JPG {path} max channel diff must be <= 2 (got {entryMaxDiff})");
            }
        }

        GD.Print($"DELTA_SWEEP_OK total={totalImages} deltas={deltaImages} png_max_diff={maxPngDiff} jpg_max_diff={maxJpgDiff}");
    }
}
