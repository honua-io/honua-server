// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Raster.Rendering;

public sealed record RasterRenderError(string Code, string Message)
{
    public int? Position { get; init; }

    public string? JsonPointer { get; init; }

    public IReadOnlyList<string>? Parameters { get; init; }
}

public static class RasterRenderErrorCodes
{
    public const string InvalidParameter = "invalid_parameter";
    public const string UnsupportedParameter = "unsupported_parameter";
    public const string ConflictingParameter = "conflicting_parameter";
    public const string ExpressionInvalid = "expression_invalid";
    public const string RescaleRequired = "rescale_required";
    public const string BandCountUnsupported = "band_count_unsupported";
}
