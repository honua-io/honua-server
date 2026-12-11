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
            var rows = checked((int)rowGroupReader.RowCount);
            var arrays = new IArrowArray[schema.FieldsList.Count];
            var leafIndex = 0;
            try
            {
                for (var i = 0; i < arrays.Length; i++)
                {
                    var field = schema.FieldsList[i];
                    if (field.DataType is StructType structType)
                    {
                        arrays[i] = await ReadStructAsync(rowGroupReader, dataFields, leafIndex, field, structType, rows, cancellationToken)
                            .ConfigureAwait(false);
                        leafIndex += structType.Fields.Count;
                    }
                    else
                    {
                        var leaf = ArrowParquetTypes.LeafFor(field);
                        var column = await rowGroupReader.ReadColumnAsync(dataFields[leafIndex++], cancellationToken).ConfigureAwait(false);
                        leaf.AppendParquet(column.Data);
                        arrays[i] = leaf.BuildArrow();
                    }
                }
            }
            catch
            {
                foreach (var built in arrays)
                {
                    built?.Dispose();
                }

                throw;
            }

            using var batch = new RecordBatch(schema, arrays, rows);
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

    private static async Task<IArrowArray> ReadStructAsync(
        ParquetRowGroupReader rowGroupReader,
        Parquet.Schema.DataField[] dataFields,
        int firstLeaf,
        ArrowField field,
        StructType type,
        int rows,
        CancellationToken cancellationToken)
    {
        var children = new IArrowArray[type.Fields.Count];
        int[]? definitionLevels = null;
        for (var child = 0; child < children.Length; child++)
        {
            var leaf = ArrowParquetTypes.LeafFor(type.Fields[child]);
            DataColumn column = await rowGroupReader.ReadColumnAsync(dataFields[firstLeaf + child], cancellationToken).ConfigureAwait(false);
            leaf.AppendParquet(column.Data);
            children[child] = leaf.BuildArrow();
            definitionLevels ??= column.DefinitionLevels;
        }

        var validity = new ArrowBuffer.BitmapBuilder();
        var nullCount = 0;
        for (var row = 0; row < rows; row++)
        {
            var present = !field.IsNullable || definitionLevels is null || definitionLevels[row] > 0;
            validity.Append(present);
            nullCount += present ? 0 : 1;
        }

        return new StructArray(type, rows, children, validity.Build(), nullCount);
    }
}
