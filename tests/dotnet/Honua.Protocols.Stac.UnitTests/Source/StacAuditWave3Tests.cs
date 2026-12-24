// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Filtering;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Stac;
using Honua.Protocols.Stac.Models;
using Honua.Protocols.Stac.Services;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Stac;

[Protocol(TestProtocols.Stac)]
public sealed class StacAuditWave3Tests
{
    private static readonly MethodInfo ExecuteSearchMethod = typeof(SearchEndpoints)
        .GetMethod("ExecuteSearchAsync", BindingFlags.Static | BindingFlags.NonPublic)!;

    private static readonly MethodInfo HandleGetItemsMethod = typeof(ItemEndpoints)
        .GetMethod("HandleGetItems", BindingFlags.Static | BindingFlags.NonPublic)!;

    [UnitTest]
    public async Task Search_StorageBoundIdsWithMaskedFilterSortOrFields_RejectsMaskedFieldWith400()
    {
        var graphProvider = CreateBoundStacGraphProvider();
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("secret_col"));

        var reader = Substitute.For<IFeatureReader>();
        var filterService = CreateSchemaAwareFilterService();
        var filterProcessor = new Cql2FilterProcessor(filterService, Substitute.For<ICrsRegistry>());
        using var sp = BuildServices(graphProvider, reader, masks);

        // 1) Storage-bound ids + filter referencing masked field must fail with 400 (never enter in-memory evaluator).
        var filterCtx = CreateContext(sp, "/stac/search", HttpMethods.Post);
        var filterReq = new StacSearchRequest
        {
            Collections = ImmutableArray.Create("scenes"),
            Ids = ImmutableArray.Create("1"),
            Filter = JsonElement.Parse("\"secret_col = 'x'\""),
            FilterLang = "cql2-text",
            Limit = 10
        };
        var filterRes = await InvokeSearchAsync(filterReq, filterCtx, reader, filterProcessor);
        await filterRes.ExecuteAsync(filterCtx);
        filterCtx.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        // 2) Storage-bound ids + sortby referencing masked field must fail with 400.
        var sortCtx = CreateContext(sp, "/stac/search", HttpMethods.Post);
        var sortReq = new StacSearchRequest
        {
            Collections = ImmutableArray.Create("scenes"),
            Ids = ImmutableArray.Create("1"),
            Sortby = ImmutableArray.Create(new StacSortDefinition { Field = "properties.secret_col", Direction = "asc" }),
            Limit = 10
        };
        var sortRes = await InvokeSearchAsync(sortReq, sortCtx, reader, filterProcessor);
        await sortRes.ExecuteAsync(sortCtx);
        sortCtx.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        await reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
    }

    [UnitTest]
    public async Task Search_FieldsNameAMaskedField_NeitherReadsNorReturnsIt()
    {
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>()).Returns(ImmutableArray.Create("secret_col"));
        var queries = new List<FeatureQuery>();
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Do<FeatureQuery>(queries.Add), Arg.Any<CancellationToken>())
            .Returns(new QueryResult<Feature>
            {
                TotalCount = 1,
                Items = [Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("objectid", 1L))]
            });
        var filterProcessor = new Cql2FilterProcessor(CreateSchemaAwareFilterService(), Substitute.For<ICrsRegistry>());
        using var services = BuildServices(CreateBoundStacGraphProvider(), reader, masks);
        var context = CreateContext(services, "/stac/search", HttpMethods.Post);

        var result = await InvokeSearchAsync(
            new StacSearchRequest
            {
                Collections = ImmutableArray.Create("scenes"),
                Fields = new StacFieldsExtension { Includes = ImmutableArray.Create("properties.secret_col") },
                Limit = 10
            },
            context, reader, filterProcessor);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        queries.Should().NotBeEmpty().And.OnlyContain(query =>
            query.OutFields != null && !query.OutFields.Value.Contains("secret_col"));
        context.Response.Body.Position = 0;
        using var page = await JsonDocument.ParseAsync(context.Response.Body);
        page.RootElement.GetProperty("features").EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("properties").TryGetProperty("secret_col", out _).Should().BeFalse();
    }

    [UnitTest]
    public async Task SearchAndItems_WhenReaderThrowsMaskedFieldReferenceException_Return400Not500()
    {
        var graphProvider = CreateBoundStacGraphProvider();
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns<Task<QueryResult<Feature>>>(_ => throw new MaskedFieldReferenceException("secret_col", "filter"));

        using var sp = BuildServices(graphProvider, reader, masks: null);
        var filterProcessor = new Cql2FilterProcessor(Substitute.For<IFilterExpressionService>(), Substitute.For<ICrsRegistry>());

        var searchCtx = CreateContext(sp, "/stac/search", HttpMethods.Post);
        var searchReq = new StacSearchRequest { Collections = ImmutableArray.Create("scenes"), Limit = 10 };
        var searchRes = await InvokeSearchAsync(searchReq, searchCtx, reader, filterProcessor);
        await searchRes.ExecuteAsync(searchCtx);
        searchCtx.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        var itemsCtx = CreateContext(sp, "/stac/collections/scenes/items", HttpMethods.Get);
        var itemsRes = await InvokeGetItemsAsync("scenes", itemsCtx, reader, datetime: null);
        await itemsRes.ExecuteAsync(itemsCtx);
        itemsCtx.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [UnitTest]
    public async Task Items_WithMaskedTemporalField_TreatsCollectionAsUndatedAndReturnsEmpty200()
    {
        var graphProvider = CreateBoundStacGraphProvider();
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("acq_time"));

        var reader = Substitute.For<IFeatureReader>();
        using var sp = BuildServices(graphProvider, reader, masks);

        var itemsCtx = CreateContext(sp, "/stac/collections/scenes/items", HttpMethods.Get);
        itemsCtx.Request.QueryString = new QueryString("?datetime=2025-01-01T00:00:00Z/2025-12-31T23:59:59Z");
        var itemsRes = await InvokeGetItemsAsync("scenes", itemsCtx, reader, "2025-01-01T00:00:00Z/2025-12-31T23:59:59Z");
        await itemsRes.ExecuteAsync(itemsCtx);

        itemsCtx.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        itemsCtx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(itemsCtx.Response.Body);
        doc.RootElement.GetProperty("features").GetArrayLength().Should().Be(0);
        await reader.DidNotReceiveWithAnyArgs().QueryAsync(default, default!, default);
    }

    [UnitTest]
    public void StacBoundItemQueryExecutor_BuildPropertyBag_OmitsHiddenSchemaFields()
    {
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "scenes" },
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "public_tag", Type = MetadataV2FieldType.String, Nullable = true },
                new MetadataV2Field { Name = "secret_col", Type = MetadataV2FieldType.String, Nullable = true, Hidden = true }
            ]
        };
        var feature = Feature.Create(
            1,
            null,
            ImmutableDictionary<string, object?>.Empty
                .Add("public_tag", "ok")
                .Add("secret_col", "classified"));

        var bag = StacBoundItemQueryExecutor.BuildPropertyBag(feature, resource);

        bag.Should().ContainKey("public_tag");
        bag.Should().NotContainKey("secret_col");
    }

    private static TestMetadataV2GraphProvider CreateBoundStacGraphProvider() =>
        new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-scenes",
                "scenes",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "public_tag", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field { Name = "secret_col", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field { Name = "acq_time", Type = MetadataV2FieldType.DateTime, Nullable = false }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true },
                temporal: new MetadataV2ObjectTemporal { StartTimeField = "acq_time" })
            .AddStorageBinding("bind-scenes", "res-scenes", "scenes", storageLayerId: 7)
            .AddService("svc-stac", "stac-svc", protocols: [ServiceProtocols.Stac], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication(
                "pub-scenes",
                "svc-stac",
                "res-scenes",
                layerIndex: 7,
                storageBindingId: "bind-scenes",
                serviceLocalId: "scenes",
                publicationType: MetadataV2LayerType.StacCollection)
            .BuildProvider();

    private static IFilterExpressionService CreateSchemaAwareFilterService()
    {
        var filterService = Substitute.For<IFilterExpressionService>();
        var secretPredicate = new BinaryExpression(
            new PropertyReference("secret_col"),
            BinaryOperator.Equal,
            new Literal("x", LiteralType.Text));
        filterService.Parse(FilterLanguage.Cql2Text, Arg.Any<string?>())
            .Returns(FilterParseResult.Success(secretPredicate));
        filterService.Normalize(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(call => call.ArgAt<FilterExpression>(0));
        filterService.Translate(Arg.Any<FilterExpression?>(), Arg.Any<MetadataV2Object>())
            .Returns(call =>
            {
                var resource = call.ArgAt<MetadataV2Object>(1);
                var hasSecret = resource.VisibleSchemaFields()
                    .Any(f => string.Equals(f.Name, "secret_col", StringComparison.OrdinalIgnoreCase));
                return hasSecret
                    ? FilterTranslationResult.Success(secretPredicate, new SqlFragment("secret_col = @p0", ["x"]))
                    : FilterTranslationResult.Failure("Unknown property 'secret_col'.", isUnknownField: true);
            });
        return filterService;
    }

    private static ServiceProvider BuildServices(
        IMetadataV2GraphProvider graphProvider,
        IFeatureReader reader,
        IFieldMaskSource? masks)
    {
        var tenantContext = Substitute.For<ITenantContext>();
        tenantContext.RequireTenantId(out Arg.Any<string?>(), out Arg.Any<string?>())
            .Returns(call => { call[0] = "default"; call[1] = null; return true; });

        var postgisProvider = Substitute.For<IFeatureDataProvider>();
        postgisProvider.ProviderName.Returns(DataProviderNames.Postgis);
        postgisProvider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        postgisProvider.Reader.Returns(reader);
        var router = new FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(),
            new FeatureDataProviderRegistry([postgisProvider]));

        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(graphProvider);
        services.AddSingleton(router);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton(tenantContext);
        services.AddSingleton(Options.Create(new LimitsOptions()));
        services.AddSingleton(Options.Create(new StacOptions()));
        services.AddValidationServices();
        if (masks is not null)
        {
            services.AddSingleton(masks);
        }

        return services.BuildServiceProvider();
    }

    private static Task<IResult> InvokeSearchAsync(
        StacSearchRequest request,
        HttpContext context,
        IFeatureReader reader,
        Cql2FilterProcessor filterProcessor) =>
        (Task<IResult>)ExecuteSearchMethod.Invoke(
            null,
            [request, 0, context, reader, Substitute.For<IGeometryService>(), filterProcessor, false, NullLogger.Instance, true, null])!;

    private static Task<IResult> InvokeGetItemsAsync(
        string collectionId,
        HttpContext context,
        IFeatureReader reader,
        string? datetime) =>
        (Task<IResult>)HandleGetItemsMethod.Invoke(
            null,
            [collectionId, context, "10", null, null, datetime, reader, NullLogger<StacEndpoints.StacEndpointsLog>.Instance, null])!;

    private static DefaultHttpContext CreateContext(IServiceProvider sp, string path, string method)
    {
        var ctx = new DefaultHttpContext { RequestServices = sp };
        ctx.Request.Scheme = "https";
        ctx.Request.Host = new HostString("example.test");
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.Response.Body = new MemoryStream();
        return ctx;
    }
}
