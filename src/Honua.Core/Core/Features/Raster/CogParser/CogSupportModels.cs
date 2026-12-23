// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Raster.CogParser;

public enum CogTileOutputFormat
{
    Png = 0,
    Jpeg = 1,
    WebP = 2,
    Tiff = 3,
    Cog = 4,
    Raw = 5
}

public enum CogSupportDisposition
{
    DirectServe = 0,
    UnsupportedCrs = 1,
    UnsupportedTileMatrixSet = 2,
    UnsupportedCompression = 3,
    UnsupportedPredictor = 4,
    UntiledSource = 5,
    UnsupportedSampleLayout = 6,
    UnsupportedOutputFormat = 7,
    InvalidSource = 9
}

public sealed record CogSupportMatrixCell
{
    public required string Compression { get; init; }

    public required int Predictor { get; init; }

    public required string PixelType { get; init; }

    public required int BandCount { get; init; }

    public required int PhotometricInterpretation { get; init; }

    public required int PlanarConfiguration { get; init; }

    public required int Srid { get; init; }

    public required CogTileOutputFormat[] OutputFormats { get; init; }

    public required string FixtureName { get; init; }
}

public sealed record CogSupportEvaluation
{
    public required bool IsSupported { get; init; }

    public required CogSupportDisposition Disposition { get; init; }

    public required string Code { get; init; }

    public required string Reason { get; init; }

    public string? PromotionProcessId { get; init; }
}
