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
        var lines = csv.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var index = SplitCsv(lines[0]).IndexOf(column);
        return [.. lines.Skip(1).Select(line => SplitCsv(line)[index])];
    }

    public static string CorrectCsv(IReadOnlyList<RejectedDownloadRow> rows)
        => "name,wkt\n" + string.Concat(rows.Select(row =>
            $"{row.Name},\"{ImportReportTestFiles.Square(row.SourceRow * 10)}\"\n"));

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

    private static List<string> SplitCsv(string line)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (character == '"' && quoted && index + 1 < line.Length && line[index + 1] == '"')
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
            else if (character != '\r')
            {
                field.Append(character);
            }
        }

        fields.Add(field.ToString());
        return fields;
    }
}
