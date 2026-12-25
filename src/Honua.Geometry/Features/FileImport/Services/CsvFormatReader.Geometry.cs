// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NtsGeometry = NetTopologySuite.Geometries.Geometry;

namespace Honua.Core.Features.FileImport.Services;

internal static partial class CsvFormatReader
{
    private sealed class CsvGeometryReader(GeometryFactory pointFactory)
    {
        private readonly WKTReader _wktReader = GeometryValueParser.CreateWktReader();
        private readonly WKBReader _wkbReader = GeometryValueParser.CreateWkbReader();

        // The unparseable value is the text of a geometry column that no supported encoding could read, unless the
        // row also has a readable coordinate pair.
        public (NtsGeometry? Geometry, string? UnparseableValue) Read(CsvDataRow row)
        {
            var (_, fields, mapping) = row;
            var written = mapping.WktIndex is { } wktIndex ? GetField(fields, wktIndex) : null;
            if (!string.IsNullOrWhiteSpace(written) && GeometryValueParser.TryParse(written, _wktReader, _wkbReader) is { } geometry)
            {
                return (geometry, null);
            }

            if (mapping.LongitudeIndex is { } longitudeIndex && mapping.LatitudeIndex is { } latitudeIndex
                && ParseCoordinate(GetField(fields, longitudeIndex), mapping) is { } longitude
                && ParseCoordinate(GetField(fields, latitudeIndex), mapping) is { } latitude)
            {
                return (pointFactory.CreatePoint(new Coordinate(longitude, latitude)), null);
            }

            return (null, string.IsNullOrWhiteSpace(written) ? null : written.Trim());
        }
    }
}
