// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Protocols.GeoServices.FeatureServer.Services;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.GeoServices.FeatureServer.Services;

public sealed partial class FeatureServerQueryExecutorTests
{
    [global::Xunit.Trait("Tier", "Fast")]
    [Fact]
    public async Task GetExtentAndCountAsync_CombinedReader_UsesFilteredOperationOnly()
    {
        using var cancellation = new CancellationTokenSource();
        var reader = Substitute.For<IFeatureReader, IFeatureExtentCountReader>();
        var (executor, target) = CreateExtentExecutor(reader);
        var query = new FeatureQuery { ObjectIds = [3, 4], OutputSrid = 3857 };
        var expected = FeatureExtent.Create(1, 2, 3, 4, 3857);
        ((IFeatureExtentCountReader)reader).TryGetExtentAndCountAsync(7, query, cancellation.Token)
            .Returns(Task.FromResult<(FeatureExtent? Extent, long Count)?>((expected, 2L)));

        var result = await executor.GetExtentAndCountAsync(
            new(target, query, ExtentFallback.Sequential), cancellation.Token);

        result.Should().Be(((FeatureExtent?)expected, 2L));
        reader.ReceivedCalls().Should().ContainSingle();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetExtentAndCountAsync_MissingOperation_RejectsCombinedReader(bool supportsExtent)
    {
        var capabilities = new FeatureProviderCapabilities { SupportsExtent = supportsExtent, SupportsCount = !supportsExtent };
        var reader = Substitute.For<IFeatureReader, IFeatureExtentCountReader>();
        var (executor, target) = CreateExtentExecutor(reader, capabilities);

        var read = () => executor.GetExtentAndCountAsync(
            new(target, new FeatureQuery(), ExtentFallback.Concurrent), CancellationToken.None);

        var operation = supportsExtent ? "count" : "extent";
        await read.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*does not support {operation} operations*");
        reader.ReceivedCalls().Should().BeEmpty();
    }

    [global::Xunit.Trait("Tier", "Fast")]
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetExtentAndCountAsync_NoCombinedResult_RetainsSeparateReads(bool declinesQuery)
    {
        var reader = declinesQuery
            ? Substitute.For<IFeatureReader, IFeatureExtentCountReader>()
            : Substitute.For<IFeatureReader>();
        var (executor, target) = CreateExtentExecutor(reader);
        var query = new FeatureQuery { Distinct = declinesQuery };
        reader.GetExtentAsync(7, query, CancellationToken.None).Returns((FeatureExtent?)null);
        reader.CountAsync(7, query, CancellationToken.None).Returns(3L);

        var result = await executor.GetExtentAndCountAsync(
            new(target, query, ExtentFallback.Concurrent), CancellationToken.None);

        result.Extent.Should().BeNull();
        result.Count.Should().Be(3);
        await reader.Received(1).GetExtentAsync(7, query, CancellationToken.None);
        await reader.Received(1).CountAsync(7, query, CancellationToken.None);
    }

    private static (FeatureServerQueryExecutor Executor, V2LayerQueryTarget Target) CreateExtentExecutor(
        IFeatureReader reader, FeatureProviderCapabilities? capabilities = null)
    {
        const string BindingId = "binding-roads";
        var service = CreateService();
        var resource = CreatePointResource([BindingId]);
        var publication = CreatePublication(service, resource, BindingId);
        var target = new V2LayerQueryTarget { Service = service, Resource = resource, Publication = publication, StorageLayerId = 7 };
        var graph = CreateGraphProvider(service, resource, publication, CreateStorageBinding(resource, BindingId));
        var executor = CreateSut(Substitute.For<IFeatureReader>(),
            providerQueryRouter: CreateProviderRouter(reader, capabilities), metadataGraphProvider: graph);
        return (executor, target);
    }
}
