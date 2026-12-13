// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using Parquet;
using Parquet.Data;
using Parquet.Schema;
using ArrowField = Apache.Arrow.Field;
using ArrowSchema = Apache.Arrow.Schema;
using ParquetField = Parquet.Schema.Field;

namespace Honua.Infrastructure.Services;

internal sealed record ArrowParquetWriteOptions
{
    public required ArrowSchema Schema { get; init; }

    public int? RowsPerRowGroup { get; init; }

    // A buffered row group closes early once its string and binary values reach this size.
    public long MaxBufferedValueBytes { get; init; } = 64L * 1024 * 1024;

    public bool CompressWithZstd { get; init; }

    public Action<RecordBatch, int, int>? OnRowsAppended { get; init; }

    public Action? OnRowGroupWritten { get; init; }
}

// Encodes Arrow record batches as Parquet with the managed Parquet.Net encoder. The footer keeps the Arrow
// schema under ARROW:schema, as Arrow writers do, so Arrow readers restore the time zone, the geometry
// extension type and every field's metadata from the declared schema rather than from the Parquet types.
// Rows are copied out of each batch as it is written, so callers may dispose a batch once the call returns.
internal sealed class ArrowParquetFileWriter : IAsyncDisposable
{
    internal const string ArrowSchemaMetadataKey = "ARROW:schema";

    // Arrow writers cap a row group at 1 Mi rows when the caller sets no length.
    private const int DefaultMaxRowGroupLength = 1024 * 1024;

    private readonly ParquetWriter _writer;
    private readonly ColumnBuffer[] _columns;
    private readonly int _maxRowGroupLength;
    private int _bufferedRows;
    private long _bufferedValueBytes;
    private readonly long _maxBufferedValueBytes;
    private readonly Action<RecordBatch, int, int>? _onRowsAppended;
    private readonly Action? _onRowGroupWritten;
    private bool _closed;

    private ArrowParquetFileWriter(ParquetWriter writer, ColumnBuffer[] columns, ArrowParquetWriteOptions options)
    {
        _writer = writer;
        _columns = columns;
        _maxRowGroupLength = options.RowsPerRowGroup ?? DefaultMaxRowGroupLength;
        _maxBufferedValueBytes = options.MaxBufferedValueBytes;
        _onRowsAppended = options.OnRowsAppended;
        _onRowGroupWritten = options.OnRowGroupWritten;
    }

    public static async Task<ArrowParquetFileWriter> CreateAsync(
        Stream stream, ArrowParquetWriteOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(options);
        var schema = options.Schema;

        var columns = schema.FieldsList.Select(ColumnBuffer.For).ToArray();
        var parquetSchema = new ParquetSchema(columns.Select(column => column.ParquetField));
        var writer = await ParquetWriter.CreateAsync(parquetSchema, stream, ArrowParquetTypes.Options, append: false,
            cancellationToken).ConfigureAwait(false);
        writer.CompressionMethod = options.CompressWithZstd ? CompressionMethod.Zstd : CompressionMethod.None;
        writer.CustomMetadata = FileMetadata(schema);
        return new ArrowParquetFileWriter(writer, columns, options);
    }

    // Writes the batch as complete row groups of at most maxRows rows each.
    public async Task WriteRecordBatchAsync(RecordBatch batch, int maxRows, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        await FlushBufferedRowsAsync(cancellationToken).ConfigureAwait(false);
        var groupLength = Math.Max(1, Math.Min(maxRows, _maxRowGroupLength));
        for (var start = 0; start < batch.Length; start += groupLength)
        {
            var count = Math.Min(groupLength, batch.Length - start);
            Append(batch, start, count);
            await WriteRowGroupAsync(count, cancellationToken).ConfigureAwait(false);
        }
    }

    // Adds the batch to the open row group, closing each group once it holds the configured row count or
    // its buffered string and binary values reach the configured MaxBufferedValueBytes, so large geometries cannot hold a
    // whole row group of decoded values in memory.
    public async Task WriteBufferedRecordBatchAsync(RecordBatch batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        var start = 0;
        while (start < batch.Length)
        {
            var count = Math.Min(_maxRowGroupLength - _bufferedRows, batch.Length - start);
            Append(batch, start, count);
            _bufferedValueBytes += VariableLengthBytes(batch, start, count);
            start += count;
            if (_bufferedRows == _maxRowGroupLength || _bufferedValueBytes >= _maxBufferedValueBytes)
            {
                await WriteRowGroupAsync(_bufferedRows, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async Task CloseAsync(CancellationToken cancellationToken)
    {
        if (_closed)
        {
            return;
        }

        await FlushBufferedRowsAsync(cancellationToken).ConfigureAwait(false);
        _closed = true;
        await _writer.DisposeAsync().ConfigureAwait(false);
    }

    // Disposing an unclosed writer abandons the file: the caller is already failing and discards the spool,
    // so a footer that cannot be written after a failed row group must not replace the caller's error.
    public async ValueTask DisposeAsync()
    {
        if (_closed)
        {
            return;
        }

        _closed = true;
        try
        {
            await _writer.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException or NotSupportedException)
        {
            // Abandoned output; the original failure propagates from the caller.
        }
    }

    private void Append(RecordBatch batch, int start, int count)
    {
        for (var i = 0; i < _columns.Length; i++)
        {
            _columns[i].Append(batch.Column(i), start, count);
        }

        _onRowsAppended?.Invoke(batch, start, count);
        _bufferedRows += count;
    }

    private Task FlushBufferedRowsAsync(CancellationToken cancellationToken)
        => _bufferedRows == 0 ? Task.CompletedTask : WriteRowGroupAsync(_bufferedRows, cancellationToken);

    private async Task WriteRowGroupAsync(int rows, CancellationToken cancellationToken)
    {
        using (var rowGroup = _writer.CreateRowGroup())
        {
            foreach (var column in _columns)
            {
                foreach (var data in column.Drain())
                {
                    await rowGroup.WriteColumnAsync(data, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        _bufferedRows -= rows;
        _bufferedValueBytes = 0;
        _onRowGroupWritten?.Invoke();
    }

    private static long VariableLengthBytes(RecordBatch batch, int start, int count)
    {
        long bytes = 0;
        for (var i = 0; i < batch.ColumnCount; i++)
        {
            if (batch.Column(i) is BinaryArray values)
            {
                var offsets = values.ValueOffsets;
                bytes += offsets[start + count] - offsets[start];
            }
        }

        return bytes;
    }

    private static Dictionary<string, string> FileMetadata(ArrowSchema schema)
    {
        var metadata = schema.Metadata is null
            ? new Dictionary<string, string>(StringComparer.Ordinal)
            : new Dictionary<string, string>(schema.Metadata, StringComparer.Ordinal);
        metadata[ArrowSchemaMetadataKey] = SerializeArrowSchema(schema);
        return metadata;
    }

    // The same encoding Arrow writers store: the base64 IPC schema message, continuation marker included.
    private static string SerializeArrowSchema(ArrowSchema schema)
    {
        using var buffer = new MemoryStream();
        using (var writer = new ArrowStreamWriter(buffer, schema, leaveOpen: true))
        {
            writer.WriteStart();
        }

        return Convert.ToBase64String(buffer.GetBuffer(), 0, checked((int)buffer.Length));
    }

    // Accumulates one top-level Arrow field until its row group is written.
    private abstract class ColumnBuffer
    {
        public abstract ParquetField ParquetField { get; }

        public abstract void Append(IArrowArray array, int start, int count);

        public abstract IEnumerable<DataColumn> Drain();

        public static ColumnBuffer For(ArrowField field) => field.DataType switch
        {
            StructType structType => new StructBuffer(field, structType),
            _ => new LeafBuffer(ArrowParquetTypes.LeafFor(field)),
        };
    }

    private sealed class LeafBuffer(ArrowParquetTypes.LeafColumn leaf) : ColumnBuffer
    {
        public override ParquetField ParquetField => leaf.Field;

        public override void Append(IArrowArray array, int start, int count)
        {
            for (var row = start; row < start + count; row++)
            {
                leaf.Append(array, row);
            }
        }

        public override IEnumerable<DataColumn> Drain()
        {
            yield return new DataColumn(leaf.Field, leaf.TakeAll());
        }
    }

    // A struct of flat children, such as the GeoParquet bbox covering column. Each child is written with
    // definition levels that tell an absent struct from a present struct whose child is absent.
    private sealed class StructBuffer : ColumnBuffer
    {
        private readonly ArrowParquetTypes.LeafColumn[] _children;
        private readonly List<bool> _present = [];
        private readonly bool _nullable;

        public StructBuffer(ArrowField field, StructType type)
        {
            if (!field.IsNullable)
            {
                throw new NotSupportedException($"Struct column '{field.Name}' must be nullable to be encoded as Parquet.");
            }

            _nullable = field.IsNullable;
            _children = type.Fields.Select(ArrowParquetTypes.LeafFor).ToArray();
            ParquetField = new StructField(field.Name, _children.Select(child => (ParquetField)child.Field).ToArray());
        }

        public override ParquetField ParquetField { get; }

        public override void Append(IArrowArray array, int start, int count)
        {
            var structArray = (StructArray)array;
            for (var row = start; row < start + count; row++)
            {
                var present = !structArray.IsNull(row);
                _present.Add(present);
                for (var child = 0; child < _children.Length; child++)
                {
                    if (present)
                    {
                        _children[child].Append(structArray.Fields[child], row);
                    }
                    else
                    {
                        _children[child].AppendNull();
                    }
                }
            }
        }

        public override IEnumerable<DataColumn> Drain()
        {
            var structLevel = _nullable ? 1 : 0;
            foreach (var child in _children)
            {
                var leafLevel = structLevel + (child.Field.IsNullable ? 1 : 0);
                var levels = new int[_present.Count];
                for (var row = 0; row < levels.Length; row++)
                {
                    levels[row] = !_present[row] ? 0 : child.IsNull(row) ? structLevel : leafLevel;
                }

                yield return new DataColumn(child.Field, child.TakeDefined(), definitionLevels: levels, repetitionLevels: null);
            }

            _present.Clear();
        }
    }
}
