// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using NetTopologySuite.Geometries;
using Parquet;
using Parquet.Data;
using Parquet.Schema;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

public sealed class GeoParquetDecodedLimitTests
{
    [UnitTest]
    public async Task ReadStreamingAsync_ParquetValuesOverDecodedLimit_IsRefused()
    {
        await using var stream = await RepeatedTextParquetAsync(rows: 2_000);
        var limits = new ImportLimits { MaxArchiveExtractedBytes = 1_000_000, MaxArchiveCompressionRatio = 2 };

        var read = () => CountAsync(stream, limits);

        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*decoded values exceed the import limit*");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_ParquetWithRepeatedText_IsRead()
    {
        await using var stream = await RepeatedTextParquetAsync(rows: 2_000);

        (await CountAsync(stream, ImportLimits.Default)).Should().Be(2_000);
    }

    [UnitTest]
    public async Task ReadStreamingAsync_ParquetTextInListsOverDecodedLimit_IsRefused()
    {
        await using var stream = await RepeatedListTextParquetAsync(rows: 500);
        var limits = new ImportLimits { MaxArchiveExtractedBytes = 1_000_000, MaxArchiveCompressionRatio = 2 };

        var read = () => CountAsync(stream, limits);

        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*decoded values exceed the import limit*");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_ParquetWithTextInLists_IsRead()
    {
        await using var stream = await RepeatedListTextParquetAsync(rows: 500);

        (await CountAsync(stream, ImportLimits.Default)).Should().Be(500);
    }

    [UnitTest]
    public void Add_TextWithMultibyteCharacters_CountsItsBytes()
    {
        var limits = new ImportLimits { MaxArchiveExtractedBytes = 1_000, MaxArchiveCompressionRatio = 1 };
        var budget = new GeoParquetDecodedBudget(limits, fileBytes: 0);

        var add = () => budget.Add(new string('語', 400));

        add.Should().Throw<InvalidDataException>().WithMessage("*1,000 bytes*");
    }

    private static Task<MemoryStream> RepeatedTextParquetAsync(int rows)
    {
        var note = new DataField<string>("note");
        return ParquetWithPointsAsync(note, () => new DataColumn(note, RepeatedText(rows)));
    }

    // One list of one text in each row.
    private static Task<MemoryStream> RepeatedListTextParquetAsync(int rows)
    {
        const int presentValue = 3;
        var element = new DataField<string>("element");
        var notes = new ListField("notes", element);
        return ParquetWithPointsAsync(
            notes, () => new DataColumn(element, RepeatedText(rows), Enumerable.Repeat(presentValue, rows).ToArray(), new int[rows]));
    }

    private static string[] RepeatedText(int rows) => [.. Enumerable.Repeat(new string('n', 10_000), rows)];

    private static async Task<MemoryStream> ParquetWithPointsAsync(Field field, Func<DataColumn> createValues)
    {
        const string geo = """{"version":"1.1.0","primary_column":"geometry","columns":{"geometry":{"encoding":"WKB","geometry_types":[]}}}""";
        var geometry = new DataField<byte[]>("geometry");
        var schema = new ParquetSchema(field, geometry);
        var values = createValues();
        var stream = new MemoryStream();
        using (var writer = await ParquetWriter.CreateAsync(schema, stream))
        {
            writer.CustomMetadata = new Dictionary<string, string> { ["geo"] = geo };
            using var group = writer.CreateRowGroup();
            await group.WriteColumnAsync(values);
            await group.WriteColumnAsync(new DataColumn(geometry, Enumerable.Repeat(new Point(1, 2).AsBinary(), values.Data.Length).ToArray()));
        }

        stream.Position = 0;
        return stream;
    }

    private static async Task<int> CountAsync(Stream stream, ImportLimits limits)
    {
        var count = 0;
        await foreach (var _ in GeoParquetReader.ReadStreamingAsync(stream, limits, CancellationToken.None))
        {
            count++;
        }

        return count;
    }
}
