// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Caching;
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
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.OData;

public sealed partial class ODataSearchServiceSqlTests
{
    private const string MetadataNoneFormat = "application/json;odata.metadata=none";

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"   \"")]
    [InlineData("\"two words")]
    [InlineData("word\"quote")]
    public void ParseSearchExpression_EmptyOrMalformedQuotes_ThrowsArgumentException(string search)
    {
        var act = () => ODataSearchService.ParseSearchExpression(search);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task ProcessExpandAsync_WildcardExpand_ExpandsAllDeclaredRelationships()
    {
        var active = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active };
        var parent = CreateParentResource(active);
        var child = new MetadataV2Object
        {
            Metadata = new() { Id = "children" },
            Status = active,
            StorageBindingIds = ["binding"],
            SchemaFields = [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }]
        };
        var attributes = ImmutableDictionary<string, object?>.Empty
            .Add("join_id", 901L)
            .Add("name", "child-1");
        var service = CreateExpandService(parent, child, Feature.Create(81, null, attributes));

        var expanded = await service.ProcessExpandAsync(new ODataExpandRequest("*", parent, [901]) { SourceStorageLayerId = 13 });

        expanded.Should().ContainKey(901);
        expanded[901].Should().ContainKey("Children");
        expanded[901]["Children"].Should().ContainSingle();
    }

    [Fact]
    public async Task HandleGetFeaturesAsync_SearchWithMetadataNoneFormat_KeepsTheFormatOnEveryPage()
    {
        var (deps, services) = CreateSearchFormatDependencies();
        var handler = new ODataStreamingQueryHandler(
            deps, Substitute.For<IStreamingFeatureStore>(), NullLogger<ODataStreamingQueryHandler>.Instance);
        var context = CreateSearchFormatContext(services, "/odata/Features(1)");

        var result = await handler.HandleGetFeaturesAsync(
            context, layerId: 1, top: "2", search: "Alpha", format: MetadataNoneFormat);

        await AssertMetadataNoneSearchPageAsync(context, result);
    }

    [Fact]
    public async Task HandleSearchAsync_SearchPathWithMetadataNoneFormat_KeepsTheFormatOnEveryPage()
    {
        var (deps, services) = CreateSearchFormatDependencies();
        var handler = new ODataAdvancedQueryHandler(
            deps.QuerySearchService, deps.ValidationService, NullLogger<ODataAdvancedQueryHandler>.Instance);
        var context = CreateSearchFormatContext(services, "/odata/Features(1)/$search");

        var result = await handler.HandleSearchAsync(
            context, layerId: 1, search: "Alpha", top: "2", format: MetadataNoneFormat);

        await AssertMetadataNoneSearchPageAsync(context, result);
    }

    private static DefaultHttpContext CreateSearchFormatContext(IServiceProvider services, string path)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Path = path;
        context.Request.QueryString = new QueryString(
            $"?$search=Alpha&$top=2&$format={Uri.EscapeDataString(MetadataNoneFormat)}");
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task AssertMetadataNoneSearchPageAsync(HttpContext context, IResult result)
    {
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, body);
        using var doc = JsonDocument.Parse(body);
        doc.RootElement.GetProperty("value")[0].TryGetProperty("opened@odata.type", out _).Should().BeFalse();
        Uri.UnescapeDataString(doc.RootElement.GetProperty("@odata.nextLink").GetString()!)
            .Should().Contain($"$format={MetadataNoneFormat}");
    }

    private static (ODataQueryDependencies Dependencies, IServiceProvider Services) CreateSearchFormatDependencies()
    {
        var reader = Substitute.For<IFeatureReader>();
        var items = ImmutableArray.Create(
            Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "Alpha one").Add("opened", "2026-01-31")),
            Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("name", "Alpha two").Add("opened", "2026-02-01")));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(2, items, hasMoreResults: true));

        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-1",
                "cities",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                    new MetadataV2Field { Name = "opened", Type = MetadataV2FieldType.Date }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddService(
                "svc-1",
                "cities",
                protocols: ["OData"],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-1", "res-1", "honua.features", storageLayerId: 1)
            .AddPublication(
                "pub-1", "svc-1", "res-1", layerIndex: 1, storageBindingId: "bind-1", publicationType: MetadataV2LayerType.ODataEntitySet)
            .BuildProvider();

        var deps = BuildSearchQueryDependencies(reader, graphProvider);
        var queryHandler = new ODataQueryHandler(deps, NullLogger<ODataQueryHandler>.Instance);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions()));
        services.AddSingleton<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions()));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(CreatePostgisResolver(reader));
        services.AddSingleton(queryHandler);
        return (deps, services.BuildServiceProvider());
    }

    private static ODataFeatureProviderResolver CreatePostgisResolver(IFeatureReader reader)
    {
        var provider = Substitute.For<IFeatureDataProvider>();
        provider.ProviderName.Returns(DataProviderNames.Postgis);
        provider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        provider.Reader.Returns(reader);
        return new ODataFeatureProviderResolver(
            reader,
            Substitute.For<IFeatureWriter>(),
            new Honua.Core.Features.FeatureStore.Services.FeatureProviderQueryRouter(
                Substitute.For<ISecureConnectionRegistry>(),
                new Honua.Core.Features.FeatureStore.Services.FeatureDataProviderRegistry([provider])));
    }

    private static ODataQueryDependencies BuildSearchQueryDependencies(
        IFeatureReader reader,
        IMetadataV2GraphProvider graphProvider)
    {
        var odataOptions = Options.Create(new ODataOptions());
        var filterService = new FilterExpressionService(Substitute.For<IFilterExpressionTranslator>());
        var adapter = new ODataQueryParameterAdapter(filterService, odataOptions, NullLogger<ODataQueryParameterAdapter>.Instance);
        var queryProcessor = Substitute.For<IQueryProcessor>();
        queryProcessor.OptimizeQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>()).Returns(c => c.ArgAt<UnifiedQuery>(0));
        queryProcessor.ValidateQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>()).Returns(QueryValidationResult.Success());
        queryProcessor.ToFeatureQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>()).Returns(new FeatureQuery { Limit = 1 });
        var queryService = new ODataQueryService(filterService, adapter, queryProcessor);
        var resolver = CreatePostgisResolver(reader);
        var searchDeps = new ODataSearchDependencies(
            reader, Substitute.For<IRelationshipStore>(), Substitute.For<IStreamingFeatureStore>(),
            Substitute.For<IGeometryService>(), Substitute.For<ICrsRegistry>(), graphProvider, resolver, odataOptions);
        var querySearch = new ODataQuerySearchService(queryService, new ODataSearchService(searchDeps, queryService), Substitute.For<ICrsRegistry>());
        var validation = new ODataValidationService(new CommonQueryValidator(Options.Create(new LimitsOptions())), odataOptions);
        return new ODataQueryDependencies(
            reader, Substitute.For<IGeometryService>(), Substitute.For<ICrsRegistry>(), validation, querySearch,
            Substitute.For<IResponseCache>(), new ETagService(), Options.Create(new CacheOptions { Enabled = false }), resolver);
    }
}
