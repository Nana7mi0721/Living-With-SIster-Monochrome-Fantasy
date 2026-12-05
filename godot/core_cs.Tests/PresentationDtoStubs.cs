using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Lwsmf.Presentation;

// Minimal DTO shapes required by LwsmfJsonContext. The full Godot-side implementations are
// compiled into Lwsmf.csproj; the pure core test project only needs source-gen metadata.
public sealed class ImportBatchFilePayload
{
    [JsonPropertyName("staging_path")] public string StagingPath { get; set; } = "";
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("size_bytes")] public long SizeBytes { get; set; }
}

public sealed class ImportBatchPayload
{
    [JsonPropertyName("schema_version")] public int SchemaVersion { get; set; }
    [JsonPropertyName("batch_id")] public string BatchId { get; set; } = "";
    [JsonPropertyName("files")] public List<ImportBatchFilePayload> Files { get; set; } = new();
    [JsonPropertyName("warnings")] public List<string> Warnings { get; set; } = new();
}

public sealed class PendingImportsIndex
{
    [JsonPropertyName("schema_version")] public int SchemaVersion { get; set; }
    [JsonPropertyName("batches")] public List<ImportBatchPayload> Batches { get; set; } = new();
}

public sealed class LanUploadResponseDto
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("error")] public string Error { get; set; } = "";
}
