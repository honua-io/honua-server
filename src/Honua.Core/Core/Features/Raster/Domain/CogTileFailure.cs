// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Raster.Domain;

public enum CogTileFailureReason
{
    BudgetExceeded,
    CrsTransformUnavailable,
    UnsupportedCodec,
    UnsupportedSampleType,
    UnsupportedTileSize,
}

// The message reaches clients unchanged, so it never names a bucket, an object key or an exception.
public sealed record CogTileFailure(CogTileFailureReason Reason, string Message)
{
    public string Code => Reason switch
    {
        CogTileFailureReason.BudgetExceeded => "raster_budget_exceeded",
        CogTileFailureReason.CrsTransformUnavailable => "crs_transform_unavailable",
        CogTileFailureReason.UnsupportedCodec => "unsupported_codec",
        CogTileFailureReason.UnsupportedTileSize => "unsupported_tile_size",
        _ => "unsupported_sample_type",
    };

    public bool IsUnsupportedMedia => Reason is CogTileFailureReason.UnsupportedCodec or CogTileFailureReason.UnsupportedSampleType;
}
