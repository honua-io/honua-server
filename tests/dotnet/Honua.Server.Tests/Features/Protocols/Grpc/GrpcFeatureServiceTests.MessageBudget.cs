// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Grpc.Core;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Server.Features.Protocols.Grpc;
using Honua.TestKit.Attributes;
using NSubstitute;
using Proto = Geospatial.V1;

namespace Honua.Server.Tests.Features.Protocols.Grpc;

public sealed partial class GrpcFeatureServiceTests
{
    private const int SmallSendLimitBytes = 64 * 1024;
    private const int LargeFeatureTextLength = 20 * 1024;
    private const int LargeFeatureCount = 10;

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task QueryFeaturesStream_LargeFeatures_FlushesPagesUnderTheSendLimit()
    {
        _streamingStore.StreamFeaturesAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(LargeFeatures(LargeFeatureCount, LargeFeatureTextLength).ToAsyncEnumerable());
        var writer = new TestServerStreamWriter<Proto.FeaturePage>();
        using var receipts = new GrpcApplyEditsReceipts();
        using var callContext = CreateCallContext();

        await CreateSmallSendLimitService(receipts).QueryFeaturesStream(
            new Proto.QueryFeaturesRequest { ServiceId = "test", LayerId = 0, Where = "1=1" }, writer, callContext);

        writer.Pages.Should().HaveCountGreaterThan(1);
        writer.Pages.Should().OnlyContain(page => page.CalculateSize() <= SmallSendLimitBytes);
        writer.Pages.SelectMany(page => page.Features).Select(feature => feature.Id)
            .Should().Equal(Enumerable.Range(1, LargeFeatureCount).Select(id => (long)id));
        writer.Pages.Select(page => page.IsLastPage).Should().EndWith(true).And.ContainSingle(isLast => isLast);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeatures")]
    public async Task QueryFeatures_LargeFeatures_StopsAtTheSendLimitAndReportsMore()
    {
        _featureReader.QueryAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(LargeFeatureCount, LargeFeatures(LargeFeatureCount, LargeFeatureTextLength)));
        using var receipts = new GrpcApplyEditsReceipts();
        using var callContext = CreateCallContext();

        var response = await CreateSmallSendLimitService(receipts).QueryFeatures(
            new Proto.QueryFeaturesRequest { ServiceId = "test", LayerId = 0, Where = "1=1" }, callContext);

        response.Features.Should().NotBeEmpty().And.HaveCountLessThan(LargeFeatureCount);
        response.Features[0].Id.Should().Be(1);
        response.ExceededTransferLimit.Should().BeTrue();
        response.CalculateSize().Should().BeLessThanOrEqualTo(SmallSendLimitBytes);
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeaturesStream")]
    public async Task QueryFeaturesStream_FeatureLargerThanOneMessage_FailsNamingTheObjectId()
    {
        _streamingStore.StreamFeaturesAsync(0, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(LargeFeatures(1, SmallSendLimitBytes).ToAsyncEnumerable());
        using var receipts = new GrpcApplyEditsReceipts();
        using var callContext = CreateCallContext();

        var act = async () => await CreateSmallSendLimitService(receipts).QueryFeaturesStream(
            new Proto.QueryFeaturesRequest { ServiceId = "test", LayerId = 0, Where = "1=1" },
            new TestServerStreamWriter<Proto.FeaturePage>(),
            callContext);

        var failure = await act.Should().ThrowAsync<RpcException>();
        failure.Which.StatusCode.Should().Be(StatusCode.FailedPrecondition);
        failure.Which.Status.Detail.Should().Contain("Feature 1 ");
    }

    [UnitTest]
    [Endpoint("POST /grpc/geospatial.v1.FeatureService/QueryFeaturesStream")]
    public void TryAdd_PopulatedFirstPageBuffer_ReturnsFalseSoCallerCanRetryOnContinuationPage()
    {
        var firstEnvelope = new Proto.FeaturePage
        {
            ObjectIdFieldName = "objectid",
            Fields = { Enumerable.Range(0, 200).Select(i => new Proto.FieldDefinition { Name = $"field_{i:D3}" }) },
        };
        var continuationEnvelope = new Proto.FeaturePage();
        var firstPage = new GrpcFeaturePageBuffer(SmallSendLimitBytes, 100, firstEnvelope);
        var smallFeature = new Proto.Feature { Id = 1 };
        var fitsOnlyContinuation = new Proto.Feature
        {
            Id = 2,
            Attributes = { ["payload"] = new Proto.AttributeValue { StringValue = new string('x', SmallSendLimitBytes - (4 * 1024) - 512) } },
        };

        firstPage.TryAdd(smallFeature).Should().BeTrue();
        firstPage.TryAdd(fitsOnlyContinuation).Should().BeFalse();

        var continuationPage = new GrpcFeaturePageBuffer(SmallSendLimitBytes, 100, continuationEnvelope);
        continuationPage.TryAdd(fitsOnlyContinuation).Should().BeTrue();
    }

    private HonuaFeatureService CreateSmallSendLimitService(GrpcApplyEditsReceipts receipts)
        => CreateServiceWithGrpcOptions(new GrpcOptions { MaxSendMessageSize = SmallSendLimitBytes }, receipts);

    private static ImmutableArray<Feature> LargeFeatures(int count, int textLength)
        => [.. Enumerable.Range(1, count).Select(id => Feature.Create(id, null,
            ImmutableDictionary<string, object?>.Empty.Add("name", new string('x', textLength))))];
}
