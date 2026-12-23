// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Protocols.GeoServices.GeometryService.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.GeometryService;

[Protocol(TestProtocols.GeometryService)]
public sealed class GeometryServiceItemBatchesTests
{
    private readonly List<int> _batchSizes = [];

    [UnitTest]
    [Operation(Operations.Length)]
    public async Task LargeItems_AreHeldInSmallerBatches()
    {
        var halfTheLimit = (int)(GeometryServiceItemBatches.MaxBytes / 2);

        var results = await GeometryServiceItemBatches.RunAsync(5, _ => new byte[halfTheLimit], AnswerSizesAsync);

        results.Should().Equal(Enumerable.Repeat(halfTheLimit, 5));
        _batchSizes.Should().Equal(2, 2, 1);
    }

    [UnitTest]
    [Operation(Operations.Length)]
    public async Task ItemsThatOnlyFailTogether_AreAnsweredOneByOneAndBatchingResumes()
    {
        const int items = GeometryServiceItemBatches.MaxItems * 2;
        var failOnce = true;

        var results = await GeometryServiceItemBatches.RunAsync(items, static item => new byte[item], batch =>
        {
            if (failOnce)
            {
                failOnce = false;
                throw new TimeoutException();
            }

            return AnswerSizesAsync(batch);
        });

        results.Should().Equal(Enumerable.Range(0, items));
        _batchSizes.Should().Equal(
            Enumerable.Repeat(1, GeometryServiceItemBatches.MaxItems).Append(GeometryServiceItemBatches.MaxItems));
    }

    [UnitTest]
    [Operation(Operations.Length)]
    public Task CancelledBatch_IsNotRepeated() => FailedBatchIsNotRepeatedAsync(new OperationCanceledException());

    [UnitTest]
    [Operation(Operations.Length)]
    public Task BatchWithoutADatabase_IsNotRepeated() => FailedBatchIsNotRepeatedAsync(new ServiceUnavailableException());

    [UnitTest]
    [Operation(Operations.Length)]
    public async Task ItemThatCannotBePrepared_FailsAfterTheItemsBeforeItRanTogether()
    {
        var act = () => GeometryServiceItemBatches.RunAsync(
            10,
            static item => item < 7 ? new byte[item] : throw new FormatException("item " + item),
            AnswerSizesAsync);

        (await act.Should().ThrowAsync<FormatException>()).WithMessage("item 7");
        _batchSizes.Should().Equal(7);
    }

    [UnitTest]
    [Operation(Operations.Length)]
    public async Task MissingResults_AreAnError()
    {
        var act = () => GeometryServiceItemBatches.RunAsync(2, static _ => [], static _ => Task.FromResult(Array.Empty<int>()));

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    private static async Task FailedBatchIsNotRepeatedAsync<TException>(TException failure)
        where TException : Exception
    {
        var runs = 0;

        var act = () => GeometryServiceItemBatches.RunAsync<int>(10, static _ => [], _ =>
        {
            runs++;
            throw failure;
        });

        (await act.Should().ThrowAsync<TException>()).Which.Should().BeSameAs(failure);
        runs.Should().Be(1);
    }

    private Task<int[]> AnswerSizesAsync(IReadOnlyList<byte[]> batch)
    {
        _batchSizes.Add(batch.Count);
        return Task.FromResult(batch.Select(static item => item.Length).ToArray());
    }
}
