// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Text;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using NetTopologySuite.Features;
using NetTopologySuite.IO.Esri;
using NetTopologySuite.IO.Esri.Shapefiles.Readers;

namespace Honua.Db.Postgres.Features.FileImport;

internal readonly record struct ShapefileSource(string ShpPath, Encoding Encoding, ImportLimits Limits)
{
    public int? SourceSrid { get; init; }
}

// Reads a shapefile only after its structure is validated. Invalid polygons are rebuilt from the record's rings
// instead of being emptied, and a record that cannot be read becomes a reported row failure.
internal static class ShapefileFeatureReader
{
    public static IAsyncEnumerable<IFeature> ReadAsync(string shpPath, Encoding encoding, CancellationToken cancellationToken)
        => ReadAsync(new ShapefileSource(shpPath, encoding, ImportLimits.Default), cancellationToken);

    public static async IAsyncEnumerable<IFeature> ReadAsync(
        ShapefileSource source,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var (shpPath, encoding, _) = source;
        var structure = ShapefileStructure.Validate(shpPath, encoding, cancellationToken);
        var options = new ShapefileReaderOptions
        {
            GeometryBuilderMode = GeometryBuilderMode.IgnoreInvalidShapes,
            Encoding = encoding
        };

        using var reader = Shapefile.OpenRead(shpPath, options);
        var dbfPath = Path.ChangeExtension(shpPath, ".dbf");
        using var commaValues = new DbfDecimalCommaValues(dbfPath, structure.Dbf, cancellationToken);
        using var cutMultibyteValues = new DbfCutMultibyteValues(dbfPath, structure.Dbf, encoding);
        var recordSource = new RecordSource(structure, commaValues, source) { CutMultibyteValues = cutMultibyteValues };
        for (var recordIndex = 0; ReadRecord(reader, recordIndex) is { } record; recordIndex++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (record.Deleted)
            {
                continue;
            }

            yield return RecordFeature(record.Feature, recordIndex, recordSource);
            if (recordIndex % 256 == 255)
            {
                await Task.Yield();
            }
        }
    }

    private readonly record struct RecordSource(ShapefileStructure Structure, DbfDecimalCommaValues CommaValues, ShapefileSource File)
    {
        public required DbfCutMultibyteValues CutMultibyteValues { get; init; }
    }

    // A geometry over the size limits is passed on as read, for the import to reject.
    private static IFeature RecordFeature(
        IFeature feature,
        int recordIndex,
        RecordSource source)
    {
        if (source.CommaValues.Apply(recordIndex, feature.Attributes) is { } unreadableValue)
        {
            return new UnreadableSourceFeature(recordIndex, unreadableValue);
        }

        source.CutMultibyteValues.Apply(recordIndex, feature.Attributes);

        if (feature.Geometry is null or { IsEmpty: true } && source.Structure.RecordHasCoordinates(recordIndex))
        {
            return new UnreadableSourceFeature(recordIndex, "the shape's coordinates could not be read");
        }

        AsCalendarDates(feature.Attributes);
        var isWithinLimits = ImportGeometrySizeGuard
            .Check(feature.Geometry, source.File.Limits.MaxVertices, source.File.Limits.MaxRings).IsWithinLimits;
        return isWithinLimits
            ? UnreadableSourceFeature.AtIndex(
                ShapefilePolygons.Normalize(feature, () => source.Structure.ReadRings(recordIndex), source.File.SourceSrid), recordIndex)
            : feature;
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
