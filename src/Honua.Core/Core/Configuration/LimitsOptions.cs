using System.ComponentModel.DataAnnotations;
using Honua.Core.Features.Raster.Admission;

namespace Honua.Core.Configuration;

public class LimitsOptions
{
    public const string SectionName = "Limits";

    internal LimitsOptions WithQuery(QueryLimits query)
    {
        var limits = (LimitsOptions)MemberwiseClone();
        limits.Query = query;
        return limits;
    }

    [Range(1, 1000000)]
    public int MaxFeatures { get; set; } = 10000;

    [Range(1, long.MaxValue)]
    public long MaxUploadSizeBytes { get; set; } = 100 * 1024 * 1024; // 100MB

    [Range(1, 10000)]
    public int DefaultPageSize { get; set; } = 100;

    [Range(1, 10000)]
    public int MaxPageSize { get; set; } = 1000;

    public QueryLimits Query { get; set; } = new();

    public GeoParquetLimits GeoParquet { get; set; } = new();

    public GeometryLimits Geometry { get; set; } = new();

    public GeometryValidationOptions Validation { get; set; } = new();

    public EditLimits Edits { get; set; } = new();

    public AttachmentLimits Attachments { get; set; } = new();

    public TileLimits Tiles { get; set; } = new();

    public ConnectionLimits Connections { get; set; } = new();

    public ImportSizeLimits Imports { get; set; } = new();

    public AnalyticsLimits Analytics { get; set; } = new();

    public ElevationLimits Elevation { get; set; } = new();

    public RasterAdmissionOptions Raster { get; set; } = new();

    public HeavyWorkAdmissionOptions HeavyWork { get; set; } = new();

    public ReplicaLimits Replica { get; set; } = new();
}

public class ReplicaLimits
{
    // A backlog larger than this limit is delivered across change-generation windows, and a single committed generation is never split.
    [Range(100, 1000000)]
    public int MaxChangesPerLayer { get; set; } = 50000;
}

public class ElevationLimits
{
    [Range(2, 2000)]
    public int DefaultSampleCount { get; set; } = 100;

    [Range(2, 2000)]
    public int MaxSampleCount { get; set; } = 500;

    [Range(1, 500000)]
    public double MaxIntervalMeters { get; set; } = 50000;

    [Range(0.01, 1000000)]
    public double MinIntervalMeters { get; set; } = 1.0;
}

public class QueryLimits
{
    [Range(1, 100)]
    public int MaxSpatialOperations { get; set; } = 10;

    [Range(1, 20)]
    public int MaxJoins { get; set; } = 5;

    [Range(1, 50)]
    public int MaxFilterDepth { get; set; } = 10;

    [Range(0, int.MaxValue)]
    public int MaxOffset { get; set; } = 1000000;

    [Range(100, 10000)]
    public int MaxRecordCount { get; set; } = 10000;

    [Range(100, 10000)]
    public int DefaultRecordCount { get; set; } = 1000;

    internal QueryLimits WithMaxRecordCount(int maxRecordCount)
    {
        var limits = (QueryLimits)MemberwiseClone();
        limits.MaxRecordCount = maxRecordCount;
        limits.DefaultRecordCount = Math.Min(DefaultRecordCount, maxRecordCount);
        return limits;
    }

    // Ground area of a query geometry's envelope. Off (0) by default: zoomed-out maps of global layers
    // send whole-world envelopes, and record limits, paging and the query timeout already bound cost.
    [Range(0, 1000000000)]
    public double MaxBboxAreaSqKm { get; set; }

    [Range(100, 1000000)]
    public int MaxH3CellsPerQuery { get; set; } = 100000;

    public const int DefaultMaxMapLayersPerRequest = 50;

    [Range(1, 1000)]
    public int MaxMapLayersPerRequest { get; set; } = DefaultMaxMapLayersPerRequest;

    [Range(1, long.MaxValue)]
    public long MaxReadOnlyPayloadSize { get; set; } = 1_048_576; // 1MB

    public TimeSpan QueryTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

public class GeometryLimits
{
    [Range(1, 100000)]
    public int MaxVerticesPerGeometry { get; set; } = 50000;

    [Range(1, long.MaxValue)]
    public long MaxGeometrySize { get; set; } = 5242880; // 5MB

    [Range(1, 15)]
    public int MaxCoordinatePrecision { get; set; } = 8;

    // Segment pairs that may cross, counted before a Geometry Service operation nodes geometries
    // (overlay, union, cut, trim, generalization, repair, relation, offset); a quarter of it for
    // callers that are not signed in.
    [Range(1000d, 50000000d)]
    public long MaxOverlayCandidatePairs { get; set; } = 2000000;

    public double? SimplifyTolerance { get; set; }
}

public class EditLimits
{
    [Range(1, 10000)]
    public int MaxFeaturesPerEdit { get; set; } = 500;

    [Range(1, 10000)]
    public int MaxEditsPerTransaction { get; set; } = 2500;

    [Range(1, long.MaxValue)]
    public long MaxPayloadSize { get; set; } = 26214400; // 25MB
}

public class AttachmentLimits
{
    [Range(1, long.MaxValue)]
    public long MaxAttachmentSize { get; set; } = 5242880; // 5MB

    [Range(1, 100)]
    public int MaxAttachmentsPerFeature { get; set; } = 5;

    [Range(1, long.MaxValue)]
    public long MaxTotalAttachmentSize { get; set; } = 52428800; // 50MB

    // Text notes, CSV tallies and JSON payloads are ordinary field attachments.
    // FileUploadSecurity still scans .txt/.csv/.json uploads for script content after this check;
    // that scan is keyed on the file extension, not on the declared MIME type.
    public string AllowedMimeTypes { get; set; } = "image/*,application/pdf,text/plain,text/csv,application/json";
}

public class ConnectionLimits
{
    [Range(1, 1000)]
    public int MaxConcurrentQueries { get; set; } = 200;

    [Range(1, 1000)]
    public int MaxConnectionPoolSize { get; set; } = 200;

    [Range(0, 100)]
    public int MinConnectionPoolSize { get; set; } = 20;

    [Range(1, 3600)]
    public int ConnectionIdleLifetimeSeconds { get; set; } = 600;

    // Npgsql applies this lifetime when a connection leaves the pool, including a frozen Lambda sandbox, and an unset Lambda value stays under the proxy idle-client timeout.
    [Range(0, 86400)]
    public int ConnectionLifetimeSeconds { get; set; } = 3600;

    [Range(1, 3600)]
    public int ConnectionPruningIntervalSeconds { get; set; } = 10;

    // Seconds a source-bound read may reuse the pool built from a credential the key service
    // has just unwrapped, without asking the key service again. 0 unwraps for every read.
    // The window runs from the moment the key service was asked. After the key is disabled, a
    // new read can still start on a warm pool for up to this long; a read already waiting for a
    // connection, or a job already running, finishes with the credential it has.
    // Editing, rotating, deactivating or deleting the connection takes effect at once.
    [Range(0, 60)]
    public int CredentialUnwrapReuseSeconds { get; set; } = 5;

    [Range(1, 300)]
    public int CommandTimeoutSeconds { get; set; } = 30;

    [Range(1024, 1048576)]
    public int BufferSizeBytes { get; set; } = 32768;

    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(60);

    public string Multiplexing { get; set; } = "false";

    [Range(1, 300)]
    public int ConnectionAcquisitionTimeoutSeconds { get; set; } = 5;

    public bool AdaptiveConcurrencyEnabled { get; set; }

    // Refuse anonymous expensive reads with a retryable 503 while the query gate is under
    // pressure. Turn off only where queueing is wanted instead, for example behind an edge that
    // already admits traffic, or in a fixed-admission benchmark.
    public bool AnonymousPressureAdmissionEnabled { get; set; } = true;

    [Range(1, 1000)]
    public int AdaptiveConcurrencyMinQueries { get; set; } = 1;

    [Range(0, 1000)]
    public int AdaptiveConcurrencyInitialQueries { get; set; } = 0;

    [Range(0, 1000)]
    public int AdaptiveConcurrencyMaxQueries { get; set; } = 0;

    [Range(1, 60000)]
    public int AdaptiveConcurrencyTargetDurationMs { get; set; } = 100;

    [Range(0, 60000)]
    public int AdaptiveConcurrencyUpdateIntervalMs { get; set; } = 1000;

    public static readonly TimeSpan MinSessionTimeout = TimeSpan.FromSeconds(1);

    public static readonly TimeSpan MaxSessionTimeout = TimeSpan.FromHours(1);

    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan StatementTimeout { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan IdleInTransactionTimeout { get; set; } = TimeSpan.FromSeconds(60);

    // Maximum concurrent TCP/HTTP connections accepted by Kestrel (0 leaves connections unlimited).
    [Range(0, 1000000)]
    public long MaxConcurrentConnections { get; set; } = 1000;

    // Minimum request body transfer rate in bytes per second enforced by Kestrel after the grace period.
    [Range(1, 104857600)]
    public double MinRequestBodyBytesPerSecond { get; set; } = 1024;

    // Grace period in seconds before Kestrel enforces MinRequestBodyBytesPerSecond.
    [Range(1, 300)]
    public int MinRequestBodyGracePeriodSeconds { get; set; } = 5;

    // Maximum time in seconds Kestrel waits to receive complete request headers.
    [Range(1, 300)]
    public int RequestHeadersTimeoutSeconds { get; set; } = 15;
}
