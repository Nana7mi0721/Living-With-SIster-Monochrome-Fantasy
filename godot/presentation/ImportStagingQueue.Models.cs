using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;

namespace Lwsmf.Presentation;

public sealed class ImportBatchFilePayload
{
    [JsonPropertyName("staging_path")]
    public string StagingPath { get; set; } = "";

    [JsonPropertyName("display_name")]
    public string DisplayName { get; set; } = "";

    [JsonPropertyName("declared_mime")]
    public string DeclaredMime { get; set; } = "application/octet-stream";

    [JsonPropertyName("detected_magic")]
    public string DetectedMagic { get; set; } = "unknown";

    [JsonPropertyName("size_bytes")]
    public long SizeBytes { get; set; }

    [JsonPropertyName("sha256")]
    public string Sha256 { get; set; } = "";
}

public sealed class ImportBatchPayload
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = ImportStagingQueue.CurrentSchemaVersion;

    [JsonPropertyName("batch_id")]
    public string BatchId { get; set; } = "";

    [JsonPropertyName("source")]
    public string Source { get; set; } = "";

    [JsonPropertyName("timestamp_utc_ms")]
    public long TimestampUtcMs { get; set; }

    [JsonPropertyName("files")]
    public List<ImportBatchFilePayload> Files { get; set; } = new();

    [JsonPropertyName("warnings")]
    public List<string> Warnings { get; set; } = new();
}

public sealed class PendingImportsIndex
{
    [JsonPropertyName("schema_version")]
    public int SchemaVersion { get; set; } = ImportStagingQueue.CurrentSchemaVersion;

    [JsonRequired, JsonPropertyName("batches")]
    public List<ImportBatchPayload> Batches { get; set; } = new();
}

public enum StagingFailureKind
{
    None = 0,
    InvalidInput = 1,
    BatchLimitExceeded = 2,
    TotalQuotaExceeded = 3,
    InsufficientDiskSpace = 4,
    FileTooLarge = 5,
    IoError = 6,
}

public readonly record struct StagingOperationResult(
    bool Ok,
    StagingFailureKind FailureKind,
    string Error,
    ImportBatchFilePayload? StagedFile = null,
    string StagingPath = "")
{
    public int RecommendedHttpStatus => FailureKind switch
    {
        StagingFailureKind.FileTooLarge => 413,
        StagingFailureKind.TotalQuotaExceeded
            or StagingFailureKind.BatchLimitExceeded
            or StagingFailureKind.InsufficientDiskSpace => 507,
        StagingFailureKind.IoError => 500,
        StagingFailureKind.None => 200,
        _ => 400,
    };

    public string RecommendedHttpReason => RecommendedHttpStatus switch
    {
        413 => "Content Too Large",
        507 => "Insufficient Storage",
        500 => "Internal Server Error",
        200 => "OK",
        _ => "Bad Request",
    };
}

public sealed class StagingBatchLease : IDisposable
{
    private readonly string _canonicalRoot;
    private readonly string _batchId;
    private int _disposed;

    internal StagingBatchLease(string canonicalRoot, string batchId)
    {
        _canonicalRoot = canonicalRoot;
        _batchId = batchId;
    }

    public string BatchId => _batchId;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            ImportStagingQueue.ReleaseBatchLease(_canonicalRoot, _batchId);
        }
    }
}

public partial class ImportStagingQueue
{
    private sealed class BatchLeaseState
    {
        public readonly string BatchId;
        public int RefCount;
        public long PreExistingBatchBytes;
        public long StagedBytes;
        public long ReservedBytes;
        public bool Committed;

        public BatchLeaseState(string batchId)
        {
            BatchId = batchId;
        }
    }

    private sealed class RootLedgerState
    {
        public readonly Dictionary<string, BatchLeaseState> ActiveLeases = new(RootLedgers.Comparer);
        public readonly HashSet<string> DeletingBatchIds = new(RootLedgers.Comparer);
        public bool IndexRecoveryPending;
        public long NonLeasedUsedBytes;
        public bool BaselineDirty = true;
    }

    private sealed class StageStreamContext
    {
        public string CanonicalRoot = "";
        public string SafeBatchId = "";
        public string SafeName = "";
        public string BatchDir = "";
        public string TargetPath = "";
        public bool CreatedBatchDir;
        public long EffectiveMaxZipBytes;
        public long FloorBytes;
        public long ReservedByStream;
        public StagingBatchLease? Lease;
    }
}
