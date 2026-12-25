// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Import.Domain;

public sealed record CsvGeocodedAddress(double Longitude, double Latitude);

public delegate Task<CsvGeocodedAddress?> CsvAddressGeocoder(string address, CancellationToken cancellationToken);

public sealed record CsvImportOptions
{
    public string? LongitudeColumn { get; init; }

    public string? LatitudeColumn { get; init; }

    public string? AddressColumn { get; init; }

    public CsvAddressGeocoder? AddressGeocoder { get; init; }

    public int? MaxGeocodedRows { get; init; }

    // An encoding name or code page number; when null the reader detects UTF-8 or falls back to Windows-1252.
    public string? Encoding { get; init; }

    // The CRS of coordinate columns, which carry none of their own: WGS 84 unless the import names its source CRS.
    // Geocoded addresses are always WGS 84.
    internal int CoordinateColumnSrid { get; init; } = 4326;

    internal int MaxGeometryVertices { get; init; } = ImportLimits.Default.MaxVertices;
}

// The message is built only from caller-supplied options and CSV header names, so it is safe to show to a client.
public sealed class CsvImportOptionsException : Exception
{
    public CsvImportOptionsException(string message)
        : base(message)
    {
    }
}
