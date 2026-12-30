using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lwsmf.Core;

[JsonSerializable(typeof(SaveState))]
[JsonSerializable(typeof(SaveBatchTransaction.SaveBatchJournal))]
[JsonSerializable(typeof(SaveLossManifest))]
[JsonSerializable(typeof(SaveProbeOutputDto))]
[JsonSerializable(typeof(SaveSlotSummaryDto))]
[JsonSerializable(typeof(List<SaveSlotSummaryDto>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(IReadOnlyList<SavedPicture>))]
[JsonSerializable(typeof(List<SavedPicture>))]
[JsonSerializable(typeof(IReadOnlyList<SavedAudio>))]
[JsonSerializable(typeof(List<SavedAudio>))]
[JsonSerializable(typeof(GameDatabase.RootDto))]
[JsonSerializable(typeof(LegacySaveImporter.ImportReport))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(LanPeerBeaconDto))]
[JsonSerializable(typeof(LanPeerMetaDto))]
[JsonSerializable(typeof(LanPeerModItemDto))]
[JsonSerializable(typeof(LanPeerModListDto))]
[JsonSerializable(typeof(ModEntryDto))]
[JsonSerializable(typeof(List<ModEntryDto>))]
[JsonSerializable(typeof(ModConfigFileDto))]
internal sealed partial class LwsmfJsonContext : JsonSerializerContext
{
    internal static LwsmfJsonContext SaveIndented { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    internal static LwsmfJsonContext Indented { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true
    });
}
