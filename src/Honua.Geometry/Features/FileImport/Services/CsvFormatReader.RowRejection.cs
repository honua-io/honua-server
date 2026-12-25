// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using NetTopologySuite.Features;
using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.FileImport.Services;

internal static partial class CsvFormatReader
{
    private readonly record struct CsvDataRow(string[] Headers, IReadOnlyList<string> Fields, CsvColumnMapping Mapping)
    {
        public required HashSet<int> QuotedFields { get; init; }

        public bool HasExtraValues => Fields.Count > Headers.Length
            && Fields.Skip(Headers.Length).Any(static cell => !string.IsNullOrWhiteSpace(cell));
    }

    // A row whose values overrun the header, or whose location cells are all blank, is reported rather than stored.
    private static IFeature RejectUnplaceableRow(Feature feature, CsvDataRow row, CsvImportOptions? options)
    {
        var (headers, fields, mapping) = row;
        if (row.HasExtraValues)
        {
            return new RejectedSourceRow(feature.Attributes, ImportRowCategories.UnreadableRow, string.Create(
                CultureInfo.InvariantCulture,
                $"The row has {fields.Count} values but the header has {headers.Length} columns, so its values cannot be matched to columns."));
        }

        return feature.Geometry is null && !GeocodesAddresses(mapping, options) && HasOnlyBlankGeometryCells(fields, mapping)
            ? new RejectedSourceRow(feature.Attributes, ImportRowCategories.MissingRequired,
                $"The row has no location: its {string.Join(" and ", GeometryCellHeaders(headers, mapping))} cells are empty.")
            : feature;
    }

    private static bool GeocodesAddresses(CsvColumnMapping mapping, CsvImportOptions? options)
        => mapping.AddressIndex.HasValue && options?.AddressGeocoder is not null;

    // A mapped WKT column or coordinate pair whose cells are all blank: the row has no location to store.
    private static bool HasOnlyBlankGeometryCells(IReadOnlyList<string> fields, CsvColumnMapping mapping)
    {
        var cells = GeometryCellIndexes(mapping);
        return cells.Length > 0 && Array.TrueForAll(cells, index => string.IsNullOrWhiteSpace(GetField(fields, index)));
    }

    private static IEnumerable<string> GeometryCellHeaders(string[] headers, CsvColumnMapping mapping)
        => GeometryCellIndexes(mapping).Where(index => index < headers.Length).Order().Select(index => headers[index]);

    private static int[] GeometryCellIndexes(CsvColumnMapping mapping)
    {
        int?[] cells = mapping.LongitudeIndex.HasValue && mapping.LatitudeIndex.HasValue
            ? [mapping.WktIndex, mapping.LongitudeIndex, mapping.LatitudeIndex]
            : [mapping.WktIndex];
        return [.. cells.OfType<int>()];
    }
}
