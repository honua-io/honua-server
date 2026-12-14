// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using Parquet;
using Parquet.Data;
using Parquet.Schema;

namespace Honua.Core.Features.FileImport.Services;

// One Parquet leaf column of a nested attribute, read as physical values, with a cursor over its
// level entries and over its non-null values.
internal sealed class GeoParquetNestedLeaf : GeoParquetNestedColumn
{
    internal const string MapKeyMessage = "GeoParquet maps require non-null string keys for lossless JSON attributes.";

    private readonly DataField _physical;
    private readonly GeoParquetNestedScalarWriter _scalarWriter;
    private DataColumn? _column;
    private int _levelIndex;
    private int _valueIndex;

    internal GeoParquetNestedLeaf(DataField physical, DataField annotated, ParquetLevels levels)
        : base(levels.Definition)
    {
        if (physical.MaxDefinitionLevel != levels.Definition || physical.MaxRepetitionLevel != levels.Repetition)
        {
            throw new InvalidDataException("GeoParquet nested column levels do not match its schema.");
        }
        _physical = physical;
        _scalarWriter = new GeoParquetNestedScalarWriter(
            annotated.SchemaElement ?? throw new InvalidDataException("GeoParquet nested column has no schema element."));
    }

    internal override GeoParquetNestedLeaf FirstLeaf => this;

    internal int Definition => Column.DefinitionLevels is { } levels ? levels[CurrentLevel] : DefinedLevel;

    internal bool IsFullyRead => _levelIndex == Column.NumValues;

    private DataColumn Column => _column ?? throw new InvalidOperationException("GeoParquet nested column has not been read.");

    private int CurrentLevel => _levelIndex < Column.NumValues
        ? _levelIndex
        : throw new InvalidDataException("GeoParquet nested column has fewer values than its row group.");

    private int CurrentValue => _valueIndex < Column.DefinedData.Length
        ? _valueIndex
        : throw new InvalidDataException("GeoParquet nested column has fewer values than its definition levels.");

    internal async Task<long> ReadAsync(ParquetRowGroupReader rowGroup, CancellationToken cancellationToken)
    {
        var chunkMeta = rowGroup.GetMetadata(_physical)?.MetaData;
        if (chunkMeta is not null
            && (chunkMeta.TotalUncompressedSize < 0
                || chunkMeta.TotalCompressedSize < 0
                || chunkMeta.NumValues < 0))
        {
            throw new InvalidDataException("GeoParquet nested column contains negative metadata sizes or value counts.");
        }

        _column = await rowGroup.ReadColumnAsync(_physical, cancellationToken).ConfigureAwait(false);
        _levelIndex = 0;
        _valueIndex = 0;
        return EstimateBytes(_column);
    }

    internal void Release() => _column = null;

    internal bool ContinuesAt(int repetition)
        => _levelIndex < Column.NumValues && Column.RepetitionLevels is { } levels && levels[_levelIndex] == repetition;

    internal string ReadKey()
    {
        if (Definition < DefinedLevel ||
            _scalarWriter.ReadText(Column.DefinedData, CurrentValue) is not { } key)
        {
            throw new NotSupportedException(MapKeyMessage);
        }
        Advance();
        return key;
    }

    internal override IEnumerable<GeoParquetNestedLeaf> Leaves() => [this];

    internal override void Skip() => _levelIndex = CurrentLevel + 1;

    protected override void WritePresent(Utf8JsonWriter writer, int depth, CancellationToken cancellationToken)
    {
        _scalarWriter.Write(writer, Column.DefinedData, CurrentValue);
        Advance();
    }

    private void Advance()
    {
        _levelIndex = CurrentLevel + 1;
        _valueIndex++;
    }

    // Fixed-width values are at most eight bytes here: decimals, times and timestamps are read as
    // their physical integers.
    private static long EstimateBytes(DataColumn column)
    {
        var levels = (long)((column.DefinitionLevels?.Length ?? 0) + (column.RepetitionLevels?.Length ?? 0)) * sizeof(int);
        var values = column.DefinedData switch
        {
            string?[] strings => strings.Sum(value => (long)(value?.Length ?? 0) * sizeof(char)),
            byte[]?[] bytes => bytes.Sum(value => (long)(value?.Length ?? 0)),
            var other => (long)other.Length * sizeof(long)
        };
        return levels + values;
    }
}
