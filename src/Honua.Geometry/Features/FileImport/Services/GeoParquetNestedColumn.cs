// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Parquet.Schema;

namespace Honua.Core.Features.FileImport.Services;

// Reassembles nested values from Parquet leaf columns (the Dremel record assembly). Every node reads
// the definition and repetition levels of the first leaf below it; writing or skipping a value
// consumes exactly that value's level entries from every leaf below the node.
internal abstract class GeoParquetNestedColumn(int definedLevel)
{
    private const int MaxDepth = 32;

    internal abstract GeoParquetNestedLeaf FirstLeaf { get; }

    internal bool IsNullAtCursor => FirstLeaf.Definition < definedLevel;

    protected int DefinedLevel => definedLevel;

    internal static GeoParquetNestedColumn Build(Field physical, Field annotated)
        => Build(physical, annotated, new ParquetLevels(0, 0));

    internal abstract IEnumerable<GeoParquetNestedLeaf> Leaves();

    internal abstract void Skip();

    internal void Write(Utf8JsonWriter writer, int depth, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (depth > MaxDepth)
        {
            throw new InvalidDataException("GeoParquet nested attributes exceed the supported depth of 32.");
        }
        if (IsNullAtCursor)
        {
            writer.WriteNullValue();
            Skip();
            return;
        }
        WritePresent(writer, depth, cancellationToken);
    }

    protected abstract void WritePresent(Utf8JsonWriter writer, int depth, CancellationToken cancellationToken);

    private static GeoParquetNestedColumn Build(Field physical, Field annotated, ParquetLevels parent)
    {
        var defined = parent with { Definition = parent.Definition + (physical.IsNullable ? 1 : 0) };
        return (physical, annotated) switch
        {
            (DataField { IsArray: true } leaf, DataField annotatedLeaf) => new RepeatedColumn(
                parent.Repeated(), new GeoParquetNestedLeaf(leaf, annotatedLeaf, parent.Repeated().Element())),
            (DataField leaf, DataField annotatedLeaf) => new GeoParquetNestedLeaf(leaf, annotatedLeaf, defined),
            (StructField structure, StructField annotatedStructure) => new StructColumn(defined.Definition, [.. structure.Fields
                .Zip(annotatedStructure.Fields, (field, annotatedField) => (field.Name, Build(field, annotatedField, defined)))]),
            (ListField { Item: DataField { IsArray: true } } list, ListField annotatedList) =>
                Build(list.Item, annotatedList.Item, defined),
            (ListField list, ListField annotatedList) => new RepeatedColumn(
                defined.Repeated(), Build(list.Item, annotatedList.Item, defined.Repeated().Element())),
            (MapField map, MapField annotatedMap) => new MapColumn(
                defined.Repeated(),
                Build(map.Key, annotatedMap.Key, defined.Repeated().Element()) as GeoParquetNestedLeaf
                    ?? throw new NotSupportedException(GeoParquetNestedLeaf.MapKeyMessage),
                Build(map.Value, annotatedMap.Value, defined.Repeated().Element())),
            _ => throw new InvalidDataException("GeoParquet nested column schema is inconsistent.")
        };
    }

    // For a repeated node, Definition is the level at which the node is present and Repetition the
    // level of its elements; each element adds one definition level.
    internal readonly record struct ParquetLevels(int Definition, int Repetition)
    {
        internal ParquetLevels Repeated() => this with { Repetition = Repetition + 1 };

        internal ParquetLevels Element() => this with { Definition = Definition + 1 };
    }

    private sealed class StructColumn(int definedLevel, (string Name, GeoParquetNestedColumn Column)[] fields)
        : GeoParquetNestedColumn(definedLevel)
    {
        internal override GeoParquetNestedLeaf FirstLeaf => fields[0].Column.FirstLeaf;

        internal override IEnumerable<GeoParquetNestedLeaf> Leaves() => fields.SelectMany(field => field.Column.Leaves());

        internal override void Skip()
        {
            foreach (var field in fields)
            {
                field.Column.Skip();
            }
        }

        protected override void WritePresent(Utf8JsonWriter writer, int depth, CancellationToken cancellationToken)
        {
            writer.WriteStartObject();
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (name, column) in fields)
            {
                if (!names.Add(name))
                {
                    throw new InvalidDataException("GeoParquet struct contains duplicate field names.");
                }
                writer.WritePropertyName(name);
                column.Write(writer, depth + 1, cancellationToken);
            }
            writer.WriteEndObject();
        }
    }

    private sealed class RepeatedColumn(ParquetLevels levels, GeoParquetNestedColumn element)
        : GeoParquetNestedColumn(levels.Definition)
    {
        private readonly int _elementRepetition = levels.Repetition;

        internal override GeoParquetNestedLeaf FirstLeaf => element.FirstLeaf;

        internal override IEnumerable<GeoParquetNestedLeaf> Leaves() => element.Leaves();

        internal override void Skip() => element.Skip();

        protected override void WritePresent(Utf8JsonWriter writer, int depth, CancellationToken cancellationToken)
        {
            writer.WriteStartArray();
            if (FirstLeaf.Definition == DefinedLevel)
            {
                Skip();
            }
            else
            {
                do
                {
                    element.Write(writer, depth + 1, cancellationToken);
                }
                while (FirstLeaf.ContinuesAt(_elementRepetition));
            }
            writer.WriteEndArray();
        }
    }

    private sealed class MapColumn(ParquetLevels levels, GeoParquetNestedLeaf key, GeoParquetNestedColumn value)
        : GeoParquetNestedColumn(levels.Definition)
    {
        private readonly int _entryRepetition = levels.Repetition;

        internal override GeoParquetNestedLeaf FirstLeaf => key;

        internal override IEnumerable<GeoParquetNestedLeaf> Leaves() => [key, .. value.Leaves()];

        internal override void Skip()
        {
            key.Skip();
            value.Skip();
        }

        protected override void WritePresent(Utf8JsonWriter writer, int depth, CancellationToken cancellationToken)
        {
            writer.WriteStartObject();
            if (key.Definition == DefinedLevel)
            {
                Skip();
            }
            else
            {
                WriteEntries(writer, depth, cancellationToken);
            }
            writer.WriteEndObject();
        }

        private void WriteEntries(Utf8JsonWriter writer, int depth, CancellationToken cancellationToken)
        {
            var keys = new HashSet<string>(StringComparer.Ordinal);
            do
            {
                var name = key.ReadKey();
                if (!keys.Add(name))
                {
                    throw new InvalidDataException("GeoParquet map contains duplicate keys that cannot be preserved in JSON attributes.");
                }
                writer.WritePropertyName(name);
                value.Write(writer, depth + 1, cancellationToken);
            }
            while (key.ContinuesAt(_entryRepetition));
        }
    }
}
