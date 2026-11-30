// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Protocols.Ogc.Classic.Wcs20;

internal sealed class Wcs20CoverageBackend(
    IRasterStore rasterStore,
    IZarrStore zarrStore,
    IZarrRasterSliceReader zarrRasterSliceReader,
    IRasterAdmissionPolicy? admissionPolicy = null)
{
    internal Task<RasterInfo?> GetPrimaryRasterInfoAsync(int layerId, CancellationToken cancellationToken)
        => rasterStore.GetPrimaryRasterInfoAsync(layerId, cancellationToken);

    internal Task<RasterExtent?> GetExtentAsync(int layerId, long rasterId, CancellationToken cancellationToken)
        => rasterStore.GetExtentAsync(layerId, rasterId, cancellationToken);

    internal Task<RasterResult> ExportImageAsync(
        int layerId,
        long rasterId,
        RasterQuery query,
        CancellationToken cancellationToken)
    {
        EnsureQueryWithinStaticBudget(query);
        return rasterStore.ExportImageAsync(layerId, rasterId, query, cancellationToken);
    }

    internal Task<ZarrRegistration[]> ListZarrRegistrationsAsync(
        int layerId,
        CancellationToken cancellationToken)
        => zarrStore.ListByLayerAsync(layerId, cancellationToken);

    internal Task<ZarrRasterSliceReadResult> ReadZarrSliceAsync(
        int layerId,
        ZarrRasterSliceReadRequest request,
        CancellationToken cancellationToken)
        // The classic WCS GetCoverage path serves native-CRS slices only (no transformed
        // WCS Zarr output); no transform service is threaded here.
        => zarrRasterSliceReader.ReadAsync(layerId, request, cancellationToken: cancellationToken);

    private void EnsureQueryWithinStaticBudget(RasterQuery query)
    {
        if (admissionPolicy is null || !query.OutputWidth.HasValue || !query.OutputHeight.HasValue)
        {
            return;
        }

        var decision = admissionPolicy.Estimate(RasterWorkEstimators.ForGridRender(new GridRenderWorkInput
        {
            Surface = RasterSurface.Wcs,
            Operation = "get-coverage",
            Width = Math.Max(1, query.OutputWidth.Value),
            Height = Math.Max(1, query.OutputHeight.Value),
            Bands = Math.Max(1, query.Bands?.Length ?? 1),
            IncludesDatabaseRead = true
        }));
        if (!decision.IsAdmitted)
        {
            throw new RasterAdmissionRejectedException(decision);
        }
    }
}
