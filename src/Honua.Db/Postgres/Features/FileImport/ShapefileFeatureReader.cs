// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Text;
using Honua.Core.Features.FileImport.Services;
using NetTopologySuite.Features;
using NetTopologySuite.IO.Esri;
using NetTopologySuite.IO.Esri.Shapefiles.Readers;

namespace Honua.Db.Postgres.Features.FileImport;

// Reads a shapefile only after its structure is validated. Invalid polygons are rebuilt from the record's rings
// instead of being emptied, and a record that cannot be read becomes a reported row failure.
internal static class ShapefileFeatureReader
{
    public static async IAsyncEnumerable<IFeature> ReadAsync(
        string shpPath,
        Encoding encoding,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var structure = ShapefileStructure.Validate(shpPath, encoding);
        var options = new ShapefileReaderOptions
        {
            GeometryBuilderMode = GeometryBuilderMode.IgnoreInvalidShapes,
            Encoding = encoding
        };

        using var reader = Shapefile.OpenRead(shpPath, options);
        using var commaValues = new DbfDecimalCommaValues(Path.ChangeExtension(shpPath, ".dbf"), structure.Dbf);
        for (var recordIndex = 0; ReadRecord(reader, recordIndex) is { } record; recordIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (record.Deleted)
            {
                continue;
            }

            yield return RecordFeature(record.Feature, recordIndex, (structure, commaValues));
            if (recordIndex % 256 == 255)
            {
                await Task.Yield();
            }
        }
    }

    private static IFeature RecordFeature(
        IFeature feature,
        int recordIndex,
        (ShapefileStructure Structure, DbfDecimalCommaValues CommaValues) source)
    {
        if (source.CommaValues.Apply(recordIndex, feature.Attributes) is { } unreadableValue)
        {
            return new UnreadableSourceFeature(recordIndex, unreadableValue);
        }

        if (feature.Geometry is null or { IsEmpty: true } && source.Structure.RecordHasCoordinates(recordIndex))
        {
            return new UnreadableSourceFeature(recordIndex, "the shape's coordinates could not be read");
        }

        AsCalendarDates(feature.Attributes);
        return UnreadableSourceFeature.AtIndex(ShapefilePolygons.Normalize(feature, () => source.Structure.ReadRings(recordIndex)), recordIndex);
    }

    // A DBF date field holds a calendar day with no time or zone. The reader surfaces it as midnight DateTime, which
    // would be stored as a UTC timestamp and shown a day early west of UTC; it stays a date, as CSV and GeoPackage dates do.
    private static void AsCalendarDates(IAttributesTable attributes)
    {
        foreach (var name in attributes.GetNames())
        {
            if (attributes[name] is DateTime value)
            {
                attributes[name] = DateOnly.FromDateTime(value);
            }
        }
    }

    private static (bool Deleted, IFeature Feature)? ReadRecord(ShapefileReader reader, int recordIndex)
    {
        try
        {
            return reader.Read(out var deleted, out var feature) ? (deleted || feature is null, feature!) : null;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or OverflowException or EndOfStreamException)
        {
            throw new InvalidDataException(
                $"The shapefile record {recordIndex + 1:N0} could not be read; the .shp or .dbf file is damaged.", ex);
        }
    }
}
