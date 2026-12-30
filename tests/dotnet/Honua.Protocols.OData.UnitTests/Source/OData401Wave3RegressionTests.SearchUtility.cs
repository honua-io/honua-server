// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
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
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OData.UnitTests;

public sealed partial class OData401Wave3RegressionTests
{
    [UnitTest]
    public async Task HandleGetFeaturesAsync_FormatWithIeee754Compatible_ReturnsOkWithStringEncodedExactNumbers()
    {
        var (handler, services) = CreateIeee754StreamingHandler();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();
        const string format = "application/json;odata.metadata=minimal;IEEE754Compatible=true";

        var result = await handler.HandleGetFeaturesAsync(
            context,
            layerId: 1,
            top: "1500",
            count: "true",
            format: format,
            cancellationToken: CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        doc.RootElement.GetProperty("@odata.count").ValueKind.Should().Be(JsonValueKind.String);
        doc.RootElement.GetProperty("@odata.count").GetString().Should().Be("1");
        var row = doc.RootElement.GetProperty("value")[0];
        row.GetProperty("big").ValueKind.Should().Be(JsonValueKind.String);
        row.GetProperty("big").GetString().Should().Be("9007199254740993");
        row.GetProperty("dec").ValueKind.Should().Be(JsonValueKind.String);
        row.GetProperty("dec").GetString().Should().Be("12.34");
    }

    [UnitTest]
    public async Task HandleGetSingleFeatureAsync_UnknownSelectField_ReturnsBadRequest()
    {
        var (crudHandler, services) = CreateSingleFeatureCrudHandler();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Response.Body = new MemoryStream();

        var result = await crudHandler.HandleGetSingleFeatureAsync(
            context, layerId: 1, objectId: 1, select: "nmae", cancellationToken: CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        (await reader.ReadToEndAsync()).Should().Contain("Unknown field in $select: nmae");
    }

    [UnitTest]
    public async Task CreateResultFromCrudResult_ConflictStatus_ReportsConflictErrorCode()
    {
        var services = new ServiceCollection().AddLogging().BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Path = "/odata/Features(1,1)";
        context.Response.Body = new MemoryStream();

        var result = ODataUtilityService.CreateResultFromCrudResult(
            context,
            ODataCrudResult<Dictionary<string, object?>>.Conflict("Concurrent edit conflict."));
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        doc.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("Conflict");
    }

    private static (ODataStreamingQueryHandler Handler, IServiceProvider Services) CreateIeee754StreamingHandler()
    {
        var feature = Feature.Create(
            1,
            null,
            ImmutableDictionary<string, object?>.Empty
                .Add("big", 9007199254740993L)
                .Add("dec", 12.34m));
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(1L);
        var streamStore = Substitute.For<IStreamingFeatureStore>();
        streamStore.StreamFeaturesAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(ToAsyncEnumerable(feature));
        var graphProvider = CreateNumericGraphProvider();
        var deps = CreateUnitQueryDependencies(reader, graphProvider);

        var services = CreateBaseServices(graphProvider, reader);
        services.AddSingleton(new ODataQueryHandler(deps, NullLogger<ODataQueryHandler>.Instance));
        var handler = new ODataStreamingQueryHandler(deps, streamStore, NullLogger<ODataStreamingQueryHandler>.Instance);
        return (handler, services.BuildServiceProvider());
    }

    private static (ODataCrudHandler Handler, IServiceProvider Services) CreateSingleFeatureCrudHandler()
    {
        var feature = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "Alpha"));
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(Arg.Any<int>(), 1L, Arg.Any<CancellationToken>()).Returns(feature);
        var graphProvider = CreateNumericGraphProvider();
        var validation = new ODataValidationService(
            new CommonQueryValidator(Options.Create(new LimitsOptions())),
            Options.Create(new ODataOptions()));
        var crudService = new ODataCrudService(
            new ODataCrudDependencies(
                Substitute.For<IResourceValidator>(),
                reader,
                Substitute.For<IFeatureWriter>(),
                Substitute.For<IGeometryService>(),
                Substitute.For<ICrsRegistry>(),
                new ETagService(),
                new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
                new ODataEditParameterAdapter(NullLogger<ODataEditParameterAdapter>.Instance),
                new EditProcessor(NullLogger<EditProcessor>.Instance)),
            NullLogger<ODataCrudLog>.Instance);
        var crudHandler = new ODataCrudHandler(
            crudService, validation, new ETagService(),
            new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>()));
        return (crudHandler, CreateBaseServices(graphProvider, reader).BuildServiceProvider());
    }

    private static TestMetadataV2GraphProvider CreateNumericGraphProvider()
        => new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-1",
                "items",
                MetadataV2ObjectType.FeatureDataset,
                fields: NumericResource().SchemaFields,
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddService(
                "svc-1",
                "items",
                protocols: ["OData"],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-1", "svc-1", "res-1", layerIndex: 1, publicationType: MetadataV2LayerType.ODataEntitySet)
            .BuildProvider();

    private static ServiceCollection CreateBaseServices(IMetadataV2GraphProvider graphProvider, IFeatureReader reader)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions()));
        services.AddSingleton<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions()));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(new ODataFeatureProviderResolver(reader, Substitute.For<IFeatureWriter>(), providerQueryRouter: null));
        return services;
    }

    private static ODataQueryDependencies CreateUnitQueryDependencies(
        IFeatureReader reader,
        IMetadataV2GraphProvider graphProvider)
    {
        var odataOptions = Options.Create(new ODataOptions());
        var filterService = new FilterExpressionService(Substitute.For<IFilterExpressionTranslator>());
        var adapter = new ODataQueryParameterAdapter(filterService, odataOptions, NullLogger<ODataQueryParameterAdapter>.Instance);
        var queryProcessor = Substitute.For<IQueryProcessor>();
        queryProcessor.OptimizeQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>()).Returns(c => c.ArgAt<UnifiedQuery>(0));
        queryProcessor.ValidateQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>()).Returns(QueryValidationResult.Success());
        queryProcessor.ToFeatureQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>()).Returns(new FeatureQuery { Limit = 1000 });
        var queryService = new ODataQueryService(filterService, adapter, queryProcessor);
        var resolver = new ODataFeatureProviderResolver(reader, Substitute.For<IFeatureWriter>(), providerQueryRouter: null);
        var searchDeps = new ODataSearchDependencies(
            reader, Substitute.For<IRelationshipStore>(), Substitute.For<IStreamingFeatureStore>(),
            Substitute.For<IGeometryService>(), Substitute.For<ICrsRegistry>(), graphProvider, resolver, odataOptions);
        var querySearch = new ODataQuerySearchService(queryService, new ODataSearchService(searchDeps, queryService), Substitute.For<ICrsRegistry>());
        var validation = new ODataValidationService(new CommonQueryValidator(Options.Create(new LimitsOptions())), odataOptions);
        return new ODataQueryDependencies(
            reader, Substitute.For<IGeometryService>(), Substitute.For<ICrsRegistry>(), validation, querySearch,
            Substitute.For<IResponseCache>(), new ETagService(), Options.Create(new CacheOptions { Enabled = false }), resolver);
    }

    private static async IAsyncEnumerable<Feature> ToAsyncEnumerable(params Feature[] features)
    {
        foreach (var feature in features)
        {
            yield return feature;
        }

        await Task.CompletedTask;
    }
}
