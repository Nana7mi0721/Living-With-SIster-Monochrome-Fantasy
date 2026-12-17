using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lwsmf.Presentation;

[JsonSerializable(typeof(ImportBatchFilePayload))]
[JsonSerializable(typeof(ImportBatchPayload))]
[JsonSerializable(typeof(List<ImportBatchPayload>))]
[JsonSerializable(typeof(PendingImportsIndex))]
[JsonSerializable(typeof(LanUploadResponseDto))]
[JsonSerializable(typeof(string))]
internal sealed partial class PresentationJsonContext : JsonSerializerContext
{
    internal static PresentationJsonContext SaveIndented { get; } = new(new JsonSerializerOptions
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });
}
