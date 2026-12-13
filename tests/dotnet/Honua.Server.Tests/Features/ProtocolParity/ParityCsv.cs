// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Honua.Server.Tests.Features.ProtocolParity;

// Reads a CSV feature table: the layer's object id column, one column per field and a geometry column written as
// GeoJSON or WKT. An empty cell is a null; CSV has no other way to write one.
public static class ParityCsv
{
    private static readonly string[] GeometryColumns = ["geometry", "geom", "wkt", "the_geom", "shape"];

    public static IReadOnlyList<CanonicalFeature> Parse(PublishedParityLayer layer, string body, int srid)
    {
        var rows = ReadRows(body.TrimStart('\uFEFF'));
        var header = rows.FirstOrDefault() ?? [];
        var idColumn = header.FindIndex(name => string.Equals(name, layer.IdField, StringComparison.OrdinalIgnoreCase));
        if (idColumn < 0)
        {
            throw new FormatException($"The CSV header has no id column: {string.Join(',', header)}");
        }

        var geometryColumn = header.FindIndex(static name => GeometryColumns.Contains(name, StringComparer.OrdinalIgnoreCase));
        return rows.Skip(1)
            .Where(static row => row.Any(static cell => cell.Length > 0))
            .Select(row => new CanonicalFeature(
                long.TryParse(row[idColumn], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : -1,
                ParityNormalizer.Attributes(layer.Layer, field => ReadCell(header, row, field)),
                geometryColumn >= 0 ? ReadGeometry(row[geometryColumn], srid) : []))
            .ToArray();
    }

    private static (bool Found, string? Value) ReadCell(List<string> header, List<string> row, ParityField field)
    {
        var column = header.IndexOf(field.Name);
        if (column < 0 || column >= row.Count)
        {
            return (false, null);
        }

        return (true, row[column].Length == 0 ? null : ParityNormalizer.FromText(field, row[column]));
    }

    private static IReadOnlyList<ParityVertex> ReadGeometry(string cell, int srid)
    {
        if (cell.Length == 0)
        {
            return [];
        }

        if (cell.TrimStart().StartsWith('{'))
        {
            using var geometry = JsonDocument.Parse(cell);
            return ParityNormalizer.FromGeoJson(geometry.RootElement, srid);
        }

        return ParityNormalizer.FromWkt(cell, srid);
    }

    private static List<List<string>> ReadRows(string body)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var cell = new StringBuilder();
        for (var index = 0; index < body.Length; index++)
        {
            switch (body[index])
            {
                case '"':
                    index = ReadQuoted(body, index + 1, cell);
                    break;
                case ',':
                    row.Add(Take(cell));
                    break;
                case '\n':
                    row.Add(Take(cell));
                    rows.Add(row);
                    row = [];
                    break;
                case '\r':
                    break;
                default:
                    cell.Append(body[index]);
                    break;
            }
        }

        if (cell.Length > 0 || row.Count > 0)
        {
            row.Add(Take(cell));
            rows.Add(row);
        }

        return rows;
    }

    // Appends a quoted cell's text and returns the index of its closing quote; "" is an escaped quote.
    private static int ReadQuoted(string body, int start, StringBuilder cell)
    {
        for (var index = start; index < body.Length; index++)
        {
            if (body[index] != '"')
            {
                cell.Append(body[index]);
            }
            else if (index + 1 < body.Length && body[index + 1] == '"')
            {
                cell.Append('"');
                index++;
            }
            else
            {
                return index;
            }
        }

        throw new FormatException("The CSV body ends inside a quoted cell.");
    }

    private static string Take(StringBuilder cell)
    {
        var text = cell.ToString();
        cell.Clear();
        return text;
    }
}
