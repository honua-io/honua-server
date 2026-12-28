// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Multidimensional.Domain;
using Honua.Server.Features.Protocols.Coverages.Multidimensional.Models;

namespace Honua.Server.Features.Protocols.Coverages.Multidimensional;

internal static class MultidimensionalScanDocumentBuilder
{
    public static MultidimensionalScanDocument? BuildDocument(MultidimensionalCoverageMetadata? metadata)
    {
        if (metadata is null || metadata.Variables.Count == 0)
        {
            return null;
        }

        var omissions = CollectHeaderOmissions(metadata);
        var variables = metadata.Variables.Select(variable => MapVariable(variable, omissions)).ToArray();
        AppendDomainOmissions(metadata, omissions);
        var resolution = metadata.Resolution is { X: not 0, Y: not 0 }
            ? new MultidimensionalScanResolution(metadata.Resolution.X, metadata.Resolution.Y)
            : null;

        return new MultidimensionalScanDocument
        {
            Format = metadata.Format.ToString(),
            Srid = metadata.Srid > 0 ? metadata.Srid : null,
            Conventions = MapConventions(metadata.Conventions),
            Extent = MapExtent(metadata.Extent),
            Resolution = resolution,
            Temporal = metadata.Temporal is { } t ? new(t.Start, t.End, t.StepCount) : null,
            Vertical = MapVertical(metadata.Vertical),
            YAxisAscending = metadata.HasYAxisOrientation ? metadata.YAxisAscending : null,
            Groups = MapGroups(metadata),
            Variables = variables,
            Omissions = omissions,
            DerivedZarrProblem = MapProblem(metadata.DerivedZarrProblem),
        };
    }

    public static MultidimensionalScanDocument? BuildPublicDocument(
        MultidimensionalCoverageRegistration registration,
        MultidimensionalCoverageDerivedLinks? derivedLinks)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var document = BuildDocument(registration.Metadata);
        if (document is null)
        {
            return null;
        }

        // Public scan documents omit provider, bucket, objectKey, and raw storage paths.
        return document with
        {
            CoverageId = registration.Id,
            LayerId = registration.LayerId,
            Name = registration.Name,
            Description = registration.Description,
            ScannedAt = registration.MetadataScannedAt,
            DerivedLinks = derivedLinks,
        };
    }

    public static MultidimensionalScanProblem? MapProblem(MultidimensionalCoverageProblem? problem)
        => problem is null
            ? null
            : new MultidimensionalScanProblem
            {
                Code = problem.Code,
                Title = problem.Title,
                Detail = problem.Detail,
                ZarrReasonCode = problem.ZarrReasonCode,
            };

    public static string BuildPublicScanUrl(MultidimensionalCoverageRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        return string.Create(
            CultureInfo.InvariantCulture,
            $"/api/v1/datacubes/{registration.LayerId}/scan?coverageId={registration.Id}");
    }

    public static MultidimensionalCoverageDerivedLinks? BuildDerivedLinks(
        MultidimensionalCoverageRegistration registration,
        ZarrRegistration? derivedZarr,
        string? serviceId)
    {
        ArgumentNullException.ThrowIfNull(registration);
        if (derivedZarr is null)
        {
            return null;
        }

        var storeId = derivedZarr.Id.ToString(CultureInfo.InvariantCulture);
        var layerId = registration.LayerId.ToString(CultureInfo.InvariantCulture);
        var encodedService = string.IsNullOrWhiteSpace(serviceId) ? null : Uri.EscapeDataString(serviceId);
        var recordedRef = registration.Metadata?.DerivedZarr;

        return new MultidimensionalCoverageDerivedLinks
        {
            ZarrStoreId = derivedZarr.Id,
            ZarrVersion = recordedRef?.Version ?? derivedZarr.RootVersion,
            ZarrFormat = ResolveZarrFormat(derivedZarr, recordedRef),
            PrimaryVariable = derivedZarr.Metadata?.PrimaryVariable ?? recordedRef?.PrimaryVariable,
            ZarrTilesTemplate = $"/api/v1/datacubes/{layerId}/tiles/{{tileMatrixSetId}}/{{z}}/{{x}}/{{y}}?storeId={storeId}",
            ZarrPlanUrl = $"/api/v1/datacubes/{layerId}/plan?storeId={storeId}",
            OgcCoveragesUrl = $"/ogc/coverages/collections/{layerId}/coverage",
            OgcCoveragesCollectionUrl = $"/ogc/coverages/collections/{layerId}",
            WcsUrl = encodedService is null ? null : $"/ogc/wcs/{encodedService}",
            ImageServerUrl = encodedService is null ? null : $"/rest/services/{encodedService}/ImageServer",
        };
    }

    public static ZarrRegistration? MatchRecordedDerivedZarr(
        MultidimensionalCoverageRegistration registration,
        ZarrRegistration? candidate)
    {
        ArgumentNullException.ThrowIfNull(registration);
        var recordedId = registration.Metadata?.DerivedZarr?.ZarrStoreId;
        if (recordedId is not > 0 || candidate is null)
        {
            return null;
        }

        return candidate.Id == recordedId.Value && candidate.LayerId == registration.LayerId
            ? candidate
            : null;
    }

    private static string? ResolveZarrFormat(
        ZarrRegistration derivedZarr,
        MultidimensionalDerivedZarrReference? recordedRef)
    {
        if (derivedZarr.Metadata is not null)
        {
            return derivedZarr.Metadata.ZarrFormat == ZarrFormatVersion.V3 ? "v3" : "v2";
        }

        return recordedRef?.ZarrFormat;
    }

    private static List<MultidimensionalScanOmission> CollectHeaderOmissions(MultidimensionalCoverageMetadata metadata)
    {
        var omissions = new List<MultidimensionalScanOmission>();
        if (metadata.Srid <= 0)
        {
            omissions.Add(new("crs_missing", "crs", "Source did not declare a recognized projected or geographic CRS.") { Category = "crs" });
        }

        if (metadata.Extent is null)
        {
            omissions.Add(new("extent_missing", "extent", "Source did not yield finite horizontal bounds.") { Category = "extent" });
        }

        if (!metadata.HasYAxisOrientation)
        {
            omissions.Add(new("y_axis_orientation_unknown", "yAxisAscending", "Source did not declare coordinate endpoint order for the vertical spatial axis.") { Category = "orientation" });
        }

        if (string.IsNullOrWhiteSpace(metadata.Conventions?.RawConventions))
        {
            omissions.Add(new("conventions_missing", "conventions", "Source did not declare a Conventions attribute.") { Category = "conventions" });
        }

        return omissions;
    }

    private static void AppendDomainOmissions(
        MultidimensionalCoverageMetadata metadata,
        List<MultidimensionalScanOmission> omissions)
    {
        AppendAxisOmissions(metadata, omissions);
        AppendRecordedOmissions(metadata, omissions);

        if (metadata.DerivedZarrProblem is { } problem)
        {
            omissions.Add(new(problem.ZarrReasonCode ?? problem.Code, "derivedLinks", problem.Detail) { Category = "zarr" });
        }
    }

    private static void AppendAxisOmissions(
        MultidimensionalCoverageMetadata metadata,
        List<MultidimensionalScanOmission> omissions)
    {
        var hasTemporalAxis = metadata.Variables.Any(static v => v.Dimensions.Any(static d => d.Axis == MultidimensionalAxisKind.Temporal));
        if (hasTemporalAxis && metadata.Temporal is null)
        {
            omissions.Add(new("temporal_extent_missing", "temporal", "Temporal axis was detected without decoded temporal bounds.") { Category = "temporal" });
        }

        var hasVerticalAxis = metadata.Variables.Any(static v => v.Dimensions.Any(static d => d.Axis == MultidimensionalAxisKind.Vertical));
        if (hasVerticalAxis && metadata.Vertical is null)
        {
            omissions.Add(new("vertical_extent_missing", "vertical", "Vertical axis was detected without decoded level bounds.") { Category = "vertical" });
        }

        if (hasVerticalAxis && string.IsNullOrWhiteSpace(metadata.Conventions?.Vertical?.Positive))
        {
            omissions.Add(new("vertical_positive_missing", "conventions.vertical.positive", "Vertical axis did not declare an up/down positive direction.") { Category = "conventions" });
        }
    }

    private static void AppendRecordedOmissions(
        MultidimensionalCoverageMetadata metadata,
        List<MultidimensionalScanOmission> omissions)
    {
        if (metadata.Omissions is not { Count: > 0 } recorded)
        {
            return;
        }

        var seen = new HashSet<(string Code, string Target)>(
            omissions.Select(static o => (o.Code, o.Target)));
        foreach (var entry in recorded)
        {
            if (seen.Add((entry.Code, entry.Target)))
            {
                omissions.Add(new(entry.Code, entry.Target, entry.Reason) { Category = entry.Category });
            }
        }
    }

    private static MultidimensionalScanConventions? MapConventions(MultidimensionalCoverageConventions? conventions)
    {
        if (conventions is null)
        {
            return null;
        }

        return new MultidimensionalScanConventions
        {
            RawConventions = conventions.RawConventions,
            CfVersion = conventions.CfVersion,
            Crs = conventions.Crs is { } crs ? new MultidimensionalScanCrsConvention
            {
                Srid = crs.Srid,
                Authority = crs.Authority,
                Code = crs.Code,
                Name = crs.Name,
                Source = crs.Source,
                GridMappingName = crs.GridMappingName,
                WktSummary = crs.WktSummary,
            } : null,
            Temporal = conventions.Temporal is { } t ? new MultidimensionalScanTemporalConvention
            {
                CoordinateName = t.CoordinateName,
                Units = t.Units,
                Calendar = t.Calendar,
                StandardName = t.StandardName,
            } : null,
            Vertical = conventions.Vertical is { } v ? new MultidimensionalScanVerticalConvention
            {
                CoordinateName = v.CoordinateName,
                Units = v.Units,
                Positive = v.Positive,
                StandardName = v.StandardName,
            } : null,
        };
    }

    private static MultidimensionalScanGroup[] MapGroups(MultidimensionalCoverageMetadata metadata)
    {
        if (metadata.Groups is { Count: > 0 } groups)
        {
            return groups.Select(static g => new MultidimensionalScanGroup
            {
                Path = g.Path,
                Name = g.Name,
                ParentPath = g.ParentPath,
                Dimensions = g.Dimensions
                    .Select(static d => new MultidimensionalScanDimension(d.Name, d.Size, d.Axis.ToString()))
                    .ToArray(),
                Variables = g.Variables,
                ChildGroups = g.ChildGroups,
            }).ToArray();
        }

        return
        [
            new MultidimensionalScanGroup
            {
                Path = "/",
                Name = "/",
                Variables = metadata.Variables.Select(static v => v.Name).ToArray(),
            },
        ];
    }

    private static MultidimensionalScanExtent? MapExtent(RasterExtent? extent)
        => extent is { } ext ? new() { MinX = ext.XMin, MinY = ext.YMin, MaxX = ext.XMax, MaxY = ext.YMax } : null;

    private static MultidimensionalScanVertical? MapVertical(VerticalExtent? vertical)
        => vertical is null ? null : new() { Min = vertical.Min, Max = vertical.Max, StepCount = vertical.StepCount, Units = vertical.Units };

    private static MultidimensionalScanVariable MapVariable(
        MultidimensionalCoverageVariable variable,
        List<MultidimensionalScanOmission> omissions)
    {
        if (variable.ChunkLayout is null)
        {
            omissions.Add(new("chunk_layout_unavailable", $"variables.{variable.Name}.chunkLayout", "Source did not expose chunk layout metadata for this variable.") { Category = "storage" });
        }

        return new MultidimensionalScanVariable
        {
            Name = variable.Name,
            GroupPath = string.IsNullOrWhiteSpace(variable.GroupPath) ? "/" : variable.GroupPath,
            FullName = variable.FullName,
            DataType = variable.DataType,
            Dimensions = variable.Dimensions
                .Select(static d => new MultidimensionalScanDimension(d.Name, d.Size, d.Axis.ToString()))
                .ToArray(),
            ChunkLayout = variable.ChunkLayout is { } layout
                ? new MultidimensionalScanChunkLayout
                {
                    ChunkShape = layout.ChunkShape,
                    Compression = layout.Compression,
                    ShuffleFilter = layout.ShuffleFilter,
                }
                : null,
            Units = variable.Units,
            LongName = variable.LongName,
            StandardName = variable.StandardName,
            FillValue = variable.NoData,
        };
    }
}
