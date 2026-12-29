// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Geoprocessing.Abstractions;
using Honua.Core.Features.Geoprocessing.Raster;

namespace Honua.Core.Features.Raster.Domain;

public static class StagedRasterImportConstants
{
    public const string ProcessId = "import.raster-staged";
    public const string OutputName = "raster";
    public const string PostgisTarget = "postgis";
    public const string CogCatalogTarget = "cog-catalog";
    public const int MaxSidecarBytes = 64 * 1024;

    public const string ParamLayerId = "honua.raster_import.layer_id";
    public const string ParamName = "honua.raster_import.name";
    public const string ParamDescription = "honua.raster_import.description";
    public const string ParamAcquisitionDate = "honua.raster_import.acquisition_date";
    public const string ParamSrid = "honua.raster_import.srid";
    public const string ParamNoData = "honua.raster_import.nodata";
    public const string ParamOverviewFactors = "honua.raster_import.overview_factors";
    public const string ParamTileZoomLevels = "honua.raster_import.tile_zoom_levels";
    public const string ParamTarget = "honua.raster_import.target";
    public const string ParamStagedUploadReference = "honua.raster_import.staged_upload_reference";
    public const string ParamStagedUploadOwner = "honua.raster_import.staged_upload_owner";
    public const string ParamStagedUploadHolderId = "honua.raster_import.staged_upload_holder_id";
    public const string ParamWorldFileContent = "honua.geoprocessing.step.0.worldFileContent";
    public const string ParamPrjFileContent = "honua.geoprocessing.step.0.prjFileContent";
    public const string ParamStepSrid = "honua.geoprocessing.step.0.srid";
    public const string ParamStepNoData = "honua.geoprocessing.step.0.noData";
    public const string ParamStepOverviewFactors = "honua.geoprocessing.step.0.overviewFactors";
    public const string ParamSecondBandIsAlpha = "honua.raster_import.second_band_is_alpha";
    public const string ParamFourthBandIsAlpha = "honua.raster_import.fourth_band_is_alpha";

    public static readonly int[] DefaultOverviewFactors = [2, 4, 8, 16];
}

public enum StagedRasterImportErrorKind
{
    InvalidRequest,
    Forbidden,
    NotFound,
    Conflict,
    UnsupportedContent,
    TooLarge,
    ServiceUnavailable,
}

public sealed class StagedRasterImportException(
    StagedRasterImportErrorKind kind,
    string message,
    Exception? innerException = null) : Exception(message, innerException)
{
    public StagedRasterImportErrorKind Kind { get; } = kind;
}

public sealed record StagedRasterImportSubmitRequest
{
    public required int LayerId { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public DateTimeOffset? AcquisitionDate { get; init; }

    public string? StagedReference { get; init; }

    public int? SourceLayerId { get; init; }

    public long? SourceCogRasterId { get; init; }

    public int? Srid { get; init; }

    public double? NoData { get; init; }

    public int[]? OverviewFactors { get; init; }

    public int[]? TileZoomLevels { get; init; }

    public string? WorldFileContent { get; init; }

    public string? PrjFileContent { get; init; }

    public string Target { get; init; } = StagedRasterImportConstants.PostgisTarget;

    public string? IdempotencyKey { get; init; }

    public string? CallerOwner { get; init; }

    public string? TenantId { get; init; }
}

public sealed record StagedRasterImportStatusQuery(string JobId, string? TenantId);

public sealed record StagedRasterImportCancelRequest(string JobId, string? TenantId);

public sealed record StagedRasterImportJobStatus
{
    public required string JobId { get; init; }

    public required string Status { get; init; }

    public required string StatusUrl { get; init; }

    public required string CancelUrl { get; init; }

    public required int LayerId { get; init; }

    public required string Name { get; init; }

    public required string Target { get; init; }

    public string? Phase { get; init; }

    public double? PercentComplete { get; init; }

    public long? RasterId { get; init; }

    public int? Width { get; init; }

    public int? Height { get; init; }

    public int? BandCount { get; init; }

    public int? Srid { get; init; }

    public int? StatisticsBands { get; init; }

    public int[]? OverviewFactorsBuilt { get; init; }

    public int? TilesGenerated { get; init; }

    public string? Checksum { get; init; }

    public string? ErrorMessage { get; init; }

    public IReadOnlyList<string>? Warnings { get; init; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; init; }
}

public sealed record StagedRasterPostgisLoadRequest
{
    public required int LayerId { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    public DateTimeOffset? AcquisitionDate { get; init; }

    public required string SourceJobKey { get; init; }

    public required StagedObjectRasterOutputDescriptor Descriptor { get; init; }

    public required IGeoprocessingOutputObjectStore OutputStore { get; init; }

    public int? ExplicitSrid { get; init; }

    public double? ExplicitNoData { get; init; }

    public int[] OverviewFactors { get; init; } = [];

    public int[] TileZoomLevels { get; init; } = [];

    public bool SecondBandIsAlpha { get; init; }

    public bool FourthBandIsAlpha { get; init; }
}

public sealed record StagedRasterPostgisLoadResult
{
    public required long RasterId { get; init; }

    public required int LayerId { get; init; }

    public required int Width { get; init; }

    public required int Height { get; init; }

    public required int BandCount { get; init; }

    public int? Srid { get; init; }

    public required int StatisticsBands { get; init; }

    public required int[] OverviewFactorsBuilt { get; init; }

    public required int TilesGenerated { get; init; }

    public required bool AlreadyExisted { get; init; }

    public IReadOnlyList<string> Warnings { get; init; } = [];
}
