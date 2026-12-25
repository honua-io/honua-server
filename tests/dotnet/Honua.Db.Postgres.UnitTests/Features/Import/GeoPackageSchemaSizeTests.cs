// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Binary;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

[Collection(ProcessMeasurement.Name)]
public sealed class GeoPackageSchemaSizeTests : IDisposable
{
    private const int PageSize = 4_096;
    private const int DatabaseHeaderLength = 100;
    private const byte InteriorTablePage = 0x05;
    private const byte LeafTablePage = 0x0d;

    private readonly string _path = Path.GetTempFileName();

    [UnitTheory]
    [InlineData(new byte[] { 0x80, 0x80, 0x80, 0x80, 0x80, 0x88, 0x80, 0x80, 0x01 })]
    [InlineData(new byte[] { 0x88, 0x80, 0x80, 0x01 })]
    public async Task EnsureWithinLimitAsync_DefinitionLongerThanLimit_IsRefused(byte[] payloadLength)
    {
        WriteSingleDefinition(payloadLength);

        var ensure = () => GeoPackageSchemaSize.EnsureWithinLimitAsync(_path, CancellationToken.None);

        await ensure.Should().ThrowAsync<InvalidDataException>().WithMessage("*16,777,216 bytes*");
    }

    [UnitTest]
    public async Task EnsureWithinLimitAsync_LengthWithBitsAboveTheFirst32_CountsTheLow32Bits()
    {
        WriteSingleDefinition([0x81, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x64]);

        var ensure = () => GeoPackageSchemaSize.EnsureWithinLimitAsync(_path, CancellationToken.None);

        await ensure.Should().NotThrowAsync();
    }

    [UnitTest]
    public async Task EnsureWithinLimitAsync_ManyCellsForTheSamePage_QueuesItOnce()
    {
        const int pages = 2_000;
        const long allocationAllowance = 2_000_000;
        WriteInteriorPages(pages);
        var allocatedBefore = GC.GetTotalAllocatedBytes(precise: true);

        await GeoPackageSchemaSize.EnsureWithinLimitAsync(_path, CancellationToken.None);

        (GC.GetTotalAllocatedBytes(precise: true) - allocatedBefore).Should().BeLessThan(allocationAllowance);
    }

    public void Dispose() => File.Delete(_path);

    private void WriteSingleDefinition(byte[] payloadLength)
    {
        const int cellStart = 2_000;
        var page = FirstPage();
        var header = page.AsSpan(DatabaseHeaderLength);
        header[0] = LeafTablePage;
        BinaryPrimitives.WriteUInt16BigEndian(header[3..], 1);
        BinaryPrimitives.WriteUInt16BigEndian(header[8..], cellStart);
        payloadLength.CopyTo(page.AsSpan(cellStart));
        File.WriteAllBytes(_path, page);
    }

    // Each page points all of its cells to the page after it.
    private void WriteInteriorPages(int pages)
    {
        const int pageHeaderLength = 12;
        const int cellStart = PageSize - sizeof(uint);
        using var file = File.Create(_path);
        for (var pageNumber = 1; pageNumber <= pages; pageNumber++)
        {
            var page = pageNumber == 1 ? FirstPage() : new byte[PageSize];
            var headerStart = pageNumber == 1 ? DatabaseHeaderLength : 0;
            var header = page.AsSpan(headerStart);
            var cells = (cellStart - headerStart - pageHeaderLength) / sizeof(ushort);
            header[0] = InteriorTablePage;
            BinaryPrimitives.WriteUInt16BigEndian(header[3..], (ushort)cells);
            for (var cell = 0; cell < cells; cell++)
            {
                BinaryPrimitives.WriteUInt16BigEndian(header[(pageHeaderLength + (cell * sizeof(ushort)))..], cellStart);
            }

            BinaryPrimitives.WriteInt32BigEndian(page.AsSpan(cellStart), pageNumber + 1);
            file.Write(page);
        }
    }

    private static byte[] FirstPage()
    {
        const int pageSizeOffset = 16;
        var page = new byte[PageSize];
        BinaryPrimitives.WriteUInt16BigEndian(page.AsSpan(pageSizeOffset), PageSize);
        return page;
    }
}
