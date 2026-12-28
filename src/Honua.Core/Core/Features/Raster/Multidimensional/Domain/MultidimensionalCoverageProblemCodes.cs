// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Raster.Multidimensional.Abstractions;
using Honua.Core.Features.Raster.ZarrParser;

namespace Honua.Core.Features.Raster.Multidimensional.Domain;

public static class MultidimensionalCoverageProblemCodes
{
    public const string ProblemTypeUri = "https://honua.io/problems/multidim-coverage";

    public const string ReaderNotEnabled = MultidimensionalCoverageReaderUnavailableException.ProblemCode;

    public const string UnsupportedLayout = MultidimensionalCoverageUnsupportedLayoutException.ProblemCode;

    public const string UnsupportedStructure = "HONUA-COV-MULTIDIM-UNSUPPORTED-STRUCTURE";

    public const string UnsupportedDataType = "HONUA-COV-MULTIDIM-UNSUPPORTED-DATATYPE";

    public const string UnsupportedConvention = "HONUA-COV-MULTIDIM-UNSUPPORTED-CONVENTION";

    public const string CoverageNotFound = "HONUA-COV-MULTIDIM-NOT-FOUND";

    public const string NotScanned = "HONUA-COV-MULTIDIM-NOT-SCANNED";

    public const string InvalidRequest = "HONUA-COV-MULTIDIM-INVALID-REQUEST";

    public const string ScanFailed = "HONUA-COV-MULTIDIM-SCAN-FAILED";

    public const string ScanTimeout = "HONUA-COV-MULTIDIM-SCAN-TIMEOUT";

    public const string ScanInvalidInput = "HONUA-COV-MULTIDIM-SCAN-INVALID-INPUT";

    public const string ScanUnrecognizedFormat = "HONUA-COV-MULTIDIM-UNRECOGNIZED-FORMAT";

    public const string ScanSizeLimitExceeded = "HONUA-COV-MULTIDIM-SIZE-LIMIT-EXCEEDED";

    public const string ScanUnavailable = "HONUA-COV-MULTIDIM-SCAN-UNAVAILABLE";

    public const string DerivedZarrFailed = "HONUA-COV-MULTIDIM-DERIVED-ZARR-FAILED";

    public static bool IsZarrReasonCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        return ZarrSupportMatrix.RejectionCodes.Contains(code, StringComparer.Ordinal)
            || code.StartsWith("zarr.", StringComparison.Ordinal)
            || code.StartsWith("geozarr.", StringComparison.Ordinal);
    }

    public static string DescribeTitle(string code) => code switch
    {
        UnsupportedConvention => "Unsupported multidimensional convention",
        UnsupportedStructure => "Unsupported multidimensional structure",
        UnsupportedDataType => "Unsupported multidimensional data type",
        UnsupportedLayout => "Unsupported multidimensional layout",
        ScanUnrecognizedFormat => "Unrecognized multidimensional format",
        ScanTimeout => "Multidimensional coverage scan timed out",
        ScanSizeLimitExceeded => "Multidimensional coverage exceeds scan limits",
        ScanInvalidInput => "Invalid multidimensional coverage scan input",
        ScanUnavailable => "Multidimensional coverage scan unavailable",
        NotScanned => "Multidimensional coverage has not been scanned",
        CoverageNotFound => "Multidimensional coverage not found",
        InvalidRequest => "Invalid multidimensional coverage request",
        DerivedZarrFailed => "Derived Zarr store preparation failed",
        _ when IsZarrReasonCode(code) => "Derived Zarr store uses an unsupported layout or encoding",
        _ => "Multidimensional coverage scan failed",
    };

    public static string DescribeSafeDetail(string code) => code switch
    {
        UnsupportedConvention => "The source declares an unsupported multidimensional grid convention.",
        UnsupportedStructure => "The source uses an unsupported multidimensional group or array structure.",
        UnsupportedDataType => "The source exposes only unsupported multidimensional variable data types.",
        UnsupportedLayout => "The source layout could not be mapped to a supported multidimensional coverage.",
        ScanUnrecognizedFormat => "The source could not be opened as a supported NetCDF, HDF5, or GRIB multidimensional dataset.",
        ScanTimeout => "The metadata scan exceeded the configured execution time limit.",
        ScanSizeLimitExceeded => "The source coverage exceeds the configured scan or derived Zarr conversion size limits.",
        ScanInvalidInput => "The coverage scan input failed validation.",
        ScanUnavailable => "The coverage scan worker or job substrate is currently unavailable.",
        NotScanned => "The multidimensional coverage is registered but has not completed a metadata scan yet.",
        CoverageNotFound => "No multidimensional coverage is registered for the requested layer.",
        InvalidRequest => "One or more request parameters are invalid.",
        DerivedZarrFailed => "Derived Zarr store preparation or metadata scanning failed.",
        ZarrSupportMatrix.UnsupportedDataType => "The derived Zarr store uses a data type outside the supported Zarr matrix.",
        ZarrSupportMatrix.UnsupportedEndian => "The derived Zarr store uses unsupported byte endianness.",
        ZarrSupportMatrix.UnsupportedOrder => "The derived Zarr store uses unsupported chunk array order.",
        ZarrSupportMatrix.UnsupportedChunkKey => "The derived Zarr store uses an unsupported chunk key encoding or separator.",
        ZarrSupportMatrix.UnsupportedCodec => "The derived Zarr store uses an unsupported compression codec.",
        ZarrSupportMatrix.UnsupportedPipeline => "The derived Zarr store uses an unsupported codec pipeline.",
        ZarrSupportMatrix.UnsupportedFilter => "The derived Zarr store declares unsupported chunk filters.",
        _ when IsZarrReasonCode(code) => "The derived Zarr store failed Zarr support matrix validation.",
        _ => "Metadata scan failed. Check server logs for details.",
    };
}
