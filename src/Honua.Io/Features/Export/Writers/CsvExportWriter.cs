// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Shared.Services;
using Honua.Infrastructure.Helpers;
using Honua.Infrastructure.Services;
using NetTopologySuite.IO;

namespace Honua.Io.Export.Writers;

internal static class CsvExportWriter
{
    private const int FlushInterval = 32;

    [ThreadStatic]
    private static WKTWriter? _wktWriter;

    // WKT can carry both elevation and measure ordinates. The default writer is
    // XY-only and silently drops them after the WKB reader has preserved them.
    private static WKTWriter WktWriter => _wktWriter ??= new WKTWriter(4);

    public static async Task<int> WriteAsync(
        Stream output,
        IAsyncEnumerable<Feature> features,
        ExportField[] fields,
        CancellationToken cancellationToken)
    {
        await using var writer = new StreamWriter(output, Encoding.UTF8, bufferSize: 8192, leaveOpen: true);

        // Header row
        var usedNames = fields.Select(static field => field.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var geometryHeader = ColumnNameReservation.Reserve("WKT", usedNames);
        var sb = new StringBuilder();
        for (var i = 0; i < fields.Length; i++)
        {
            if (i > 0) sb.Append(',');
            sb.Append(EscapeCsvField(fields[i].Name));
        }
        sb.Append(',');
        sb.Append(EscapeCsvField(geometryHeader));
        await writer.WriteLineAsync(sb.ToString()).ConfigureAwait(false);

        var rowCount = 0;
        await foreach (var feature in features.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            sb.Clear();
            for (var i = 0; i < fields.Length; i++)
            {
                if (i > 0) sb.Append(',');
                feature.Attributes.TryGetValue(fields[i].Name, out var value);
                sb.Append(FormatCsvValue(value, fields[i].Type));
            }

            sb.Append(',');
            sb.Append(FormatGeometry(feature.Geometry));

            await writer.WriteLineAsync(sb.ToString()).ConfigureAwait(false);

            if (++rowCount % FlushInterval == 0)
            {
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
        return rowCount;
    }

    private static string FormatGeometry(byte[]? wkb)
    {
        if (wkb is null || wkb.Length == 0)
            return string.Empty;

        var geometry = WkbReaderCache.Get().Read(wkb);
        return EscapeCsvField(WktWriter.Write(geometry));
    }

    private static string FormatCsvValue(object? value, ExportFieldType fieldType)
    {
        if (value is null or DBNull)
            return string.Empty;

        return value switch
        {
            _ when fieldType == ExportFieldType.Date && StoredTemporalValues.ToUtcInstant(value) is { } day
                => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            not (DateTime or DateTimeOffset) when fieldType == ExportFieldType.DateTime
                && StoredTemporalValues.ToUtcInstant(value) is { } instant
                => instant.UtcDateTime.ToString("O", CultureInfo.InvariantCulture),
            string s => EscapeCsvField(s),
            DateTime dt => EscapeCsvField(dt.ToString("O", CultureInfo.InvariantCulture)),
            DateTimeOffset dto => EscapeCsvField(dto.ToString("O", CultureInfo.InvariantCulture)),
            double d => d.ToString("G", CultureInfo.InvariantCulture),
            float f => f.ToString("G", CultureInfo.InvariantCulture),
            decimal dec => dec.ToString("G", CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            byte[] bytes => EscapeCsvField(Convert.ToBase64String(bytes)),
            _ => EscapeCsvField(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty)
        };
    }

    private static string EscapeCsvField(string value) => CsvFieldFormatter.Escape(value);
}
