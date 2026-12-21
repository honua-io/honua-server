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
        if (metadata is null)
        {
            return null;
        }

        var omissions = CollectHeaderOmissions(metadata);
        var variables = metadata.Variables.Select(variable => MapVariable(variable, omissions)).ToArray();
        var resolution = metadata.Resolution is { X: not 0, Y: not 0 }
            ? new MultidimensionalScanResolution(metadata.Resolution.X, metadata.Resolution.Y)
            : null;

        return new MultidimensionalScanDocument
        {
            Format = metadata.Format.ToString(),
            Srid = metadata.Srid > 0 ? metadata.Srid : null,
            Extent = MapExtent(metadata.Extent),
            Resolution = resolution,
            Temporal = metadata.Temporal is { } t ? new(t.Start, t.End, t.StepCount) : null,
            Vertical = MapVertical(metadata.Vertical),
            YAxisAscending = metadata.HasYAxisOrientation ? metadata.YAxisAscending : null,
            Variables = variables,
            Omissions = omissions,
        };
    }

    private static List<MultidimensionalScanOmission> CollectHeaderOmissions(MultidimensionalCoverageMetadata metadata)
    {
        var omissions = new List<MultidimensionalScanOmission>();
        if (metadata.Srid <= 0)
        {
            omissions.Add(new("crs_missing", "crs", "Source did not declare a recognized projected or geographic CRS."));
        }

        if (metadata.Extent is null)
        {
            omissions.Add(new("extent_missing", "extent", "Source did not yield finite horizontal bounds."));
        }

        if (!metadata.HasYAxisOrientation)
        {
            omissions.Add(new("y_axis_orientation_unknown", "yAxisAscending", "Source did not declare coordinate endpoint order for the vertical spatial axis."));
        }

        return omissions;
    }

    private static MultidimensionalScanExtent? MapExtent(RasterExtent? extent)
        => extent is null ? null : new() { MinX = extent.XMin, MinY = extent.YMin, MaxX = extent.XMax, MaxY = extent.YMax };

    private static MultidimensionalScanVertical? MapVertical(VerticalExtent? vertical)
        => vertical is null ? null : new() { Min = vertical.Min, Max = vertical.Max, StepCount = vertical.StepCount, Units = vertical.Units };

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

        return new MultidimensionalCoverageDerivedLinks
        {
            ZarrStoreId = derivedZarr.Id,
            ZarrFormat = derivedZarr.Metadata is null
                ? null
                : derivedZarr.Metadata.ZarrFormat == ZarrFormatVersion.V3 ? "v3" : "v2",
            PrimaryVariable = derivedZarr.Metadata?.PrimaryVariable,
            ZarrTilesTemplate = $"/api/v1/datacubes/{layerId}/tiles/{{tileMatrixSetId}}/{{z}}/{{x}}/{{y}}?storeId={storeId}",
            ZarrPlanUrl = $"/api/v1/datacubes/{layerId}/plan?storeId={storeId}",
            OgcCoveragesUrl = encodedService is null ? null : $"/ogc/coverages/collections/{encodedService}/coverage",
            WcsUrl = encodedService is null ? null : $"/ogc/wcs/{encodedService}",
            ImageServerUrl = encodedService is null ? null : $"/rest/services/{encodedService}/ImageServer",
        };
    }

    public static ZarrRegistration? FindDerivedZarr(
        MultidimensionalCoverageRegistration registration,
        IReadOnlyList<ZarrRegistration> candidates)
    {
        var expectedDescription = $"Derived from multidimensional coverage {registration.Id}.";
        return candidates
            .OrderBy(static c => c.Id)
            .FirstOrDefault(candidate =>
                candidate.Provider == registration.Provider
                && string.Equals(candidate.Bucket, registration.Bucket, StringComparison.Ordinal)
                && string.Equals(candidate.Description, expectedDescription, StringComparison.Ordinal));
    }

    private static MultidimensionalScanVariable MapVariable(
        MultidimensionalCoverageVariable variable,
        List<MultidimensionalScanOmission> omissions)
    {
        if (variable.ChunkLayout is null)
        {
            omissions.Add(new("chunk_layout_unavailable", $"variables.{variable.Name}.chunkLayout", "Source did not expose chunk layout metadata for this variable."));
        }

        return new MultidimensionalScanVariable
        {
            Name = variable.Name,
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
