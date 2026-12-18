// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers;
using System.Text.Json;
using Honua.Core.Features.Import.Domain;
using Parquet;
using Parquet.Schema;

namespace Honua.Core.Features.FileImport.Services;

internal static class GeoParquetNestedAttributeReader
{
    private static readonly ParquetOptions CalendarDates = new() { UseDateOnlyTypeForDates = true };

    internal static async Task<Dictionary<string, List<JsonElement?>>> ReadRowGroupAsync(
        Stream stream, string[] names, int rowGroup, ImportLimits limits, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, List<JsonElement?>>(StringComparer.Ordinal);
        if (names.Length == 0)
        {
            return result;
        }

        // The annotated schema says how to format each leaf; the physical reader supplies its raw values.
        var (annotatedStream, physicalStream) = ParquetNetCompatibleFooter.CreateAnnotatedAndPhysicalStreams(stream);
        await using var annotatedScope = annotatedStream;
        await using var physicalScope = physicalStream;
        using var annotated = await OpenAsync(annotatedStream, cancellationToken);
        using var physical = await OpenAsync(physicalStream, cancellationToken);
        using var rows = physical.OpenRowGroupReader(rowGroup);
        var rowGroupRead = new RowGroupRead(rows, new MemoryBudget(limits.MaxMemoryBytes));
        foreach (var name in names)
        {
            var column = GeoParquetNestedColumn.Build(TopLevelField(physical.Schema, name), TopLevelField(annotated.Schema, name));
            result.Add(name, await ReadColumnAsync(column, rowGroupRead, cancellationToken));
        }
        return result;
    }

    private static async Task<List<JsonElement?>> ReadColumnAsync(
        GeoParquetNestedColumn column, RowGroupRead rowGroupRead, CancellationToken cancellationToken)
    {
        var (rows, budget) = rowGroupRead;
        var leaves = column.Leaves().ToArray();
        long columnBytes = 0;
        foreach (var leaf in leaves)
        {
            columnBytes += await leaf.ReadAsync(rows, cancellationToken);
            budget.HoldColumnData(columnBytes);
        }

        var values = new List<JsonElement?>();
        for (var row = 0L; row < rows.RowCount; row++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (column.IsNullAtCursor)
            {
                column.Skip();
                values.Add(null);
                continue;
            }
            values.Add(budget.Retain(writer => column.Write(writer, 0, cancellationToken)));
        }

        if (!leaves.All(leaf => leaf.IsFullyRead))
        {
            throw new InvalidDataException("GeoParquet nested column has more values than its row group.");
        }
        foreach (var leaf in leaves)
        {
            leaf.Release();
        }
        return values;
    }

    private static Field TopLevelField(ParquetSchema schema, string name)
        => schema.Fields.FirstOrDefault(field => string.Equals(field.Name, name, StringComparison.Ordinal))
           ?? throw new InvalidDataException($"GeoParquet nested column '{name}' not found in schema.");

    private static Task<ParquetReader> OpenAsync(Stream parquet, CancellationToken cancellationToken)
        => ParquetReader.CreateAsync(parquet, CalendarDates, leaveStreamOpen: true, cancellationToken: cancellationToken);

    private sealed record RowGroupRead(ParquetRowGroupReader Rows, MemoryBudget Budget);

    // Retained JSON is counted at four times its UTF-8 size for the JsonDocument that holds it.
    private sealed class MemoryBudget(long maxMemoryBytes)
    {
        private const int RetainedBytesPerJsonByte = 4;
        private long _columnBytes;
        private long _jsonBytes;

        internal void HoldColumnData(long columnBytes)
        {
            _columnBytes = columnBytes;
            if (maxMemoryBytes > 0 && _columnBytes + _jsonBytes > maxMemoryBytes)
            {
                throw new InvalidDataException("GeoParquet nested column data and retained nested attributes exceed ImportLimits.MaxMemoryBytes.");
            }
        }

        internal JsonElement Retain(Action<Utf8JsonWriter> write)
        {
            var remaining = maxMemoryBytes > 0
                ? Math.Max(0, (maxMemoryBytes - _columnBytes - _jsonBytes) / RetainedBytesPerJsonByte)
                : int.MaxValue;
            var bytes = new BoundedBufferWriter(checked((int)Math.Min(int.MaxValue, remaining)));
            using (var writer = new Utf8JsonWriter(bytes))
            {
                write(writer);
            }
            _jsonBytes = checked(_jsonBytes + bytes.WrittenCount * (long)RetainedBytesPerJsonByte);
            if (maxMemoryBytes > 0 && _jsonBytes > maxMemoryBytes)
            {
                throw new InvalidDataException("GeoParquet nested attributes exceed ImportLimits.MaxMemoryBytes for a row group.");
            }
            using var document = JsonDocument.Parse(bytes.WrittenMemory);
            return document.RootElement.Clone();
        }
    }

    private sealed class BoundedBufferWriter(int maximumBytes) : IBufferWriter<byte>
    {
        private const int InitialBytes = 256;
        private byte[] _buffer = new byte[Math.Min(InitialBytes, maximumBytes)];
        public int WrittenCount { get; private set; }
        public ReadOnlyMemory<byte> WrittenMemory => _buffer.AsMemory(0, WrittenCount);
        public void Advance(int count)
        {
            if (count < 0 || count > _buffer.Length - WrittenCount)
            {
                throw new ArgumentOutOfRangeException(nameof(count));
            }
            WrittenCount += count;
        }
        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            Validate(sizeHint);
            var required = checked(WrittenCount + Math.Max(1, sizeHint));
            if (required > _buffer.Length)
            {
                var capacity = (int)Math.Min(maximumBytes, Math.Max((long)required, _buffer.Length * 2L));
                Array.Resize(ref _buffer, capacity);
            }
            return _buffer.AsMemory(WrittenCount);
        }
        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
        private void Validate(int sizeHint)
        {
            if (Math.Max(1, sizeHint) > maximumBytes - WrittenCount)
            {
                throw new InvalidDataException("GeoParquet nested JSON allocation exceeds ImportLimits.MaxMemoryBytes.");
            }
        }
    }
}
