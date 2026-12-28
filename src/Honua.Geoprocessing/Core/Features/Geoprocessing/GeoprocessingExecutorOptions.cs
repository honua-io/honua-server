// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.ComponentModel.DataAnnotations;

namespace Honua.Geoprocessing;

internal sealed class GeoprocessingExecutorOptions
{
    public const string SectionName = "Geoprocessing:Executors";

    // An artifact over this ceiling fails the job and is never truncated.
    [Range(1024, 1024L * 1024L * 1024L, ErrorMessage = "MaxArtifactBytes must be between 1 KiB and 1 GiB")]
    public long MaxArtifactBytes { get; set; } = 50L * 1024L * 1024L;

    [Range(1, 3600)]
    public int MaxLayerExecutionSeconds { get; set; } = 300;

    [Range(1, 1_000_000)]
    public int MaxLayerVertices { get; set; } = 500_000;

    [Range(1, 1_000_000_000)]
    public long MaxTopologyWork { get; set; } = 100_000_000;

    // The ceiling stays small so neither the web heap nor the durable job store becomes part of the raster data plane.
    [Range(1024, 64 * 1024, ErrorMessage = "MaxInlineRasterSourceBytes must be between 1 KiB and 64 KiB")]
    public int MaxInlineRasterSourceBytes { get; set; } = 64 * 1024;

    [Range(1, 32, ErrorMessage = "MaxRasterSourcesPerPlan must be between 1 and 32")]
    public int MaxRasterSourcesPerPlan { get; set; } = 32;

    [Range(1, 64, ErrorMessage = "MaxRasterSourceParameterNameLength must be between 1 and 64")]
    public int MaxRasterSourceParameterNameLength { get; set; } = 64;

    [Range(4096, 256 * 1024, ErrorMessage = "MaxRasterSourceSerializedBytesPerPlan must be between 4 KiB and 256 KiB")]
    public int MaxRasterSourceSerializedBytesPerPlan { get; set; } = 256 * 1024;

    // Second segment is a fixed relative literal, so it can never be
    // rooted and silently discard Path.GetTempPath().
    public string OutputRootDirectory { get; set; } =
        Path.Join(Path.GetTempPath(), "honua-geoprocessing-outputs");

    // sourcePath must resolve under this root so a job cannot traverse outside the staging directory.
    // Second segment is a fixed relative literal, so it can never be
    // rooted and silently discard Path.GetTempPath().
    public string ImportStagingDirectory { get; set; } =
        Path.Join(Path.GetTempPath(), "honua-import-staging");

    public TimeSpan ResultRetention { get; set; } = TimeSpan.FromDays(7);

    // A spilled stream is read incrementally but still loaded in one transactional batch, so the feature count needs its own cap.
    [Range(1, int.MaxValue, ErrorMessage = "MaxSinkFeatureCount must be a positive integer")]
    public int MaxSinkFeatureCount { get; set; } = 2_000_000;

    [Range(64L * 1024L, 1024L * 1024L * 1024L * 1024L,
        ErrorMessage = "MaxScratchDiskBytesPerWorker must be between 64 KiB and 1 TiB")]
    public long MaxScratchDiskBytesPerWorker { get; set; } = 1024L * 1024L * 1024L;

    [Range(64L * 1024L, 1024L * 1024L * 1024L * 1024L,
        ErrorMessage = "MaxScratchDiskBytesPerJob must be between 64 KiB and 1 TiB")]
    public long MaxScratchDiskBytesPerJob { get; set; } = 512L * 1024L * 1024L;

    [Range(1024L, Execution.DurableFeatureStream.MaximumBytes,
        ErrorMessage = "MaxStreamBytes must be between 1 KiB and 256 MiB")]
    public long MaxStreamBytes { get; set; } = Execution.DurableFeatureStream.MaximumBytes;

    [Range(1024, Execution.DurableFeatureStream.MaximumLineBytes,
        ErrorMessage = "MaxStreamRowBytes must be between 1 KiB and 8 MiB")]
    public int MaxStreamRowBytes { get; set; } = Execution.DurableFeatureStream.MaximumLineBytes;

    [Range(1, 65_536, ErrorMessage = "MaxStreamBufferFeatures must be between 1 and 65536")]
    public int MaxStreamBufferFeatures { get; set; } = 256;

    [Range(1, 10_000_000, ErrorMessage = "MaxBoundedMaterializationFeatures must be between 1 and 10000000")]
    public int MaxBoundedMaterializationFeatures { get; set; } = 500_000;

    [Range(1024L, 1024L * 1024L * 1024L,
        ErrorMessage = "MaxBoundedMaterializationBytes must be between 1 KiB and 1 GiB")]
    public long MaxBoundedMaterializationBytes { get; set; } = 128L * 1024L * 1024L;
}
