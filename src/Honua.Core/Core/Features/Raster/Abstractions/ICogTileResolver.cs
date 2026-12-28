// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;

namespace Honua.Core.Features.Raster.Abstractions;

public readonly record struct CogTileLookup(RasterResult? Result, bool EditionGateHit)
{
    public CogTileFailure? Failure { get; init; }

    public RasterAdmissionDecision? AdmissionDenial { get; init; }

    // A source could not be read; set even when another source supplied the tile.
    public bool ReadFailed { get; init; }

    public bool IsRefused => Failure is not null || AdmissionDenial is not null;

    // For callers that assemble many tiles, where a skipped tile would look like empty imagery.
    public RasterResult? GetResultOrThrow()
        => IsRefused || ReadFailed ? throw new CogTileRefusedException(this) : Result;
}

public sealed class CogTileRefusedException(CogTileLookup lookup)
    : Exception(lookup.Failure?.Message ?? lookup.AdmissionDenial?.Reason ?? "The layer's COG imagery could not be read.")
{
    public CogTileLookup Lookup { get; } = lookup;
}

public interface ICogTileResolver
{
    Task<RasterResult?> GetTileAsync(
        CogRegistration registration,
        int level,
        int row,
        int col,
        RasterFormat format,
        CancellationToken cancellationToken = default);

    Task<CogTileLookup> GetTileForLayerAsync(
        CogLayerTileRequest request,
        CancellationToken cancellationToken = default);
}

public sealed record RenderedCogTileRequest
{
    public required CogRegistration Registration { get; init; }

    public required int Level { get; init; }

    public required int Row { get; init; }

    public required int Col { get; init; }

    public required RasterFormat Format { get; init; }

    public required RasterRenderSpec RenderSpec { get; init; }
}

public interface IRenderedCogTileResolver
{
    Task<RasterResult?> GetRenderedTileAsync(
        RenderedCogTileRequest request,
        CancellationToken cancellationToken = default);
}
