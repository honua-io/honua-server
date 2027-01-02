// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.OData.Services;

public sealed partial class ODataBatchHandlerTests
{
    [UnitTest]
    public async Task HandleBatchRequestAsync_AtomicDeleteSharesIdWithEarlierGet_EvictsLayerAndPublishesDelete()
    {
        const string batch = """
            {
              "requests": [
                { "id": "2", "method": "GET", "url": "Layers(1)/Features?$format=parquet" },
                { "id": "2", "method": "DELETE", "url": "Features(LayerId=1,ObjectId=42)", "atomicityGroup": "g1" }
              ]
            }
            """;
        var (reader, writer, _, _, _) = CreateTrackedStores();
        reader.QueryAsync(default, default, default)
            .ReturnsForAnyArgs(QueryResult<Feature>.Create(1, ImmutableArray.Create(CreateFeature(42, "Alpha"))));
        var (handler, outputCache, publisher) = CreateOperationHandler(reader, writer);

        var responses = await SendJsonBatchAsync(handler, CreateDispatchContext(reader, writer), batch);

        responses.Select(static item => item.Status).Should().Equal(200, 204);
        await outputCache.Received().EvictByTagAsync("layer:1", Arg.Any<CancellationToken>());
        await publisher.Received(1).PublishAsync(
            Arg.Is<FeatureChangeEventRequest>(change => change.ObjectId == 42L && change.Operation == "delete"),
            Arg.Any<CancellationToken>());
        await publisher.Received(1).PublishAsync(Arg.Any<FeatureChangeEventRequest>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task HandleBatchRequestAsync_DuplicateIdsInAtomicityGroup_RejectsTheGroupBeforeTheWrite()
    {
        const string batch = """
            {
              "requests": [
                { "id": "2", "method": "DELETE", "url": "Features(LayerId=1,ObjectId=42)", "atomicityGroup": "g1" },
                { "id": "2", "method": "POST", "url": "Layers(1)/Features", "atomicityGroup": "g1", "body": { "name": "Created" } }
              ]
            }
            """;
        var (reader, writer, applyCount, _, _) = CreateTrackedStores();
        var (handler, outputCache, publisher) = CreateOperationHandler(reader, writer);

        var responses = await SendJsonBatchAsync(handler, CreateDispatchContext(reader, writer), batch);

        responses.Select(static item => item.Status).Should().Equal(400, 400);
        responses.Should().OnlyContain(item =>
            ((ODataError)item.Body!).Error.Message == "Duplicate request id '2'.");
        applyCount.Value.Should().Be(0);
        await outputCache.DidNotReceive().EvictByTagAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await publisher.DidNotReceive().PublishAsync(Arg.Any<FeatureChangeEventRequest>(), Arg.Any<CancellationToken>());
    }

    private static async Task<ODataBatchResponseItem[]> SendJsonBatchAsync(
        ODataBatchOperationHandler handler, DefaultHttpContext context, string batch)
    {
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(batch));

        var result = await handler.HandleBatchRequestAsync(context);

        return result.Should().BeOfType<JsonHttpResult<ODataBatchResponse>>().Subject.Value!.Responses;
    }

    private static (
        ODataBatchOperationHandler Handler,
        IOutputCacheStore OutputCache,
        IFeatureChangeEventPublisher Publisher) CreateOperationHandler(IFeatureReader reader, IFeatureWriter writer)
    {
        var outputCache = Substitute.For<IOutputCacheStore>();
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        var cacheInvalidation = new OutputCacheInvalidationService(
            outputCache,
            Substitute.For<IResponseCache>(),
            null,
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            null,
            NullLogger<OutputCacheInvalidationService>.Instance);
        var dependencies = new ODataBatchDependencies(
            reader,
            writer,
            Substitute.For<IGeometryService>(),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            Substitute.For<ICrsRegistry>(),
            new EditLimits(),
            new ODataValidationService(
                new CommonQueryValidator(Options.Create(new LimitsOptions())), Options.Create(new ODataOptions())),
            new ETagService(),
            new ODataEditParameterAdapter(NullLogger<ODataEditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance),
            new FeatureMutationEventService(publisher, cacheInvalidation));

        return (new ODataBatchOperationHandler(dependencies, NullLogger<ODataBatchOperationHandler>.Instance), outputCache, publisher);
    }
}
