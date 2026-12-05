// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Honua.Server.Tests.Import;

internal sealed record RejectedDownloadRow(string Name, int SourceRow, string Reason);

// Reads a rejected-rows download the way a person would, then "fixes" each row by giving it a valid
// square and dropping the added reason columns, ready to import again as an append.
internal static class ImportReportRoundTrip
{
    private const string Prefix = "_honua_";

    public static IReadOnlyList<RejectedDownloadRow> ReadCsv(string csv)
    {
        var names = ReadCsvColumn(csv, "name");
        var rows = ReadCsvColumn(csv, "_honua_row");
        var reasons = ReadCsvColumn(csv, "_honua_reason");
        return [.. names.Select((name, index) => new RejectedDownloadRow(
            name, int.Parse(rows[index], CultureInfo.InvariantCulture), reasons[index]))];
    }

    public static IReadOnlyList<string> ReadCsvColumn(string csv, string column)
    {
        var records = ReadRecords(csv);
        var index = records[0].IndexOf(column);
        return [.. records.Skip(1).Select(fields => fields[index])];
    }

    public static string CorrectCsv(IReadOnlyList<RejectedDownloadRow> rows)
        => "name,wkt\n" + string.Concat(rows.Select(row =>
            $"{row.Name},\"{ImportReportTestFiles.Square(row.SourceRow * 10)}\"\n"));

    // Keeps every source value exactly as downloaded, gives each row a valid square and drops the added columns.
    public static string CorrectCsvKeepingValues(string csv)
    {
        var records = ReadRecords(csv);
        var header = records[0];
        var kept = Enumerable.Range(0, header.Count).Where(index => !header[index].StartsWith(Prefix, StringComparison.Ordinal)).ToArray();
        var geometry = header.IndexOf("wkt");
        var row = header.IndexOf("_honua_row");
        var corrected = new StringBuilder(string.Join(',', kept.Select(index => header[index]))).Append('\n');
        foreach (var fields in records.Skip(1))
        {
            fields[geometry] = ImportReportTestFiles.Square(int.Parse(fields[row], CultureInfo.InvariantCulture) * 10);
            corrected.Append(string.Join(',', kept.Select(index => Quote(fields[index])))).Append('\n');
        }

        return corrected.ToString();
    }

    public static string Quote(string value) => $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    public static IReadOnlyList<RejectedDownloadRow> ReadGeoJson(string geoJson)
    {
        var features = JsonNode.Parse(geoJson)!["features"]!.AsArray();
        return [.. features.Select(feature => feature!["properties"]!).Select(properties => new RejectedDownloadRow(
            properties["name"]!.GetValue<string>(),
            properties["_honua_row"]!.GetValue<int>(),
            properties["_honua_reason"]!.GetValue<string>()))];
    }

    public static string CorrectGeoJson(string geoJson)
    {
        var collection = JsonNode.Parse(geoJson)!.AsObject();
        foreach (var feature in collection["features"]!.AsArray())
        {
            var properties = feature!["properties"]!.AsObject();
            var row = properties["_honua_row"]!.GetValue<int>() * 10;
            foreach (var added in properties.Select(static pair => pair.Key).Where(static key => key.StartsWith(Prefix, StringComparison.Ordinal)).ToArray())
            {
                properties.Remove(added);
            }

            feature["geometry"] = JsonNode.Parse(FormattableString.Invariant(
                $"{{\"type\":\"Polygon\",\"coordinates\":[[[{row},{row}],[{row + 1},{row}],[{row + 1},{row + 1}],[{row},{row + 1}],[{row},{row}]]]}}"));
        }

        return collection.ToJsonString();
    }

    // A quoted field may hold commas, doubled quotes and line breaks; a record ends at an unquoted line feed.
    private static List<List<string>> ReadRecords(string csv)
    {
        var records = new List<List<string>>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < csv.Length; index++)
        {
            var character = csv[index];
            if (character == '"' && quoted && index + 1 < csv.Length && csv[index + 1] == '"')
            {
                field.Append('"');
                index++;
            }
            else if (character == '"')
            {
                quoted = !quoted;
            }
            else if (character == ',' && !quoted)
            {
                fields.Add(field.ToString());
                field.Clear();
            }
            else if (character == '\n' && !quoted)
            {
                fields.Add(field.ToString());
                field.Clear();
                records.Add(fields);
                fields = [];
            }
            else if (character != '\r' || quoted)
            {
                field.Append(character);
            }
        }

        return records;
    }
}
