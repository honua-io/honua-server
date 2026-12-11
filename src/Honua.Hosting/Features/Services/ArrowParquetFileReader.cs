// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using Parquet;
using Parquet.Data;
using ArrowField = Apache.Arrow.Field;
using ArrowSchema = Apache.Arrow.Schema;

namespace Honua.Infrastructure.Services;

// Reads a file ArrowParquetFileWriter wrote back into Arrow record batches, one per row group, typed by
// the Arrow schema stored in its footer. Each batch is disposed once its handler returns.
internal static class ArrowParquetFileReader
{
    public static async Task ForEachRowGroupAsync(
        Stream stream, Func<RecordBatch, Task> handleBatch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(handleBatch);
        using var reader = await ParquetReader.CreateAsync(stream, ArrowParquetTypes.Options, leaveStreamOpen: true,
            cancellationToken).ConfigureAwait(false);
        var schema = ReadArrowSchema(reader.CustomMetadata);
        var dataFields = reader.Schema.GetDataFields();
        for (var rowGroup = 0; rowGroup < reader.RowGroupCount; rowGroup++)
        {
            using var rowGroupReader = reader.OpenRowGroupReader(rowGroup);
            var columns = new RowGroupColumns(rowGroupReader, dataFields);
            var arrays = await columns.ReadAllAsync(schema, cancellationToken).ConfigureAwait(false);
            using var batch = new RecordBatch(schema, arrays, columns.Rows);
            await handleBatch(batch).ConfigureAwait(false);
        }
    }

    internal static ArrowSchema ReadArrowSchema(IReadOnlyDictionary<string, string> metadata)
    {
        if (!metadata.TryGetValue(ArrowParquetFileWriter.ArrowSchemaMetadataKey, out var encoded))
        {
            throw new InvalidDataException("Parquet file has no stored Arrow schema.");
        }

        using var reader = new ArrowStreamReader(new MemoryStream(Convert.FromBase64String(encoded)));
        return reader.Schema;
    }

    // Reads one row group's leaf columns in schema order; a struct field spans one leaf per child.
    private sealed class RowGroupColumns(ParquetRowGroupReader rowGroupReader, Parquet.Schema.DataField[] dataFields)
    {
        private int _nextLeaf;

        public int Rows { get; } = checked((int)rowGroupReader.RowCount);

        public async Task<IArrowArray[]> ReadAllAsync(ArrowSchema schema, CancellationToken cancellationToken)
        {
            var arrays = new IArrowArray[schema.FieldsList.Count];
            try
            {
                for (var i = 0; i < arrays.Length; i++)
                {
                    arrays[i] = await ReadFieldAsync(schema.FieldsList[i], cancellationToken).ConfigureAwait(false);
                }

                return arrays;
            }
            catch
            {
                foreach (var built in arrays)
                {
                    built?.Dispose();
                }

                throw;
            }
        }

        private async Task<IArrowArray> ReadFieldAsync(ArrowField field, CancellationToken cancellationToken)
        {
            if (field.DataType is StructType structType)
            {
                return await ReadStructAsync(field, structType, cancellationToken).ConfigureAwait(false);
            }

            return (await ReadLeafAsync(field, cancellationToken).ConfigureAwait(false)).Array;
        }

        private async Task<(IArrowArray Array, int[]? DefinitionLevels)> ReadLeafAsync(
            ArrowField field, CancellationToken cancellationToken)
        {
            var leaf = ArrowParquetTypes.LeafFor(field);
            DataColumn column = await rowGroupReader.ReadColumnAsync(dataFields[_nextLeaf++], cancellationToken).ConfigureAwait(false);
            leaf.AppendParquet(column.Data);
            return (leaf.BuildArrow(), column.DefinitionLevels);
        }

        private async Task<IArrowArray> ReadStructAsync(ArrowField field, StructType type, CancellationToken cancellationToken)
        {
            var children = new IArrowArray[type.Fields.Count];
            int[]? definitionLevels = null;
            for (var child = 0; child < children.Length; child++)
            {
                var (array, levels) = await ReadLeafAsync(type.Fields[child], cancellationToken).ConfigureAwait(false);
                children[child] = array;
                definitionLevels ??= levels;
            }

            var validity = new ArrowBuffer.BitmapBuilder();
            var nullCount = 0;
            for (var row = 0; row < Rows; row++)
            {
                var present = !field.IsNullable || definitionLevels is null || definitionLevels[row] > 0;
                validity.Append(present);
                nullCount += present ? 0 : 1;
            }

            return new StructArray(type, Rows, children, validity.Build(), nullCount);
        }
    }
}
