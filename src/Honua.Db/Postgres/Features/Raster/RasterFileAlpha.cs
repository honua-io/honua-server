// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.CogParser;

namespace Honua.Db.Postgres.Features.Raster;

// The alpha band a file declares in its header. PostGIS does not keep it, so import records it.
internal static class RasterFileAlpha
{
    private const int PngColorTypeOffset = 25;
    private const byte PngGrayAlpha = 4;
    private const byte PngRgbAlpha = 6;
    private const long TiffAssociatedAlpha = 1;
    private const long TiffUnassociatedAlpha = 2;

    public static bool SecondBandIsAlpha(ReadOnlySpan<byte> file) => ReadPngColorType(file) == PngGrayAlpha;

    public static bool FourthBandIsAlpha(ReadOnlySpan<byte> file)
        => ReadPngColorType(file) is { } colorType ? colorType == PngRgbAlpha : TiffDeclaresFourthBandAlpha(file);

    private static byte? ReadPngColorType(ReadOnlySpan<byte> file)
        => file.Length > PngColorTypeOffset
            && file.StartsWith(PostgresRasterImportService.PngSignature)
            && file[12..16].SequenceEqual("IHDR"u8)
            ? file[PngColorTypeOffset]
            : null;

    // A single extra sample among four leaves three colour samples, so the extra one is band four.
    private static bool TiffDeclaresFourthBandAlpha(ReadOnlySpan<byte> file)
    {
        var entries = RasterImportDimensions.ReadTiffEntries(file);
        return RasterImportDimensions.ReadTiffScalar(entries, TiffConstants.TagSamplesPerPixel) == 4
            && RasterImportDimensions.ReadTiffScalar(entries, TiffConstants.TagExtraSamples)
                is TiffAssociatedAlpha or TiffUnassociatedAlpha;
    }
}
