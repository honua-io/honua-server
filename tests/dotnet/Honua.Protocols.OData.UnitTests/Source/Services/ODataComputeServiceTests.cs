// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Generic;
using System.Collections.Immutable;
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
using Honua.Protocols.OData.Services;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Honua.Protocols.OData.Tests.Services;

[Trait("Category", "Unit")]
[Trait("Component", "OData")]
[Trait("Feature", "Compute")]
[global::Xunit.Trait("Tier", "Fast")]
public sealed class ODataComputeServiceTests
{
    private static double? EvaluateSingle(string expression, IReadOnlyDictionary<string, object?> values)
    {
        Assert.True(ODataComputeService.TryParse(expression, out var parsed, out var error), error);
        Assert.Single(parsed);
        return ODataComputeService.Evaluate(values, parsed[0]);
    }

    [Theory]
    [InlineData("x add 1 as r", 5d, 6d)]
    [InlineData("x sub 1 as r", 5d, 4d)]
    [InlineData("x mul 3 as r", 5d, 15d)]
    [InlineData("x div 2 as r", 5d, 2.5d)]
    [InlineData("x mod 3 as r", 5d, 2d)]
    public void Evaluate_Arithmetic_ReturnsExpected(string expression, double input, double expected)
    {
        var result = EvaluateSingle(expression, new Dictionary<string, object?> { ["x"] = input });
        Assert.Equal(expected, result);
    }

    [Fact]
    public void Evaluate_DivideByZero_ReturnsNull()
    {
        var result = EvaluateSingle("x div 0 as r", new Dictionary<string, object?> { ["x"] = 5d });
        Assert.Null(result);
    }

    [Fact]
    public void Evaluate_ModuloByZero_ReturnsNull()
    {
        var result = EvaluateSingle("x mod 0 as r", new Dictionary<string, object?> { ["x"] = 5d });
        Assert.Null(result);
    }

    [Theory]
    [InlineData("floor(x) as r", 5.9d, 5d)]
    [InlineData("ceiling(x) as r", 5.1d, 6d)]
    [InlineData("round(x) as r", 5.4d, 5d)]
    [InlineData("round(x) as r", 5.6d, 6d)]
    public void Evaluate_SingleOperandFunction_ReturnsExpected(string expression, double input, double expected)
    {
        var result = EvaluateSingle(expression, new Dictionary<string, object?> { ["x"] = input });
        Assert.Equal(expected, result);
    }

    [Fact]
    public void Evaluate_FloorBinning_BucketsValue()
    {
        // The canonical histogram binning expression: floor(value div width).
        var result = EvaluateSingle(
            "floor(population div 1000000) as bin",
            new Dictionary<string, object?> { ["population"] = 3979576L });

        Assert.Equal(3d, result);
    }

    [Fact]
    public void Evaluate_FloorWithArithmetic_AppliesOperatorThenFunction()
    {
        var result = EvaluateSingle(
            "floor(x mul 1.5) as r",
            new Dictionary<string, object?> { ["x"] = 3d });

        // 3 * 1.5 = 4.5 -> floor = 4
        Assert.Equal(4d, result);
    }

    [Fact]
    public void Evaluate_BareField_CopiesValue()
    {
        var result = EvaluateSingle("x as r", new Dictionary<string, object?> { ["x"] = 7d });
        Assert.Equal(7d, result);
    }

    [Fact]
    public void Evaluate_MissingOperand_ReturnsNull()
    {
        var result = EvaluateSingle("missing add 1 as r", new Dictionary<string, object?> { ["x"] = 5d });
        Assert.Null(result);
    }

    [Fact]
    public void TryParse_MultipleSegments_ParsesEach()
    {
        Assert.True(
            ODataComputeService.TryParse("a mul 2 as d, floor(b div 10) as bin", out var parsed, out var error),
            error);

        Assert.Equal(2, parsed.Length);
        Assert.Equal("d", parsed[0].Alias);
        Assert.Equal("bin", parsed[1].Alias);
        Assert.Equal(ODataComputeFunction.Floor, parsed[1].Function);
    }

    [Fact]
    public void TryParse_DuplicateAlias_Fails()
    {
        Assert.False(
            ODataComputeService.TryParse("x add 1 as r, y add 1 as r", out _, out var error));
        Assert.Contains("Duplicate", error, System.StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("x foo 1 as r")]
    [InlineData("sqrt(x) as r")]
    [InlineData("x add 1")]
    [InlineData("floor(x as r")]
    public void TryParse_InvalidExpression_Fails(string expression)
    {
        Assert.False(ODataComputeService.TryParse(expression, out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void ApplyCompute_WritesAliasIntoPayload()
    {
        Assert.True(
            ODataComputeService.TryParse("floor(population div 1000000) as PopBin", out var parsed, out _));

        var payload = new Dictionary<string, object?> { ["population"] = 1423851L };
        ODataComputeService.ApplyCompute(payload, parsed);

        Assert.Equal(1d, payload["PopBin"]);
    }

    [Theory]
    [InlineData("1e500 as r")]
    [InlineData("floor(1e500) as r")]
    [InlineData("x mul 1e500 as r")]
    public void TryParse_NonFiniteLiteral_Fails(string expression)
    {
        Assert.False(ODataComputeService.TryParse(expression, out _, out var error));
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData("x add x as r", 1e308d)]
    [InlineData("x mul x as r", 1e308d)]
    [InlineData("x sub -1e308 as r", 1e308d)]
    [InlineData("x div 1e-308 as r", 1e308d)]
    [InlineData("x as r", double.NaN)]
    [InlineData("x as r", double.PositiveInfinity)]
    [InlineData("x as r", double.NegativeInfinity)]
    public void Evaluate_NonFiniteOperandOrOverflow_ReturnsNull(string expression, double input)
    {
        var result = EvaluateSingle(expression, new Dictionary<string, object?> { ["x"] = input });
        Assert.Null(result);
    }

    [Theory]
    [InlineData("population div 1000 as population", "10")]
    [InlineData("population div 1000 as population", "1500")]
    [InlineData("population div 1000 as ObjectId", "10")]
    [InlineData("population div 1000 as LayerId", "1500")]
    [InlineData("population div 1000 as Geometry", "10")]
    public async Task HandleGetFeaturesAsync_ComputeAliasCollidingWithFieldOrReserved_ReturnsBadRequest(
        string compute,
        string top)
    {
        var (handler, services) = CreateStreamingQueryHandler();
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.QueryString = new QueryString($"?$compute={Uri.EscapeDataString(compute)}&$top={top}");

        var result = await handler.HandleGetFeaturesAsync(
            context,
            layerId: 1,
            compute: compute,
            top: top,
            cancellationToken: CancellationToken.None);

        var statusCode = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status400BadRequest, statusCode.StatusCode);
    }

    private static (ODataStreamingQueryHandler Handler, IServiceProvider Services) CreateStreamingQueryHandler()
    {
        var reader = Substitute.For<IFeatureReader>();
        var feature = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("population", 5000L));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, ImmutableArray.Create(feature)));
        var graphProvider = CreateCitiesGraphProvider();
        var deps = CreateQueryDependencies(reader, graphProvider);

        var queryHandler = new ODataQueryHandler(deps, NullLogger<ODataQueryHandler>.Instance);
        var streamingHandler = new ODataStreamingQueryHandler(
            deps,
            Substitute.For<IStreamingFeatureStore>(),
            NullLogger<ODataStreamingQueryHandler>.Instance);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator());
        services.AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions()));
        services.AddSingleton<IOptions<LimitsOptions>>(Options.Create(new LimitsOptions()));
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(queryHandler);
        return (streamingHandler, services.BuildServiceProvider());
    }

    private static TestMetadataV2GraphProvider CreateCitiesGraphProvider()
        => new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-1",
                "cities",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                    new MetadataV2Field { Name = "population", Type = MetadataV2FieldType.BigInteger }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddService(
                "svc-1",
                "cities",
                protocols: ["OData"],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-1", "svc-1", "res-1", layerIndex: 1, publicationType: MetadataV2LayerType.ODataEntitySet)
            .BuildProvider();

    private static ODataQueryDependencies CreateQueryDependencies(
        IFeatureReader reader,
        IMetadataV2GraphProvider graphProvider)
    {
        var odataOptions = Options.Create(new ODataOptions());
        var filterService = new FilterExpressionService(Substitute.For<IFilterExpressionTranslator>());
        var adapter = new ODataQueryParameterAdapter(filterService, odataOptions, NullLogger<ODataQueryParameterAdapter>.Instance);
        var queryProcessor = Substitute.For<IQueryProcessor>();
        queryProcessor.OptimizeQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>()).Returns(c => c.ArgAt<UnifiedQuery>(0));
        queryProcessor.ValidateQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>()).Returns(QueryValidationResult.Success());
        queryProcessor.ToFeatureQuery(Arg.Any<UnifiedQuery>(), Arg.Any<MetadataV2Object>()).Returns(new FeatureQuery { Limit = 10 });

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
}
