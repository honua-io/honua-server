// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using NetTopologySuite.Features;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private static void ObserveHiddenSourceProperties(IFeature feature, IDictionary<string, string> warnings)
    {
        if (feature.Attributes.GetNames().FirstOrDefault(static name => name.Equals("geometry", StringComparison.OrdinalIgnoreCase)) is { } name)
        {
            warnings.TryAdd("geometry",
                $"Source property '{name}' conflicts with the importer-owned 'geometry' column. "
                + "Its original value is retained in the stored properties document but is hidden in published features. "
                + "Rename the source property to an unused name such as 'source_geometry' and re-import to publish its values.");
        }

        if (feature is KmlExtendedDataCollisionFeature kmlCollision)
        {
            foreach (var (sourceName, renamedName) in kmlCollision.RenamedExtendedData)
            {
                warnings.TryAdd($"kml_extended:{sourceName}:{renamedName}",
                    $"KML ExtendedData field '{sourceName}' conflicted with the placemark '{sourceName.ToLowerInvariant()}' element and was preserved as '{renamedName}'.");
            }
        }
    }

    private static async Task<HashSet<string>> ReadIncompatibleSourceIdAliasesAsync(
        NpgsqlConnection connection, (string Schema, string Table) target, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT column_name FROM information_schema.columns
            WHERE table_schema = @schema AND table_name = @table
              AND (data_type <> 'text' OR column_name <> lower(column_name))
            """, connection);
        command.Parameters.AddWithValue("schema", target.Schema);
        command.Parameters.AddWithValue("table", target.Table);
        var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            occupied.Add(reader.GetString(0));
        }
        return occupied;
    }

    private static async Task<List<string>> ReadNumberColumnsAsync(
        NpgsqlConnection connection, (string Schema, string Table) target, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("""
            SELECT column_name::text FROM information_schema.columns
            WHERE table_schema = @schema AND table_name = @table
              AND data_type IN ('bigint', 'double precision', 'numeric')
            """, connection);
        command.Parameters.AddWithValue("schema", target.Schema);
        command.Parameters.AddWithValue("table", target.Table);
        var columns = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add(reader.GetString(0));
        }

        return columns;
    }

    // Every format keeps a source 'id' as 'source_id' (or the next free name), because 'id' is the generated feature
    // key. Repeated source ids are reported, not refused: the generated key stays the identity of each row.
    private sealed class SourceIdColumn(CsvGeometryDiagnostics? csvHeaders, HashSet<string> incompatible)
    {
        private const int MaxTrackedIds = 200_000;
        private const int MaxTrackedIdLength = 256;
        private const int MaxListedDuplicates = 5;
        private const int MaxNamesBeforeAlias = 1_000;
        private const string AliasName = "source_id";

        private readonly Dictionary<string, int> _firstRows = new(StringComparer.Ordinal);
        private readonly List<(string Value, int FirstRow, int Row)> _duplicates = [];
        private readonly HashSet<string> _namesBeforeAlias = new(StringComparer.OrdinalIgnoreCase);
        private int _duplicateRows;
        private string? _alias;
        private string? _movedOwnAlias;
        private readonly SortedSet<string> _movedPropertyIds = new(StringComparer.Ordinal);

        public void Preserve(IFeature feature, int sourceRow, ImportTypedColumnInference inference)
        {
            var sourceName = feature.Attributes?.GetNames().FirstOrDefault(static name => name.Equals("id", StringComparison.OrdinalIgnoreCase));
            if (feature is GeoJsonPropertyIdFeature moved && _movedPropertyIds.Count < MaxListedDuplicates)
            {
                _movedPropertyIds.Add(moved.MovedPropertyName);
            }

            _alias ??= ResolveAlias(feature, sourceName);
            if (_alias is null || feature.Attributes is null)
            {
                NoteNamesBeforeAlias(feature.Attributes);
                return;
            }

            var value = sourceName is null ? null : feature.Attributes[sourceName];
            var textValue = value is null or DBNull ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
            NoteRepeat(textValue, sourceRow);
            MoveOwnAliasValue(feature.Attributes);
            feature.Attributes.Add(_alias, textValue);
            // Reserve the identity alias before the optional attribute promotion cap.
            inference.ObserveText(_alias);
        }

        // A later feature can carry its own property under the alias the first feature chose. That value moves to
        // 'source_<alias>', the name a colliding source column gets elsewhere, so the alias holds only source ids.
        private void MoveOwnAliasValue(IAttributesTable attributes)
        {
            if (!attributes.Exists(_alias!))
            {
                return;
            }

            var destination = "source_" + _alias;
            for (var suffix = 2; attributes.Exists(destination); suffix++)
            {
                destination = "source_" + _alias + "_" + suffix.ToString(CultureInfo.InvariantCulture);
            }

            _movedOwnAlias ??= destination;
            var own = attributes[_alias!];
            attributes.DeleteAttribute(_alias!);
            attributes.Add(destination, own);
        }

        // Features before the first source 'id' publish their properties too, so the alias avoids their names.
        private void NoteNamesBeforeAlias(IAttributesTable? attributes)
        {
            foreach (var name in attributes?.GetNames() ?? [])
            {
                if (name.StartsWith(AliasName, StringComparison.OrdinalIgnoreCase) && _namesBeforeAlias.Count < MaxNamesBeforeAlias)
                {
                    _namesBeforeAlias.Add(name);
                }
            }
        }

        public IEnumerable<string> Warnings(IReadOnlyList<ImportTypedColumn> columns)
        {
            if (_alias is null)
            {
                yield break;
            }

            var source = csvHeaders is null ? "source 'id' property" : "CSV 'id' column";
            yield return columns.Any(column => column.Name.Equals(_alias, StringComparison.OrdinalIgnoreCase))
                ? $"The {source} is available as '{_alias}'; 'id' is the generated feature key."
                : $"The {source} values were preserved in properties as '{_alias}', but the column could not be promoted; 'id' is the generated feature key.";
            if (_movedPropertyIds.Count > 0)
            {
                yield return $"Some features carry both a top-level 'id' and a 'properties.id'; the top-level id is in '{_alias}' "
                    + $"and the property was kept as {string.Join(", ", _movedPropertyIds.Select(static name => $"'{name}'"))}.";
            }

            if (_movedOwnAlias is not null)
            {
                yield return $"Some features carry their own '{_alias}' property; it was kept as '{_movedOwnAlias}' because '{_alias}' holds the {source} values.";
            }

            if (_duplicateRows > 0)
            {
                var listed = string.Join("; ", _duplicates.Select(static repeat => string.Create(
                    CultureInfo.InvariantCulture, $"'{repeat.Value}' (rows {repeat.FirstRow} and {repeat.Row})")));
                yield return string.Create(CultureInfo.InvariantCulture,
                    $"{_duplicateRows} row(s) repeat a {source} value used by an earlier row: {listed}{(_duplicateRows > _duplicates.Count ? "; ..." : string.Empty)}. ")
                    + $"Every row was kept with its own generated 'id', and '{_alias}' holds the repeated values.";
            }
        }

        private string? ResolveAlias(IFeature feature, string? sourceName)
        {
            var headers = csvHeaders?.Headers ?? feature.Attributes?.GetNames() ?? [];
            if (csvHeaders is null ? sourceName is null : !headers.Any(static name => name.Equals("id", StringComparison.OrdinalIgnoreCase)))
            {
                return null;
            }

            var occupied = new HashSet<string>(headers, StringComparer.OrdinalIgnoreCase);
            occupied.UnionWith(incompatible);
            occupied.UnionWith(_namesBeforeAlias);
            var alias = AliasName;
            for (var suffix = 2; occupied.Contains(alias); suffix++)
            {
                alias = AliasName + "_" + suffix.ToString(CultureInfo.InvariantCulture);
            }

            return alias;
        }

        private void NoteRepeat(string? value, int sourceRow)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaxTrackedIdLength || _firstRows.Count >= MaxTrackedIds && !_firstRows.ContainsKey(value))
            {
                return;
            }

            if (_firstRows.TryAdd(value, sourceRow))
            {
                return;
            }

            _duplicateRows++;
            if (_duplicates.Count < MaxListedDuplicates)
            {
                _duplicates.Add((value, _firstRows[value], sourceRow));
            }
        }
    }
}
