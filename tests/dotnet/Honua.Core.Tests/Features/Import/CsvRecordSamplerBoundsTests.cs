// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.FileImport.Services;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Import;

public sealed class CsvRecordSamplerBoundsTests
{
    [UnitTest]
    public async Task ReadSampleLinesAsync_ValidMultiRowExceedingSingleRecordCap_Succeeds()
    {
        // Five 60-byte rows sum to 300 bytes (> 100-byte single-record limit),
        // yet each row is within the limit and must sample cleanly.
        var content = string.Join('\n', Enumerable.Repeat(new string('a', 60), 5));
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        using var textReader = new StreamReader(stream, Encoding.UTF8);
        var bounded = new BoundedTextLineReader(textReader, maxRecordBytes: 100);

        var buffered = await CsvRecordSampler.ReadSampleLinesAsync(bounded, CancellationToken.None);

        buffered.PrefetchedCount.Should().Be(5);
        buffered.GetPrefetched(4).Should().HaveLength(60);
    }

    [UnitTest]
    public async Task PeekLineAsync_ExceedingAggregatePrefetchCap_Throws()
    {
        // Default multiplier is 6 (600 bytes max prefetch for 100-byte records);
        // eleven 60-byte lines (660 bytes) must be rejected.
        var content = string.Join('\n', Enumerable.Repeat(new string('a', 60), 11));
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        using var textReader = new StreamReader(stream, Encoding.UTF8);
        var bounded = new BoundedTextLineReader(textReader, maxRecordBytes: 100);
        var buffered = new BufferedTextLineReader(bounded, []);

        var tenth = await buffered.PeekLineAsync(9, CancellationToken.None);
        tenth.Should().HaveLength(60);

        var act = () => buffered.PeekLineAsync(10, CancellationToken.None);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*prefetch*maximum aggregate size limit*");
    }

    [UnitTest]
    public async Task ReadLineAsync_ReleasesConsumedEntriesBeforePeekingMore()
    {
        var content = string.Join('\n', Enumerable.Repeat(new string('a', 60), 11));
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
        using var textReader = new StreamReader(stream, Encoding.UTF8);
        var bounded = new BoundedTextLineReader(textReader, maxRecordBytes: 100);
        var buffered = new BufferedTextLineReader(bounded, []);

        _ = await buffered.PeekLineAsync(9, CancellationToken.None);
        var (line1, exceeded1) = await buffered.ReadLineAsync(100, CancellationToken.None);
        exceeded1.Should().BeFalse();
        line1.Should().HaveLength(60);

        var eleventh = await buffered.PeekLineAsync(9, CancellationToken.None);
        eleventh.Should().HaveLength(60);
    }
}
