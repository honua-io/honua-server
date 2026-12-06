// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;

namespace Honua.Protocols.Ogc.Classic.Wcs20;

internal sealed record Wcs20CoverageBackendDependencies
{
    public required IRasterStore RasterStore { get; init; }

    public required IZarrStore ZarrStore { get; init; }

    public required IZarrRasterSliceReader ZarrRasterSliceReader { get; init; }

    public IRasterAdmissionPolicy? AdmissionPolicy { get; init; }
}

internal sealed class Wcs20CoverageBackend
{
    private readonly IRasterStore _rasterStore;
    private readonly IZarrStore _zarrStore;
    private readonly IZarrRasterSliceReader _zarrRasterSliceReader;
    private readonly IRasterAdmissionPolicy? _admissionPolicy;

    public Wcs20CoverageBackend(
        IRasterStore rasterStore,
        IZarrStore zarrStore,
        IZarrRasterSliceReader zarrRasterSliceReader)
        : this(new Wcs20CoverageBackendDependencies
        {
            RasterStore = rasterStore,
            ZarrStore = zarrStore,
            ZarrRasterSliceReader = zarrRasterSliceReader
        })
    {
    }

    public Wcs20CoverageBackend(Wcs20CoverageBackendDependencies dependencies)
    {
        ArgumentNullException.ThrowIfNull(dependencies);
        _rasterStore = dependencies.RasterStore;
        _zarrStore = dependencies.ZarrStore;
        _zarrRasterSliceReader = dependencies.ZarrRasterSliceReader;
        _admissionPolicy = dependencies.AdmissionPolicy;
    }

    internal Task<RasterInfo?> GetPrimaryRasterInfoAsync(int layerId, WcsRasterMetadata metadata, CancellationToken cancellationToken)
        => metadata == WcsRasterMetadata.Grid && _rasterStore is IPrimaryRasterGridReader grid
            ? grid.GetPrimaryRasterGridAsync(layerId, cancellationToken)
            : _rasterStore.GetPrimaryRasterInfoAsync(layerId, cancellationToken);

    internal Task<RasterExtent?> GetExtentAsync(int layerId, long rasterId, CancellationToken cancellationToken)
        => _rasterStore.GetExtentAsync(layerId, rasterId, cancellationToken);

    internal Task<RasterResult> ExportImageAsync(
        int layerId,
        long rasterId,
        RasterQuery query,
        CancellationToken cancellationToken)
    {
        EnsureQueryWithinStaticBudget(query);
        return _rasterStore.ExportImageAsync(layerId, rasterId, query, cancellationToken);
    }

    internal Task<ZarrRegistration[]> ListZarrRegistrationsAsync(
        int layerId,
        CancellationToken cancellationToken)
        => _zarrStore.ListByLayerAsync(layerId, cancellationToken);

    internal Task<ZarrRasterSliceReadResult> ReadZarrSliceAsync(
        int layerId,
        ZarrRasterSliceReadRequest request,
        CancellationToken cancellationToken)
        // The classic WCS GetCoverage path serves native-CRS slices only (no transformed
        // WCS Zarr output); no transform service is threaded here.
        => _zarrRasterSliceReader.ReadAsync(layerId, request, cancellationToken: cancellationToken);

    private void EnsureQueryWithinStaticBudget(RasterQuery query)
    {
        if (_admissionPolicy is null || !query.OutputWidth.HasValue || !query.OutputHeight.HasValue)
        {
            return;
        }

        var decision = _admissionPolicy.Estimate(RasterWorkEstimators.ForGridRender(new GridRenderWorkInput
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
