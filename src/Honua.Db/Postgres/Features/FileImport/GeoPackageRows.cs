// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Infrastructure.Validation;
using Microsoft.Data.Sqlite;
using NetTopologySuite.Features;
using NetTopologySuite.IO;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Db.Postgres.Features.FileImport;

// One GeoPackage feature row. SQLite storage classes erase the logical BOOLEAN/DATE/DATETIME types, so those
// values are restored from the declared column type, accepting the spellings SQLite tools commonly write.
// A cell or geometry blob that cannot be read fails only its own row, named by column and expected value.
internal sealed class GeoPackageRows(int geometryOrdinal, int? layerSrid)
{
    private const int MaxQuotedValueLength = 40;

    private static readonly string[] _timestampFormats =
    [
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mmK",
        "yyyy-MM-dd HH:mm:ss.FFFFFFFK", "yyyy-MM-dd HH:mm:ssK", "yyyy-MM-dd HH:mmK",
        "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm",
        "yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm",
    ];

    private readonly GeoPackageGeoReader _geometryReader = new() { HandleSRID = true, RepairRings = true };

    private readonly record struct Cell(object? Value, string? Problem)
    {
        public static Cell Of(object? value) => new(value, null);
    }

    private readonly record struct GeometryCell(NtsGeometry? Geometry, string? Problem);

    public IFeature Read(SqliteDataReader reader, int rowIndex)
    {
        var geometry = ReadGeometry(reader);
        if (geometry.Problem is not null)
        {
            return new UnreadableSourceFeature(rowIndex, geometry.Problem);
        }

        var attributes = new AttributesTable();
        for (var ordinal = 0; ordinal < reader.FieldCount; ordinal++)
        {
            if (ordinal == geometryOrdinal)
            {
                continue;
            }

            var cell = ReadCell(reader, ordinal);
            if (cell.Problem is not null)
            {
                return new UnreadableSourceFeature(rowIndex, cell.Problem);
            }

            attributes.Add(reader.GetName(ordinal), cell.Value);
        }

        return new Feature(geometry.Geometry, attributes);
    }

    private GeometryCell ReadGeometry(SqliteDataReader reader)
    {
        if (reader.IsDBNull(geometryOrdinal))
        {
            return new GeometryCell(null, null);
        }

        NtsGeometry? geometry;
        try
        {
            var blob = reader.GetFieldValue<byte[]>(geometryOrdinal);
            BoundedGeometryNestingGuard.EnsureWkbNestingDepth(
                ExtractWkbPayload(blob),
                "GeoPackage WKB geometry");
            geometry = _geometryReader.Read(blob);
        }
        catch (Exception exception) when (exception is not (OutOfMemoryException or OperationCanceledException))
        {
            var column = ImportMessageText.Excerpt(reader.GetName(geometryOrdinal), MaxQuotedValueLength);
            return new GeometryCell(null, $"column '{column}' does not hold a readable GeoPackage geometry blob");
        }

        if (geometry is not null)
        {
            // The blob header carries the file-local srs_id, which need not be an EPSG code; the resolved layer
            // SRID replaces it, and an unresolved one is cleared so the caller's source SRID applies.
            geometry.SRID = layerSrid ?? 0;
        }

        return new GeometryCell(geometry, null);
    }

    internal static ReadOnlySpan<byte> ExtractWkbPayload(ReadOnlySpan<byte> blob)
    {
        // OGC GeoPackage binary geometry header: magic "GP" (2), version (1), flags (1),
        // srs_id (4), optional envelope (0, 32, 48, or 64 bytes), followed by WKB payload.
        if (blob.Length < 8 || blob[0] != (byte)'G' || blob[1] != (byte)'P')
        {
            throw new ArgumentException("GeoPackage geometry blob has an invalid header.");
        }

        var envelopeIndicator = (blob[3] >> 1) & 0x07;
        var envelopeBytes = envelopeIndicator switch
        {
            0 => 0,
            1 => 32,
            2 or 3 => 48,
            4 => 64,
            _ => throw new ArgumentException($"GeoPackage geometry blob has an invalid envelope indicator ({envelopeIndicator}).")
        };

        var headerLength = 8 + envelopeBytes;
        if (blob.Length < headerLength)
        {
            throw new ArgumentException("GeoPackage geometry blob is truncated inside the header.");
        }

        return blob[headerLength..];
    }

    private static Cell ReadCell(SqliteDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal))
        {
            return Cell.Of(null);
        }

        return reader.GetDataTypeName(ordinal).ToUpperInvariant() switch
        {
            "BOOLEAN" => ReadBoolean(reader, ordinal),
            "DATE" => ReadDate(reader, ordinal),
            "DATETIME" => ReadTimestamp(reader, ordinal),
            _ => Cell.Of(reader.GetValue(ordinal))
        };
    }

    private static Cell ReadBoolean(SqliteDataReader reader, int ordinal)
        => reader.GetValue(ordinal) switch
        {
            0L => Cell.Of(false),
            1L => Cell.Of(true),
            string text when text.Trim() is "0" || text.Trim().Equals("false", StringComparison.OrdinalIgnoreCase) => Cell.Of(false),
            string text when text.Trim() is "1" || text.Trim().Equals("true", StringComparison.OrdinalIgnoreCase) => Cell.Of(true),
            var other => Problem(reader.GetName(ordinal), other, "a BOOLEAN must be 0, 1, true or false")
        };

    private static Cell ReadDate(SqliteDataReader reader, int ordinal)
    {
        var text = reader.GetString(ordinal).Trim();
        if (text.Length == 0)
        {
            return Cell.Of(null);
        }

        return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? Cell.Of(date)
            : Problem(reader.GetName(ordinal), text, "a DATE must be an ISO date such as 2024-05-31");
    }

    private static Cell ReadTimestamp(SqliteDataReader reader, int ordinal)
    {
        var text = reader.GetString(ordinal).Trim();
        if (text.Length == 0)
        {
            return Cell.Of(null);
        }

        return DateTimeOffset.TryParseExact(text, _timestampFormats, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var timestamp)
            ? Cell.Of(timestamp)
            : Problem(reader.GetName(ordinal), text, "a DATETIME must be an ISO timestamp such as 2024-05-31T14:30:00Z");
    }

    private static Cell Problem(string columnName, object? value, string expected)
    {
        var shown = ImportMessageText.Excerpt(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty, MaxQuotedValueLength);
        var column = ImportMessageText.Excerpt(columnName, MaxQuotedValueLength);
        return new Cell(null, $"column '{column}' holds '{shown}', but {expected}");
    }
}
