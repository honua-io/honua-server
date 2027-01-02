// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using System.Text.Json;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Infrastructure.Validation;
using Honua.Core.Features.Shared.Services;
using Honua.Core.Geometries;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Helpers;
using Microsoft.Net.Http.Headers;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;

namespace Honua.Import.FileImport;

// Streams the rejected source rows back in the source's own shape, each with the reason it was rejected, so
// the rows can be corrected and imported again as an append. Tabular sources come back as CSV with a wkt
// column; every other source comes back as GeoJSON. A geometry that cannot be written as GeoJSON (for
// example one with NaN coordinates) is returned as its WKT text in the _honua_geometry property.
internal static class ImportRejectedRowsDownload
{
    public const string CsvGeometryColumn = "wkt";
    private const int FlushEvery = 200;
    private const string ProjectedGeometryPrefix = "SRID=";

    public static async Task HandleAsync(HttpContext context)
    {
        if (!AdminDataReadAuthority.CoversEveryLayer(context))
        {
            await AdminResponseWriter.WriteErrorAsync(context, AdminDataReadAuthority.RefusalMessage, StatusCodes.Status403Forbidden)
                .ConfigureAwait(false);
            return;
        }

        if (await ImportReportEndpoints.RequireStoreAsync(context).ConfigureAwait(false) is not { } store
            || await ImportReportEndpoints.FindVisibleReportAsync(context, store).ConfigureAwait(false) is not { } report)
        {
            return;
        }

        var csv = string.Equals(report.SourceFormat, nameof(SupportedFileFormat.Csv), StringComparison.Ordinal);
        var download = new RejectedRowsSource(store, report);
        context.Response.Headers[HeaderNames.ContentDisposition] = new ContentDispositionHeaderValue("attachment")
        {
            FileNameStar = $"{report.Dataset.Table}-rejected-rows.{(csv ? "csv" : "geojson")}",
        }.ToString();
        if (report.RejectedRowsTruncated)
        {
            context.Response.Headers["X-Honua-Rejected-Rows-Truncated"] = "true";
        }

        if (csv)
        {
            await WriteCsvAsync(context, download).ConfigureAwait(false);
        }
        else
        {
            await WriteGeoJsonAsync(context, download).ConfigureAwait(false);
        }
    }

    private sealed record RejectedRowsSource(IImportReportStore Store, ImportReport Report)
    {
        public IAsyncEnumerable<ImportRejectedRow> Rows(CancellationToken cancellationToken)
            => Store.ReadRejectedRowsAsync(Report.ReportId, cancellationToken).Where(static row => HoldsSource(row));

        // A row that could not be read leaves nothing to correct. Its number and reason are in the report.
        private static bool HoldsSource(ImportRejectedRow row) => row.SourcePropertiesJson is not null || row.SourceGeometryWkt is not null;
    }

    private static async Task WriteCsvAsync(HttpContext context, RejectedRowsSource source)
    {
        var cancellationToken = context.RequestAborted;
        var names = await source.Store.ListRejectedPropertyNamesAsync(source.Report.ReportId, cancellationToken).ConfigureAwait(false);
        context.Response.ContentType = "text/csv; charset=utf-8";
        await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false), leaveOpen: true);
        await writer.WriteLineAsync(CsvLine(
                [.. names, CsvGeometryColumn, ImportRejectedRowColumns.Row, ImportRejectedRowColumns.Reason, ImportRejectedRowColumns.Field]))
            .ConfigureAwait(false);
        var written = 0;
        await foreach (var row in source.Rows(cancellationToken).ConfigureAwait(false))
        {
            await writer.WriteLineAsync(CsvLine(CsvValues(row, names))).ConfigureAwait(false);
            if (++written % FlushEvery == 0)
            {
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static string[] CsvValues(ImportRejectedRow row, IReadOnlyList<string> names)
    {
        var values = new string[names.Count + 4];
        using var properties = row.SourcePropertiesJson is null ? null : JsonDocument.Parse(row.SourcePropertiesJson);
        var valuesByName = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in properties?.RootElement.EnumerateObject() ?? default)
        {
            valuesByName[property.Name] = property.Value;
        }

        for (var index = 0; index < names.Count; index++)
        {
            values[index] = valuesByName.TryGetValue(names[index], out var value) ? CsvText(value) : string.Empty;
        }

        values[names.Count] = row.SourceGeometryWkt ?? string.Empty;
        values[names.Count + 1] = row.SourceRow?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
        values[names.Count + 2] = row.Reason;
        values[names.Count + 3] = row.Field ?? string.Empty;
        return values;
    }

    private static string CsvText(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString() ?? string.Empty,
        JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
        _ => value.GetRawText(),
    };

    private static string CsvLine(IEnumerable<string> values)
        => string.Join(',', values.Select(static value => value.Length == 0 ? value : CsvFieldFormatter.Escape(value)));

    private static async Task WriteGeoJsonAsync(HttpContext context, RejectedRowsSource source)
    {
        var cancellationToken = context.RequestAborted;
        context.Response.ContentType = "application/geo+json";
        await using var json = new Utf8JsonWriter(context.Response.Body);
        json.WriteStartObject();
        json.WriteString("type", "FeatureCollection");
        json.WriteStartArray("features");
        var written = 0;
        await foreach (var row in source.Rows(cancellationToken).ConfigureAwait(false))
        {
            WriteFeature(json, row);
            if (++written % FlushEvery == 0)
            {
                await json.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        json.WriteEndArray();
        json.WriteEndObject();
        await json.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void WriteFeature(Utf8JsonWriter json, ImportRejectedRow row)
    {
        var geometry = ReadableGeometryJson(row.SourceGeometryWkt);
        json.WriteStartObject();
        json.WriteString("type", "Feature");
        json.WritePropertyName("geometry");
        if (geometry is null)
        {
            json.WriteNullValue();
        }
        else
        {
            json.WriteRawValue(geometry);
        }

        json.WriteStartObject("properties");
        WriteSourceProperties(json, row.SourcePropertiesJson);
        if (geometry is null && row.SourceGeometryWkt is not null)
        {
            json.WriteString(ImportRejectedRowColumns.GeometryText, row.SourceGeometryWkt);
        }

        WriteReasonProperties(json, row);
        json.WriteEndObject();
        json.WriteEndObject();
    }

    private static void WriteSourceProperties(Utf8JsonWriter json, string? propertiesJson)
    {
        if (propertiesJson is null)
        {
            return;
        }

        using var properties = JsonDocument.Parse(propertiesJson);
        foreach (var property in properties.RootElement.EnumerateObject())
        {
            property.WriteTo(json);
        }
    }

    private static void WriteReasonProperties(Utf8JsonWriter json, ImportRejectedRow row)
    {
        if (row.SourceRow is { } sourceRow)
        {
            json.WriteNumber(ImportRejectedRowColumns.Row, sourceRow);
        }

        json.WriteString(ImportRejectedRowColumns.Reason, row.Reason);
        if (row.Field is not null)
        {
            json.WriteString(ImportRejectedRowColumns.Field, row.Field);
        }
    }

    private static string? ReadableGeometryJson(string? wkt)
    {
        if (wkt is null || wkt.StartsWith(ProjectedGeometryPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        try
        {
            BoundedGeometryNestingGuard.EnsureWktNestingDepth(wkt, "rejected row geometry");
            var geometry = new WKTReader().ReadGeometry(wkt);
            return geometry is not null && HasFiniteCoordinates(geometry) ? new GeoJsonWriter().Write(geometry) : null;
        }
        catch (Exception exception) when (exception is ParseException or ArgumentException)
        {
            return null;
        }
    }

    private static bool HasFiniteCoordinates(Geometry geometry)
        => geometry.Coordinates.All(static coordinate => double.IsFinite(coordinate.X) && double.IsFinite(coordinate.Y));
}
