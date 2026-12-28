// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Geoprocessing.Raster;

namespace Honua.Worker.Gdal.Execution;

internal readonly record struct FileHeaderAdmission
{
    public GdalRasterDimensionGuard.RasterDimensions Dimensions { get; init; }

    public string Error { get; init; }

    public bool IsAdmitted => string.IsNullOrEmpty(Error);

    public static FileHeaderAdmission Admitted(GdalRasterDimensionGuard.RasterDimensions dimensions)
        => new() { Dimensions = dimensions, Error = "" };

    public static FileHeaderAdmission Rejected(string error)
        => new() { Error = error };
}

internal readonly record struct StagedHeaderCheckRequest
{
    public required string FilePath { get; init; }

    public required RasterSourceDimensions? DeclaredDimensions { get; init; }

    public required GdalWorkerOptions Options { get; init; }
}

internal static class GdalRasterFileHeaderGuard
{
    private const int SmallFileBufferLimitBytes = 1024 * 1024;
    private const int JpegHeaderScanBytes = 256 * 1024;
    private const int PngHeaderBytes = 33;

    public static FileHeaderAdmission AdmitFile(string path, GdalWorkerOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(options);

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return AdmitStream(stream, options);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return FileHeaderAdmission.Rejected("materialized raster file does not exist on disk");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return FileHeaderAdmission.Rejected("materialized raster file could not be read for header validation");
        }
    }

    public static FileHeaderAdmission AdmitStagedFile(StagedHeaderCheckRequest request)
    {
        if (request.DeclaredDimensions is not { } declared)
        {
            return FileHeaderAdmission.Rejected("staged raster is missing bounded declared dimensions");
        }

        var admission = AdmitFile(request.FilePath, request.Options);
        if (!admission.IsAdmitted)
        {
            return admission;
        }

        if (admission.Dimensions.Width > 0 && !MatchesDeclaredDimensions(admission.Dimensions, declared))
        {
            var actual = admission.Dimensions;
            return FileHeaderAdmission.Rejected(
                $"on-disk raster header dimensions ({FormatDimensions(actual)}) do not match declared dimensions ({FormatDeclared(declared)})");
        }

        return admission;
    }

    private static FileHeaderAdmission AdmitStream(FileStream stream, GdalWorkerOptions options)
    {
        Span<byte> lead = stackalloc byte[16];
        var leadRead = GdalTiffStreamHeaderReader.ReadAtMost(stream, lead);
        var format = GdalRasterDimensionGuard.ClassifyContainer(lead[..leadRead]);
        if (!GdalRasterDimensionGuard.TryAdmitContainerFormat(format, options, out var formatError))
        {
            return FileHeaderAdmission.Rejected(formatError);
        }

        if (format is not (GdalRasterDimensionGuard.RasterContainerFormat.Tiff
            or GdalRasterDimensionGuard.RasterContainerFormat.Png
            or GdalRasterDimensionGuard.RasterContainerFormat.Jpeg))
        {
            return FileHeaderAdmission.Admitted(default);
        }

        var parsed = ReadDimensionsFromStream(stream, format);
        if (parsed is null)
        {
            return FileHeaderAdmission.Rejected(
                $"raster input '{FormatName(format)}' header is malformed or its dimensions could not be verified");
        }

        if (!GdalRasterDimensionGuard.IsWithinLimits(parsed.Value, options, out var limitError))
        {
            return FileHeaderAdmission.Rejected(limitError);
        }

        return FileHeaderAdmission.Admitted(parsed.Value);
    }

    private static GdalRasterDimensionGuard.RasterDimensions? ReadDimensionsFromStream(
        FileStream stream,
        GdalRasterDimensionGuard.RasterContainerFormat format)
    {
        if (stream.Length <= SmallFileBufferLimitBytes)
        {
            var bytes = GdalTiffStreamHeaderReader.ReadPrefix(stream, (int)stream.Length);
            return GdalRasterDimensionGuard.TryReadRasterDimensions(bytes, out var dims) ? dims : null;
        }

        return format switch
        {
            GdalRasterDimensionGuard.RasterContainerFormat.Tiff => GdalTiffStreamHeaderReader.ReadLargeTiffDimensions(stream),
            GdalRasterDimensionGuard.RasterContainerFormat.Png => ReadPrefixDimensions(stream, PngHeaderBytes),
            GdalRasterDimensionGuard.RasterContainerFormat.Jpeg => ReadPrefixDimensions(stream, JpegHeaderScanBytes),
            _ => null,
        };
    }

    private static GdalRasterDimensionGuard.RasterDimensions? ReadPrefixDimensions(FileStream stream, int maxBytes)
    {
        var bytes = GdalTiffStreamHeaderReader.ReadPrefix(stream, (int)Math.Min(stream.Length, maxBytes));
        return GdalRasterDimensionGuard.TryReadRasterDimensions(bytes, out var dims) ? dims : null;
    }

    private static bool MatchesDeclaredDimensions(
        GdalRasterDimensionGuard.RasterDimensions actual,
        RasterSourceDimensions declared)
        => actual.Width == declared.Width
           && actual.Height == declared.Height
           && actual.Bands == declared.BandCount
           && actual.BitsPerSample == declared.BitsPerSample;

    private static string FormatDimensions(GdalRasterDimensionGuard.RasterDimensions dims)
        => $"{dims.Width.ToString(CultureInfo.InvariantCulture)}x{dims.Height.ToString(CultureInfo.InvariantCulture)}, {dims.Bands.ToString(CultureInfo.InvariantCulture)} band(s), {dims.BitsPerSample.ToString(CultureInfo.InvariantCulture)}-bit";

    private static string FormatDeclared(RasterSourceDimensions dims)
        => $"{dims.Width.ToString(CultureInfo.InvariantCulture)}x{dims.Height.ToString(CultureInfo.InvariantCulture)}, {dims.BandCount.ToString(CultureInfo.InvariantCulture)} band(s), {dims.BitsPerSample.ToString(CultureInfo.InvariantCulture)}-bit";

    private static string FormatName(GdalRasterDimensionGuard.RasterContainerFormat format) => format switch
    {
        GdalRasterDimensionGuard.RasterContainerFormat.Tiff => "TIFF",
        GdalRasterDimensionGuard.RasterContainerFormat.Png => "PNG",
        GdalRasterDimensionGuard.RasterContainerFormat.Jpeg => "JPEG",
        _ => "UNKNOWN",
    };
}
