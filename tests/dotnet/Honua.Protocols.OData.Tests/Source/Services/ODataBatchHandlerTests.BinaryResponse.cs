// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Buffers.Text;
using System.Collections.Immutable;
using System.Text;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Caching;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.OData.Services;

public sealed partial class ODataBatchHandlerTests
{
    [UnitTest]
    public async Task ProcessBatchAsync_GeoParquetSubRequest_PreservesBinaryPayloadAndContentType()
    {
        var featureReader = Substitute.For<IFeatureReader>();
        var featureWriter = Substitute.For<IFeatureWriter>();
        featureReader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(QueryResult<Feature>.Create(1, ImmutableArray.Create(CreateFeature(1, "Alpha")))));

        var response = await CreateSut(featureReader, featureWriter).ProcessBatchAsync(
            CreateDispatchContext(featureReader, featureWriter),
            new ODataBatchRequest
            {
                Requests = [new ODataBatchRequestItem { Id = "pq-1", Method = "GET", Url = "Layers(1)/Features?$format=parquet" }]
            },
            "https://example.test",
            CancellationToken.None);

        AssertGeoParquetBatchResponse(response);
    }

    private static void AssertGeoParquetBatchResponse(ODataBatchResponse response)
    {
        response.Responses.Should().ContainSingle();
        var item = response.Responses[0];
        item.Status.Should().Be(StatusCodes.Status200OK);
        item.Headers.Should().NotBeNull();
        item.Headers!["Content-Type"].Should().Be(ODataUtilityService.ParquetContentType);

        var jsonBody = ODataBatchHandler.InlineRawBodies(response).Responses[0].Body;
        var decodedBytes = Base64Url.DecodeFromChars(jsonBody.Should().BeOfType<string>().Subject);
        decodedBytes.Length.Should().BeGreaterThan(8);
        Encoding.ASCII.GetString(decodedBytes[..4]).Should().Be("PAR1");
        Encoding.ASCII.GetString(decodedBytes[^4..]).Should().Be("PAR1");

        var multipartBytes = new ODataMultipartBatchResponseWriter("4.01").Write(response, "batch_boundary");
        var multipartAscii = Encoding.Latin1.GetString(multipartBytes);
        multipartAscii.Should().Contain($"Content-Type: {ODataUtilityService.ParquetContentType}\r\n");
        multipartAscii.Should().NotContain("Content-Type: application/json\r\n");
        multipartBytes.AsSpan().IndexOf(decodedBytes).Should().BeGreaterThan(0);
    }

    private static DefaultHttpContext CreateDispatchContext(
        IFeatureReader featureReader,
        IFeatureWriter featureWriter)
    {
        var graphProvider = CreateMetadataProvider();
        var providerResolver = new ODataFeatureProviderResolver(featureReader, featureWriter, providerQueryRouter: null);
        var odataOptions = Options.Create(new ODataOptions());
        var validationService = new ODataValidationService(
            new CommonQueryValidator(Options.Create(new LimitsOptions())),
            odataOptions);
        var (queryHandler, streamingHandler) = CreateQueryHandlers(featureReader, graphProvider, (providerResolver, validationService, odataOptions));
        var crudHandler = CreateCrudHandler(featureReader, featureWriter, validationService);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions()));
        services.AddSingleton<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions()));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton(providerResolver);
        services.AddSingleton(queryHandler);
        services.AddSingleton(streamingHandler);
        services.AddSingleton(crudHandler);

        return new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = CreateContext(featureReader, featureWriter, "admin").User
        };
    }

    private static (ODataQueryHandler QueryHandler, ODataStreamingQueryHandler StreamingHandler) CreateQueryHandlers(
        IFeatureReader featureReader,
        IMetadataV2GraphProvider graphProvider,
        (ODataFeatureProviderResolver Resolver, ODataValidationService Validation, IOptions<ODataOptions> Options) wiring)
    {
        var filterService = Substitute.For<IFilterExpressionService>();
        var adapter = new ODataQueryParameterAdapter(filterService, wiring.Options, NullLogger<ODataQueryParameterAdapter>.Instance);
        var queryProcessor = Substitute.For<IQueryProcessor>();
        queryProcessor.OptimizeQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>()).Returns(call => call.ArgAt<UnifiedQuery>(0));
        queryProcessor.ValidateQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>()).Returns(QueryValidationResult.Success());
        queryProcessor.ToFeatureQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>()).Returns(new FeatureQuery { Limit = 10 });

        var queryService = new ODataQueryService(filterService, adapter, queryProcessor);
        var searchDeps = new ODataSearchDependencies(
            featureReader,
            Substitute.For<IRelationshipStore>(),
            Substitute.For<IStreamingFeatureStore>(),
            Substitute.For<IGeometryService>(),
            Substitute.For<ICrsRegistry>(),
            graphProvider,
            wiring.Resolver,
            wiring.Options);
        var querySearchService = new ODataQuerySearchService(queryService, new ODataSearchService(searchDeps, queryService), Substitute.For<ICrsRegistry>());
        var queryDeps = new ODataQueryDependencies(
            featureReader,
            Substitute.For<IGeometryService>(),
            Substitute.For<ICrsRegistry>(),
            wiring.Validation,
            querySearchService,
            Substitute.For<IResponseCache>(),
            new ETagService(),
            Options.Create(new CacheOptions { Enabled = false }),
            wiring.Resolver);

        return (
            new ODataQueryHandler(queryDeps, NullLogger<ODataQueryHandler>.Instance),
            new ODataStreamingQueryHandler(queryDeps, Substitute.For<IStreamingFeatureStore>(), NullLogger<ODataStreamingQueryHandler>.Instance));
    }

    private static ODataCrudHandler CreateCrudHandler(
        IFeatureReader featureReader,
        IFeatureWriter featureWriter,
        ODataValidationService validationService)
    {
        var crudService = new ODataCrudService(
            new ODataCrudDependencies(
                Substitute.For<IResourceValidator>(),
                featureReader,
                featureWriter,
                Substitute.For<IGeometryService>(),
                Substitute.For<ICrsRegistry>(),
                new ETagService(),
                new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
                new ODataEditParameterAdapter(NullLogger<ODataEditParameterAdapter>.Instance),
                new EditProcessor(NullLogger<EditProcessor>.Instance)),
            NullLogger<ODataCrudLog>.Instance);

        return new ODataCrudHandler(
            crudService,
            validationService,
            new ETagService(),
            new FeatureMutationEventService(new NoOpFeatureChangeEventPublisher()));
    }
}
