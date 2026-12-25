// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Core.Features.FileImport.Services;
using Honua.Core.Features.Import.Domain;
using Honua.TestKit.Attributes;
using K4os.Compression.LZ4;
using NetTopologySuite.Geometries;
using Parquet;
using Parquet.Data;
using Parquet.Meta;
using Parquet.Schema;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

public sealed class GeoParquetDeltaPageTests
{
    private const int Rows = DeltaTextPages.Rows;
    private const int Plain = 0;
    private const int DeltaByteArray = 7;
    private const int PageVersion1 = 0;
    private const int PageVersion2 = 3;

    [UnitTest]
    public async Task ReadStreamingAsync_DeltaTextOverMemoryLimitWhenDecoded_IsRefused()
    {
        const int textLength = 28_000;
        await using var stream = await DeltaEncodedFileAsync(textLength);
        var limits = new ImportLimits { MaxMemoryBytes = 10_000_000 };

        var read = () => ReadNotesAsync(stream, limits);

        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*delta-encoded*MaxMemoryBytes (10,000,000)*");
    }

    [UnitTest]
    public async Task ReadStreamingAsync_DeltaTextWithinMemoryLimit_IsReadUnchanged()
    {
        const int textLength = 500;
        await using var stream = await DeltaEncodedFileAsync(textLength);

        var notes = await ReadNotesAsync(stream, ImportLimits.Default);

        notes.Should().HaveCount(Rows).And.OnlyContain(note => note == new string('d', textLength));
    }

    [UnitTest]
    public async Task ReadStreamingAsync_PageWithMoreValuesThanItsColumn_IsRefused()
    {
        ReadOnlySpan<byte> storedCount = [0x15, 0xA0, 0x1F];
        ReadOnlySpan<byte> declaredCount = [0x15, 0x80, 0x7D];
        await using var stream = await DeltaEncodedFileAsync(textLength: 20);
        var file = stream.GetBuffer().AsSpan(0, (int)stream.Length);
        declaredCount.CopyTo(file[file.IndexOf(storedCount)..]);

        var read = () => ReadNotesAsync(stream, ImportLimits.Default);

        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*pages declare more values than its column chunk (2,000)*");
    }

    [UnitTest]
    public async Task EnsureAsync_CancelledWhileCountingAPage_Stops()
    {
        using var cancellation = new CancellationTokenSource();
        var values = DeltaTextPages.Values(textLength: 20);
        var page = DeltaTextPages.Header(new(values.Length, values.Length) { Version1Encoding = DeltaByteArray });
        await using var stream = new CancelOnSecondReadStream([.. page, .. values], cancellation);

        var ensure = () => ParquetDeltaPageBudget.EnsureAsync(DeltaTextPages.RowGroup(stream, CompressionCodec.UNCOMPRESSED), cancellation.Token);

        await ensure.Should().ThrowAsync<OperationCanceledException>();
    }

    [UnitTheory]
    [InlineData(PageVersion1, DeltaByteArray, Plain)]
    [InlineData(PageVersion2, Plain, DeltaByteArray)]
    public void TryParsePageHeader_HeadersOfBothVersions_UsesTheOneForThePageType(int pageType, int version1Encoding, int version2Encoding)
    {
        var page = new DeltaTextPages.StoredPage(10, 10) { PageType = pageType, Version1Encoding = version1Encoding, Version2Encoding = version2Encoding };

        GeoParquetReader.TryParsePageHeader(DeltaTextPages.Header(page), out var header).Should().BeTrue();

        header.ValueEncoding.Should().Be(DeltaByteArray);
        header.IsCompressed.Should().Be(pageType == PageVersion1);
    }

    [UnitTheory]
    [InlineData(PageVersion1)]
    [InlineData(PageVersion2)]
    public void TryParsePageHeader_WithoutTheHeaderForThePageType_IsRefused(int pageType)
    {
        var page = new DeltaTextPages.StoredPage(10, 10)
        {
            PageType = pageType,
            Version1Encoding = pageType == PageVersion1 ? null : Plain,
            Version2Encoding = pageType == PageVersion2 ? null : Plain,
        };

        var parse = () => GeoParquetReader.TryParsePageHeader(DeltaTextPages.Header(page), out _);

        parse.Should().Throw<InvalidDataException>().WithMessage("*no header for its page type*");
    }

    [UnitTest]
    public async Task EnsureAsync_Lz4RawDeltaTextOverMemoryLimit_IsRefused()
    {
        await using var stream = Lz4RawPage(textLength: 28_000);

        var ensure = () => ParquetDeltaPageBudget.EnsureAsync(DeltaTextPages.RowGroup(stream, CompressionCodec.LZ4_RAW), CancellationToken.None);

        await ensure.Should().ThrowAsync<InvalidDataException>().WithMessage("*delta-encoded*MaxMemoryBytes (10,000,000)*");
    }

    [UnitTest]
    public async Task EnsureAsync_Lz4RawDeltaTextWithinMemoryLimit_IsAccepted()
    {
        await using var stream = Lz4RawPage(textLength: 500);

        var ensure = () => ParquetDeltaPageBudget.EnsureAsync(DeltaTextPages.RowGroup(stream, CompressionCodec.LZ4_RAW), CancellationToken.None);

        await ensure.Should().NotThrowAsync();
    }

    [UnitTest]
    public async Task EnsureAsync_Lz4RawPageWithoutValues_CountsNothing()
    {
        const byte emptyBlock = 0;
        var page = DeltaTextPages.Header(new(0, 1) { Version1Encoding = DeltaByteArray });
        await using var stream = new MemoryStream([.. page, emptyBlock]);

        var ensure = () => ParquetDeltaPageBudget.EnsureAsync(DeltaTextPages.RowGroup(stream, CompressionCodec.LZ4_RAW), CancellationToken.None);

        await ensure.Should().NotThrowAsync();
    }

    [UnitTheory]
    [InlineData(CompressionCodec.LZ4)]
    [InlineData(CompressionCodec.LZO)]
    public async Task EnsureAsync_DeltaTextWithUnreadCompression_NamesTheCompression(CompressionCodec codec)
    {
        var values = DeltaTextPages.Values(textLength: 20);
        var page = DeltaTextPages.Header(new(values.Length, values.Length) { Version1Encoding = DeltaByteArray });
        await using var stream = new MemoryStream([.. page, .. values]);

        var ensure = () => ParquetDeltaPageBudget.EnsureAsync(DeltaTextPages.RowGroup(stream, codec), CancellationToken.None);

        await ensure.Should().ThrowAsync<InvalidDataException>().WithMessage($"*{codec} compression*LZ4_RAW*");
    }

    [UnitTest]
    public async Task EnsureAsync_CompressedPageVersion2WithoutValues_CountsNothing()
    {
        var page = DeltaTextPages.Header(new(0, 0) { PageType = PageVersion2, Version2Encoding = DeltaByteArray, HasCompressedValues = true });
        await using var stream = new MemoryStream(page);

        var ensure = () => ParquetDeltaPageBudget.EnsureAsync(DeltaTextPages.RowGroup(stream, CompressionCodec.SNAPPY), CancellationToken.None);

        await ensure.Should().NotThrowAsync();
    }

    [UnitTest]
    public async Task ReadStreamingAsync_UncompressedPageVersion2WithLevelsLongerThanThePage_IsRefused()
    {
        await using var stream = await DeltaEncodedFileAsync(textLength: 20);
        ReplaceFirstPageHeader(stream, page => page with { PageType = PageVersion2, Version2Encoding = DeltaByteArray, DefinitionLevelsLength = page.StoredLength + 1 });

        var read = () => ReadNotesAsync(stream, ImportLimits.Default);

        await read.Should().ThrowAsync<InvalidDataException>().WithMessage("*level lengths exceed page payload*");
    }

    private static MemoryStream Lz4RawPage(int textLength)
    {
        var values = DeltaTextPages.Values(textLength);
        var compressed = new byte[LZ4Codec.MaximumOutputSize(values.Length)];
        var length = LZ4Codec.Encode(values, compressed);
        var page = DeltaTextPages.Header(new(values.Length, length) { Version1Encoding = DeltaByteArray });
        return new MemoryStream([.. page, .. compressed.AsSpan(0, length)]);
    }

    private static async Task<List<string?>> ReadNotesAsync(Stream stream, ImportLimits limits)
    {
        var notes = new List<string?>();
        await foreach (var feature in GeoParquetReader.ReadStreamingAsync(stream, limits, CancellationToken.None))
        {
            notes.Add(feature.Attributes["note"] as string);
        }

        return notes;
    }

    // The Parquet library writes plain pages only, so the plain text page is rewritten in place.
    private static async Task<MemoryStream> DeltaEncodedFileAsync(int textLength)
    {
        const string geo = """{"version":"1.1.0","primary_column":"geometry","columns":{"geometry":{"encoding":"WKB","geometry_types":[]}}}""";
        var note = new DataField<string>("note");
        var geometry = new DataField<byte[]>("geometry");
        var stream = new MemoryStream();
        var options = new ParquetOptions { UseDictionaryEncoding = false };
        using (var writer = await ParquetWriter.CreateAsync(new ParquetSchema(note, geometry), stream, options))
        {
            writer.CompressionMethod = CompressionMethod.None;
            writer.CustomMetadata = new Dictionary<string, string> { ["geo"] = geo };
            using var group = writer.CreateRowGroup();
            await group.WriteColumnAsync(new DataColumn(note, Enumerable.Repeat(new string('p', 20), Rows).ToArray()));
            await group.WriteColumnAsync(new DataColumn(geometry, Enumerable.Repeat(new Point(1, 2).AsBinary(), Rows).ToArray()));
        }

        RewriteFirstPage(stream.GetBuffer().AsSpan(0, (int)stream.Length), DeltaTextPages.Values(textLength));
        stream.Position = 0;
        return stream;
    }

    // The new header may be longer or shorter than the written one, so the page after it gives up or gains the difference.
    private static void ReplaceFirstPageHeader(MemoryStream stream, Func<DeltaTextPages.StoredPage, DeltaTextPages.StoredPage> change)
    {
        const int magicLength = 4;
        var file = stream.GetBuffer().AsSpan(magicLength);
        GeoParquetReader.TryParsePageHeader(file, out var written).Should().BeTrue();
        var end = written.HeaderByteLength + written.CompressedPageSize;
        var storedLength = written.CompressedPageSize;
        byte[] header;
        do
        {
            header = DeltaTextPages.Header(change(new(storedLength, storedLength)));
            storedLength = end - header.Length;
        }
        while (DeltaTextPages.Header(change(new(storedLength, storedLength))).Length != header.Length);
        DeltaTextPages.Header(change(new(storedLength, storedLength))).CopyTo(file);
    }

    private static void RewriteFirstPage(Span<byte> file, byte[] values)
    {
        ReadOnlySpan<byte> plainEncodingThenLevelEncodings = [0x15, 0x00, 0x15, 0x06, 0x15, 0x06];
        const byte deltaByteArrayEncoding = 0x0E;
        GeoParquetReader.TryParsePageHeader(file[4..], out var header).Should().BeTrue();
        var headerBytes = file.Slice(4, header.HeaderByteLength);
        headerBytes[headerBytes.IndexOf(plainEncodingThenLevelEncodings) + 1] = deltaByteArrayEncoding;
        var page = file.Slice(4 + header.HeaderByteLength, header.CompressedPageSize);
        var levelBytes = sizeof(int) + BinaryPrimitives.ReadInt32LittleEndian(page);
        values.CopyTo(page[levelBytes..]);
    }

    private sealed class CancelOnSecondReadStream(byte[] content, CancellationTokenSource cancellation) : MemoryStream(content)
    {
        private int _reads;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await base.ReadAsync(buffer, cancellationToken);
            if (++_reads == 2)
            {
                await cancellation.CancelAsync();
            }

            return read;
        }
    }
}
