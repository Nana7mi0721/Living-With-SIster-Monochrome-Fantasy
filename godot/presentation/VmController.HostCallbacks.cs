using System;
using System.Collections.Generic;
using System.IO;
using Godot;
using Lwsmf.Core;

namespace Lwsmf.Presentation;

public partial class VmController
{
    public void Wait(uint frames)
    {
    }

    public void ShowMessage(string text, int? face)
    {
        ShowMessage(text, face, false);
    }

    public void ShowMessage(string text, int? face, bool keepOpen)
    {
        MessageKeptForChoice = keepOpen;
        _messageDismissed = keepOpen;
        _isWaitingMessage = !keepOpen;
        EmitSignal(SignalName.MessageRequested, text, face ?? -1);
    }

    /// <summary>GDScript-facing bridge: nullable overloads are not part of the method table.</summary>
    public void ShowMessageForChoice(string text, int face) => ShowMessage(text, face, true);

    public bool MessageDismissed() => _messageDismissed;

    public void CloseMessage()
    {
        MessageKeptForChoice = false;
        EmitSignal(SignalName.MessageClosed);
    }

    public void ShowChoices(string[] options)
    {
        ShowChoices(options, true);
    }

    public void ShowChoices(string[] options, bool allowCancel)
    {
        _currentChoices = options;
        ChoiceAllowsCancel = allowCancel;
        _isWaitingChoice = true;
        _pendingChoiceReply = null;
        EmitSignal(SignalName.ChoicesRequested, options);
    }

    public ChoiceReply? ChoiceMade()
    {
        var reply = _pendingChoiceReply;
        if (reply != null)
        {
            _pendingChoiceReply = null;
            return reply;
        }
        return null;
    }

    // Common-event routing stays in EventVm; presentation hooks are forwarded below.
    public void CommonEventCall(int target, int[] args, string[] strings)
    {
        // CE264 passes the speaker name just before opcode 101; forward only for the nameplate.
        if (target == WolfIds.SpeakerNameplate)
        {
            int windowId = args.Length > 0 ? args[0] : 0;
            int posMode = args.Length > 1 ? args[1] : 2002;
            int faceId = args.Length > 2 ? args[2] : 0;
            string speaker = strings.Length > 0 ? (strings[0] ?? "") : "";
            string windowName = strings.Length > 1 ? (strings[1] ?? "") : "";
            EmitSignal(SignalName.MessageOptionsChanged, windowId, posMode, faceId, speaker, windowName);
            EmitSignal(SignalName.SpeakerChanged, speaker);
        }
    }

    public void Sound(SoundCmd cmd)
    {
        _lastSoundLoopPoint = cmd.LoopPoint;
        _lastSoundTempo = cmd.Tempo;
        EmitSignal(SignalName.SoundRequested, (int)cmd.Channel, (int)cmd.Action, cmd.File, cmd.Volume, cmd.Frames);
    }

    public DbValue? Database(DbOp op)
    {
        var value = DatabaseStore?.Execute(op);
        if (op.Container == DbContainer.Data && op.DbType == 9)
        {
            BattleDataReads++;
            _hasBattleDataLast = true;
            _battleDataLastRow = op.DataId;
            _battleDataLastCol = op.ItemId;
            _battleDataLastDir = op.Direction;
            _battleDataLastValue = value;
            _battleDataLastCached = null;
        }
        return value;
    }

    /// <summary>Text for \cdb/\sdb/\udb escapes; read the store directly so display lookups
    /// do not look like script 250/251 in the trace.</summary>
    public string DbText(int kind, int dbType, int row, int column)
    {
        var value = DatabaseStore?.Read(new DbOp
        {
            Container = kind == 2 ? DbContainer.Data : kind == 1 ? DbContainer.Sys : DbContainer.CData,
            Direction = DbDirection.Read,
            DbType = dbType,
            DataId = row,
            ItemId = column
        });
        if (value == null) return "";
        return value.IsString ? value.Str : value.Num.ToString();
    }

    private bool _hasBattleDataLast;
    private int _battleDataLastRow;
    private int _battleDataLastCol;
    private DbDirection _battleDataLastDir;
    private DbValue? _battleDataLastValue;
    private string? _battleDataLastCached;

    public int BattleDataReads { get; private set; }

    public string BattleDataLast
    {
        get
        {
            if (!_hasBattleDataLast) return string.Empty;
            return _battleDataLastCached ??= "row=" + _battleDataLastRow + " col=" + _battleDataLastCol
                + " dir=" + _battleDataLastDir + " -> "
                + (_battleDataLastValue != null
                    ? (_battleDataLastValue.IsString ? "s:" + _battleDataLastValue.Str : _battleDataLastValue.Num.ToString())
                    : "null");
        }
    }

    public string DescribeBattleData()
    {
        var sb = new System.Text.StringBuilder();
        for (int c = 0; c < 7; c++)
        {
            var v = DatabaseStore?.Read(new DbOp { Container = DbContainer.Data, Direction = DbDirection.Read, DbType = 9, DataId = 0, ItemId = c, Flags = 0x1200 });
            if (c > 0) sb.Append(' ');
            sb.Append(c).Append('=');
            sb.Append(v != null ? (v.IsString ? v.Str : v.Num.ToString()) : "null");
        }
        return sb.ToString();
    }

    public string MapPath(int mapId) =>
        DatabaseStore?.ReadText(DbContainer.Sys, 0, mapId, 0) ?? "";

    /// <summary>Seeds battle fixture cells into <paramref name="store"/> for test harnesses only.</summary>
    internal static int SeedBattleDatabase(GameDatabase store, int partyCount = 1, int enemyCount = 1)
    {
        var cells = new List<LegacySaveImporter.DatabaseCell>
        {
            new() { Type = 18, Row = 4, Column = 0, Value = partyCount },
            new() { Type = 18, Row = 69, Column = 0, Value = enemyCount },
        };
        int[] commandSlots = [3, 4, 6, 7, 0, 0, 0, 0];
        for (int i = 0; i < commandSlots.Length; i++)
            cells.Add(new LegacySaveImporter.DatabaseCell { Type = 0, Row = 12, Column = 47 + i, Value = commandSlots[i] });
        int[] leaderStats = [100, 100, 50, 50, 20, 15, 10, 30, 30, 20, 10, 10];
        int[] leaderColumns = [20, 21, 22, 23, 24, 25, 26, 27, 28, 9, 10, 4];
        for (int i = 0; i < leaderStats.Length; i++)
            cells.Add(new LegacySaveImporter.DatabaseCell { Type = 0, Row = 12, Column = leaderColumns[i], Value = leaderStats[i] });
        cells.Add(new LegacySaveImporter.DatabaseCell { Type = 7, Row = 0, Column = 0, Value = 1 });
        cells.Add(new LegacySaveImporter.DatabaseCell { Type = 8, Row = 0, Column = 0, Value = 1 });
        cells.Add(new LegacySaveImporter.DatabaseCell { Type = 8, Row = 1, Column = 0, Value = 1 });
        cells.Add(new LegacySaveImporter.DatabaseCell { Type = 8, Row = 2, Column = 0, Value = 1 });

        string[] labels = ["蓄力", "防御", "强斩", "反击", "普通攻击", "普通攻击", "普通攻击", "普通攻击"];
        var textCells = new List<LegacySaveImporter.DatabaseTextCell>(labels.Length);
        for (int row = 0; row < labels.Length; row++)
            textCells.Add(new LegacySaveImporter.DatabaseTextCell { Type = 19, Row = row, Column = 0, Value = labels[row] });

        return store.ApplySavedCells(cells) + store.ApplySavedTextCells(textCells);
    }

    /// <summary>Battle data precondition; tests call this, the game never does.</summary>
    public int SeedBattle(int partyCount = 1, int enemyCount = 1) =>
        DatabaseStore == null ? 0 : SeedBattleDatabase(DatabaseStore, partyCount, enemyCount);

    public void Teleport(int target, int map, int x, int y, int options)
    {
        InvalidateBridgedPictureCache();
        InvalidatePictureStateCache();
        EmitSignal(SignalName.TeleportRequested, target, map, x, y, options);
    }

    public void Transition(int kind, int flags)
    {
        InvalidateBridgedPictureCache();
        InvalidatePictureStateCache();
        EmitSignal(SignalName.TransitionRequested, kind, flags);
    }

    /// <summary><see cref="GameSession"/> owns slot files, so 220/221/222 route through
    /// this hook instead of a second copy of the format.</summary>
    public Func<SaveOp, int?>? SaveLoadHandler { get; set; }

    /// <summary>220/221/222: null means the VM stores nothing back into a variable.</summary>
    public int? SaveLoad(SaveOp op) => SaveLoadHandler?.Invoke(op);

    /// <summary>151 ChangeColor: the argument is a palette index, so the colour layer maps it.</summary>
    public void ChangeColor(int color, int frames)
    {
        InvalidateBridgedPictureCache();
        InvalidatePictureStateCache();
        EmitSignal(SignalName.ColorChangeRequested, color, frames);
    }

    /// <summary>174 ReturnToTitle: the VM unwinds its instances; the view restarts the title.</summary>
    public void ReturnToTitle() => EmitSignal(SignalName.ReturnToTitleRequested);

    /// <summary>175 EndGame: the VM already cleared its instances, so the view only quits.</summary>
    public void EndGame() => EmitSignal(SignalName.EndGameRequested);

    /// <summary>Opcode 124: PictureStage owns real geometry and answers fields 8/9 even
    /// for absent pictures.</summary>
    public int? PictureState(int number, int field)
    {
        if (_insideStepFrame && _hasPictureStateSnapshot)
        {
            if (_snapshotPointerX != PointerX || _snapshotPointerY != PointerY)
                InvalidatePictureStateCache();
            else if (!_dirtySnapshotSlots.Contains(number))
            {
                bool exists = _pictureStateSnapshot.TryGetValue(number, out int status);
                if (field == 9) return exists ? 1 : 0;
                if (field == 8)
                {
                    if (!exists) return -1;
                    if (status == 0) return 0;
                    _snapshotPolledSlots.Add(number);
                    if (status != 2) return 0;
                    _snapshotHitMatch = true;
                    return 1;
                }
                if (!exists && field is >= 0 and <= 5 or 10) return null;
            }
        }
        if (_pictureStateTarget == null || !GodotObject.IsInstanceValid(_pictureStateTarget)) return null;
        bool useCache = _insideStepFrame && (uint)field <= 0xFFu;
        long cacheKey = ((long)number << 8) | ((uint)field & 0xFFu);
        if (useCache)
        {
            if (!_pictureStateCacheHasPointer
                || _pictureStateCachePointerX != PointerX
                || _pictureStateCachePointerY != PointerY)
            {
                _pictureStateFrameCache.Clear();
                _pictureStateCachePointerX = PointerX;
                _pictureStateCachePointerY = PointerY;
                _pictureStateCacheHasPointer = true;
            }
            else if (_pictureStateFrameCache.TryGetValue(cacheKey, out int cached))
            {
                return cached == int.MinValue ? null : cached;
            }
        }
        try
        {
            Variant answer = _pictureStateTarget.Call(_pictureStateMethod, number, field, new Vector2(PointerX, PointerY));
            int? resolved = answer.VariantType == Variant.Type.Int ? answer.AsInt32() : null;
            if (useCache)
            {
                _pictureStateFrameCache[cacheKey] = resolved ?? int.MinValue;
            }
            return resolved;
        }
        catch (Exception ex)
        {
            GD.PushError($"[VmController] PictureState callback failed: {PathRedactor.Redact(ex.Message)}");
            return null;
        }
    }

    /// <summary>Opcode 124 0x1000/0x1200: target -2 is the party leader; positive targets
    /// address map events.</summary>
    public int? CharacterState(int target, int field)
    {
        const int tilePx = 16;
        if (target == -2)
        {
            return field switch
            {
                0 => LeaderX,
                1 => LeaderY,
                2 => LeaderX * 2,
                3 => LeaderY * 2,
                4 => 0,
                5 => LeaderFacing,
                6 or 8 => LeaderX * tilePx + tilePx / 2,
                7 or 9 => (LeaderY + 1) * tilePx,
                10 => -1,
                _ => null,
            };
        }
        if (target < 0) return null;
        var ev = Map?.Find(target);
        if (ev == null) return null;
        int direction = ev.Active is int page && page >= 0 && page < ev.Def.Pages.Count
            ? ev.Def.Pages[page].Direction
            : 2;
        return field switch
        {
            0 => ev.Def.X,
            1 => ev.Def.Y,
            2 => ev.Def.X * 2,
            3 => ev.Def.Y * 2,
            4 => 0,
            5 => direction,
            6 or 8 => ev.Def.X * tilePx + tilePx / 2,
            7 or 9 => (ev.Def.Y + 1) * tilePx,
            10 => ev.Def.Id,
            _ => null,
        };
    }

    /// <summary>Opcode 124 0x3000 tri-state: 0=up, 1=held, 2=went down this frame.
    /// Fields 7/8/9 are left/right/middle, each with a one-frame edge latch.</summary>
    public int? EngineState(int field)
    {
        bool firstPressObservation = field == 7 && _pointerPressFrame && !_pointerPressSeen;
        if (firstPressObservation) _pointerPressSeen = true;
        // Consume touch OK/Cancel pulses only after held (1) is observed so picture menus
        // polling EngineState(7/8) == 1 (CE245/CE251/CE310/CE346) see 2 -> 1 -> 0.
        if (field == 7 && _pointerPressed && !_pointerPressFrame) _okConsumedThisFrame = true;
        if (field == 8)
        {
            if (_rightPressFrame && !_rightPressSeen) _rightPressSeen = true;
            if (_rightPressed && !_rightPressFrame) _cancelConsumedThisFrame = true;
        }
        int? result = field switch
        {
            // game.rs 6898-6900: the static map id and BGM id are 0 and -1.
            0 => 0,
            1 => -1,
            7 => TriState(_pointerPressed, _pointerPressFrame),
            8 => TriState(_rightPressed, _rightPressFrame),
            9 => TriState(_middlePressed, _middlePressFrame),
            10 => _wheelDelta,
            11 => (int)_pointerDeltaX,
            12 => (int)_pointerDeltaY,
            20 => (int)PointerX,
            21 => (int)PointerY,
            // Unknown fields have no answer (game.rs returns None), so 124 must not
            // store a fabricated 0; field 18 in particular falls through to EventVm.
            _ => null,
        };
        if (firstPressObservation) EmitSignal(SignalName.PointerPressObserved);
        return result;
    }

    private static int TriState(bool held, bool pressedThisFrame) => pressedThisFrame ? 2 : (held ? 1 : 0);

    public int KeyCode(uint mask) => KeyCodeAuto(mask, 0);

    public void Effect(int kind, int duration, int[] args)
    {
        InvalidateBridgedEffect(args);
        InvalidatePictureStateCache();
        EmitSignal(SignalName.EffectRequested, kind, duration, args);
    }

    public void ProFeature(int kind, int milliseconds) => ProFeature(kind, milliseconds, "");

    public void ProFeature(int kind, int milliseconds, string path) =>
        EmitSignal(SignalName.ProFeatureRequested, kind, milliseconds, path ?? "");

    private string? _cachedPackageRoot;

    public bool FileExists(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (path.IndexOf('\r') >= 0 || path.IndexOf('\n') >= 0 || path.IndexOf('\0') >= 0) return false;
        string raw = path.Replace('\\', '/').Trim();
        if (raw.StartsWith('/') || raw.Contains(':')) return false;
        if (Path.IsPathRooted(raw)) return false;

        string[] parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var segments = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            if (part == ".") continue;
            if (part == "..") return false;
            segments.Add(part);
        }
        if (segments.Count == 0) return false;

        string relPath = Path.Combine(segments.ToArray());
        if (segments[0].Equals("save", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrEmpty(SaveDirectory))
        {
            if (segments.Count == 1)
                return Directory.Exists(SaveDirectory);
            string saveSubRel = Path.Combine(segments.GetRange(1, segments.Count - 1).ToArray());
            if (ExistsWithinRoot(SaveDirectory, saveSubRel, allowDirectory: true)) return true;
            if (ExistsWithinRoot(SaveDirectory, relPath, allowDirectory: true)) return true;
            if (segments.Count == 2 && ExistsInSaveDirectoryCaseInsensitive(SaveDirectory, segments[1])) return true;
        }

        if (ModVfs != null && ModVfs.FileOrDirExists(raw)) return true;

        bool hasDataPrefix = segments[0].Equals("data", StringComparison.OrdinalIgnoreCase);
        string[] strippedSegs = hasDataPrefix && segments.Count > 1
            ? segments.GetRange(1, segments.Count - 1).ToArray()
            : segments.ToArray();
        string logicalSlash = string.Join('/', strippedSegs);

        if (MediaPak != null && MediaPak.IsOpen && logicalSlash.Length > 0)
        {
            if (MediaPak.Has(logicalSlash) || MediaPak.HasDir(logicalSlash))
                return true;
        }

        if (_virtualGameData.Exists(raw))
            return true;

        if (!string.IsNullOrEmpty(AssetRoot) && strippedSegs.Length > 0)
        {
            if (ExistsSegmentsWithinRoot(AssetRoot, strippedSegs, allowDirectory: true))
                return true;
        }

        string pkgRoot = GetCachedPackageRoot();
        if (!string.IsNullOrEmpty(pkgRoot))
        {
            if (ExistsSegmentsWithinRoot(pkgRoot, segments.ToArray(), allowDirectory: true))
                return true;
            if (strippedSegs.Length > 0)
            {
                string workAll = Path.Combine(pkgRoot, "work", "all");
                if (Directory.Exists(workAll) && ExistsSegmentsWithinRoot(workAll, strippedSegs, allowDirectory: true))
                    return true;
            }
        }
        return false;
    }

    private const long MaxTextReadBytes = 2L * 1024L * 1024L;

    public string? ReadTextFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        for (int i = 0; i < path.Length; i++)
        {
            char c = path[i];
            if (c == '\r' || c == '\n' || c == '\0' || c < 0x20) return null;
        }

        string raw = path.Replace('\\', '/').Trim();
        if (raw.StartsWith('/') || raw.Contains(':') || Path.IsPathRooted(raw)) return null;
        string[] parts = raw.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var segments = new List<string>(parts.Length);
        foreach (string part in parts)
        {
            if (part == ".") continue;
            if (part == "..") return null;
            segments.Add(part);
        }
        if (segments.Count == 0) return null;

        bool hasDataPrefix = segments[0].Equals("data", StringComparison.OrdinalIgnoreCase);
        string[] strippedSegs = hasDataPrefix && segments.Count > 1
            ? segments.GetRange(1, segments.Count - 1).ToArray()
            : segments.ToArray();
        string logicalSlash = string.Join('/', strippedSegs);

        if (!IsAllowedTextReadExtension(strippedSegs)) return null;

        if (ModVfs != null)
        {
            string? fromMod = ModVfs.ReadTextFile(raw, MaxTextReadBytes);
            if (fromMod != null) return fromMod;
        }

        if (MediaPak != null && MediaPak.IsOpen && logicalSlash.Length > 0 && MediaPak.Has(logicalSlash))
        {
            byte[]? pakBytes = MediaPak.Read(logicalSlash);
            if (pakBytes != null && pakBytes.Length <= MaxTextReadBytes) return ModVfs.DecodeTextBytes(pakBytes);
        }

        if (!string.IsNullOrEmpty(AssetRoot) && strippedSegs.Length > 0)
        {
            string? resolved = ResolveFilePathWithinRoot(AssetRoot, strippedSegs);
            if (resolved != null) return ReadSmallTextFile(resolved);
        }

        string pkgRoot = GetCachedPackageRoot();
        if (!string.IsNullOrEmpty(pkgRoot))
        {
            if (IsAllowedPackageSubdirForTextRead(segments))
            {
                string? direct = ResolveFilePathWithinRoot(pkgRoot, segments.ToArray());
                if (direct != null) return ReadSmallTextFile(direct);
            }
            if (strippedSegs.Length > 0)
            {
                string workAll = Path.Combine(pkgRoot, "work", "all");
                if (Directory.Exists(workAll))
                {
                    string? inWorkAll = ResolveFilePathWithinRoot(workAll, strippedSegs);
                    if (inWorkAll != null) return ReadSmallTextFile(inWorkAll);
                }
            }
        }
        return null;
    }

    private static readonly HashSet<string> AllowedTextReadExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".ini", ".cfg", ".csv", ".tsv", ".lang", ".json",
    };

    private static readonly HashSet<string> AllowedPackageTextTopDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "data", "game_data", "basicdata", "mapdata", "picture", "charachip", "mapchip",
        "systemfile", "dlc_data", "korean", "english", "chinese", "japanese", "text", "lang", "locale", "story",
    };

    private static bool IsAllowedTextReadExtension(string[] segments)
    {
        if (segments.Length == 0) return false;
        string ext = Path.GetExtension(segments[^1]);
        return !string.IsNullOrEmpty(ext) && AllowedTextReadExtensions.Contains(ext);
    }

    private static bool IsAllowedPackageSubdirForTextRead(List<string> segments)
    {
        return segments.Count >= 2 && AllowedPackageTextTopDirs.Contains(segments[0]);
    }

    private static string? ReadSmallTextFile(string filePath)
    {
        try
        {
            byte[] buf = RegularFileIo.ReadAllBytesBounded(filePath, MaxTextReadBytes);
            return ModVfs.DecodeTextBytes(buf);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private string GetCachedPackageRoot()
    {
        if (_cachedPackageRoot != null)
            return _cachedPackageRoot;
        string root = AppPaths.PackageRoot();
        if (!string.IsNullOrEmpty(root))
            _cachedPackageRoot = root;
        return root;
    }

    private static bool ExistsInSaveDirectoryCaseInsensitive(string saveDir, string fileName)
    {
        if (string.IsNullOrEmpty(fileName) || !Directory.Exists(saveDir)) return false;
        try
        {
            string? jsonName = fileName.EndsWith(".sav", StringComparison.OrdinalIgnoreCase)
                ? Path.ChangeExtension(fileName, ".json")
                : null;
            string? jsonBakName = jsonName != null ? jsonName + ".bak" : null;

            string lowerFileName = fileName.ToLowerInvariant();
            if (!string.Equals(lowerFileName, fileName, StringComparison.Ordinal)
                && ExistsWithinRoot(saveDir, lowerFileName))
            {
                return true;
            }
            if (jsonName != null)
            {
                if (ExistsWithinRoot(saveDir, jsonName) || ExistsWithinRoot(saveDir, jsonBakName!))
                    return true;
                string lowerJson = jsonName.ToLowerInvariant();
                if (!string.Equals(lowerJson, jsonName, StringComparison.Ordinal)
                    && (ExistsWithinRoot(saveDir, lowerJson) || ExistsWithinRoot(saveDir, lowerJson + ".bak")))
                {
                    return true;
                }
            }

            if (OperatingSystem.IsWindows())
                return false;

            foreach (string existing in Directory.EnumerateFiles(saveDir))
            {
                string existingName = Path.GetFileName(existing);
                bool matched = string.Equals(existingName, fileName, StringComparison.OrdinalIgnoreCase)
                    || (jsonName != null && (string.Equals(existingName, jsonName, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(existingName, jsonBakName, StringComparison.OrdinalIgnoreCase)));
                if (!matched)
                    continue;
                if ((File.GetAttributes(existing) & FileAttributes.ReparsePoint) != 0)
                    continue;
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
        return false;
    }

    private static bool HasReparsePointInChain(string fullRoot, string fullTarget)
    {
        string normRoot = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        string? cur = fullTarget.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        while (!string.IsNullOrEmpty(cur) && !string.Equals(cur, normRoot, cmp))
        {
            try
            {
                if (File.Exists(cur) || Directory.Exists(cur))
                {
                    if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0)
                        return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return true;
            }
            string? parent = Path.GetDirectoryName(cur);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, cur, cmp))
                break;
            cur = parent.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        return false;
    }

    private static bool ExistsWithinRoot(string rootDir, string relPath, bool allowDirectory = false)
    {
        try
        {
            string fullRoot = Path.GetFullPath(rootDir);
            string fullTarget = Path.GetFullPath(Path.Combine(fullRoot, relPath));
            string rootWithSep = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            StringComparison cmp = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!fullTarget.StartsWith(rootWithSep, cmp))
                return false;
            if (!(File.Exists(fullTarget) || (allowDirectory && Directory.Exists(fullTarget))))
                return false;
            return !HasReparsePointInChain(fullRoot, fullTarget);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static bool ExistsSegmentsWithinRoot(string rootDir, string[] segments, bool allowDirectory)
    {
        if (segments.Length == 0 || !Directory.Exists(rootDir)) return false;
        string relPath = Path.Combine(segments);
        if (ExistsWithinRoot(rootDir, relPath, allowDirectory)) return true;
        if (OperatingSystem.IsWindows()) return false;
        return ResolvePathCaseInsensitive(rootDir, segments, allowDirectory) != null;
    }

    private static string? ResolveFilePathWithinRoot(string rootDir, string[] segments)
    {
        if (segments.Length == 0 || !Directory.Exists(rootDir)) return null;
        try
        {
            string fullRoot = Path.GetFullPath(rootDir);
            string fullTarget = Path.GetFullPath(Path.Combine(fullRoot, Path.Combine(segments)));
            string rootWithSep = fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            StringComparison cmp = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (fullTarget.StartsWith(rootWithSep, cmp) && File.Exists(fullTarget) && !HasReparsePointInChain(fullRoot, fullTarget))
                return fullTarget;
            if (!OperatingSystem.IsWindows())
                return ResolvePathCaseInsensitive(fullRoot, segments, allowDirectory: false);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
        }
        return null;
    }

    private static string? ResolvePathCaseInsensitive(string fullRoot, string[] segments, bool allowDirectory)
    {
        string current = fullRoot;
        try
        {
            for (int i = 0; i < segments.Length; i++)
            {
                bool isLast = i == segments.Length - 1;
                string seg = segments[i];
                string direct = Path.Combine(current, seg);
                if (isLast)
                {
                    if ((File.Exists(direct) || (allowDirectory && Directory.Exists(direct)))
                        && !HasReparsePointInChain(fullRoot, direct))
                    {
                        return direct;
                    }
                    foreach (string cand in Directory.EnumerateFileSystemEntries(current))
                    {
                        if (!string.Equals(Path.GetFileName(cand), seg, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if ((File.Exists(cand) || (allowDirectory && Directory.Exists(cand)))
                            && !HasReparsePointInChain(fullRoot, cand))
                        {
                            return cand;
                        }
                    }
                    return null;
                }
                if (Directory.Exists(direct))
                {
                    if ((File.GetAttributes(direct) & FileAttributes.ReparsePoint) != 0)
                        return null;
                    current = direct;
                    continue;
                }
                string? nextDir = null;
                foreach (string cand in Directory.EnumerateDirectories(current))
                {
                    if (string.Equals(Path.GetFileName(cand), seg, StringComparison.OrdinalIgnoreCase))
                    {
                        if ((File.GetAttributes(cand) & FileAttributes.ReparsePoint) != 0)
                            return null;
                        nextDir = cand;
                        break;
                    }
                }
                if (nextDir == null) return null;
                current = nextDir;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        return null;
    }

    public void EventEntered(int eventId, bool isRoot) => EmitSignal(SignalName.ForegroundEventEntered, eventId, isRoot);

    public void Reserve(int target) => Reserve(target, Array.Empty<int>(), Array.Empty<string>());

    private const int MaxReservedEvents = 64;

    /// <summary>Opcode 211: queue one common event; the frame scheduler fires it when idle.</summary>
    public void Reserve(int target, int[] args, string[] strings)
    {
        if (_reservedEvents.Count >= MaxReservedEvents)
        {
            GD.PushError($"[VmController] 211 Reserve queue full ({MaxReservedEvents}), dropping event {target}");
            return;
        }
        _reservedEvents.Enqueue((target, args ?? Array.Empty<int>(), strings ?? Array.Empty<string>()));
    }

    public void Log(string message)
    {
        GD.Print($"[EventVm Log] {message}");
    }
}
