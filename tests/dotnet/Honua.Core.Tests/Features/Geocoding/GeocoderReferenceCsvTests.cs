// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Geocoding.Features.Geocoding.ReferenceDataImport;

namespace Honua.Core.Tests.Features.Geocoding;

public sealed class GeocoderReferenceCsvTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadRecordsAsync_PlainRecords_ParsesFieldsAndSkipsBlankLines()
    {
        var records = await ReadAllAsync("a,b,c\r\n1,2,3\n\n4,5,6\n");

        Assert.Equal(3, records.Count);
        Assert.Equal(["a", "b", "c"], records[0]);
        Assert.Equal(["1", "2", "3"], records[1]);
        Assert.Equal(["4", "5", "6"], records[2]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadRecordsAsync_QuotedFields_HandlesCommasNewlinesAndEscapedQuotes()
    {
        var records = await ReadAllAsync("name,note\n\"Redlands, CA\",\"line1\nline2\"\n\"say \"\"hi\"\"\",x\n");

        Assert.Equal(3, records.Count);
        Assert.Equal(["Redlands, CA", "line1\nline2"], records[1]);
        Assert.Equal(["say \"hi\"", "x"], records[2]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadRecordsAsync_NoTrailingNewline_ReturnsFinalRecord()
    {
        var records = await ReadAllAsync("a,b\n1,2");

        Assert.Equal(2, records.Count);
        Assert.Equal(["1", "2"], records[1]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadRecordsAsync_EmptyTrailingField_Preserved()
    {
        var records = await ReadAllAsync("a,b\n1,\n");

        Assert.Equal(["1", ""], records[1]);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadRecordsAsync_TextAfterClosingQuote_Throws()
    {
        await Assert.ThrowsAsync<GeocoderReferenceDataImportException>(
            () => ReadAllAsync("a,b\n\"380 Main\"oops,-117\n"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadRecordsAsync_UnterminatedQuote_Throws()
    {
        await Assert.ThrowsAsync<GeocoderReferenceDataImportException>(() => ReadAllAsync("a,b\n\"open,2\n"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadRecordsAsync_OversizedField_Throws()
    {
        var hugeField = new string('a', GeocoderReferenceCsv.MaxFieldLength + 1);
        await Assert.ThrowsAsync<GeocoderReferenceDataImportException>(() => ReadAllAsync($"a\n\"{hugeField}\"\n"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadRecordsAsync_TooManyColumns_Throws()
    {
        var header = string.Join(',', Enumerable.Repeat("a", GeocoderReferenceCsv.MaxColumnsPerRecord + 1));
        await Assert.ThrowsAsync<GeocoderReferenceDataImportException>(() => ReadAllAsync(header + "\n"));
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public async Task ReadRecordsAsync_OversizedRecord_Throws()
    {
        var chunk = new string('a', GeocoderReferenceCsv.MaxFieldLength);
        var record = string.Join(',', Enumerable.Repeat(chunk, 5));
        await Assert.ThrowsAsync<GeocoderReferenceDataImportException>(() => ReadAllAsync(record + "\n"));
    }

    private static async Task<List<string[]>> ReadAllAsync(string csv)
    {
        using var reader = new StringReader(csv);
        var records = new List<string[]>();
        await foreach (var record in GeocoderReferenceCsv.ReadRecordsAsync(reader))
        {
            records.Add(record);
        }

        return records;
    }
}
