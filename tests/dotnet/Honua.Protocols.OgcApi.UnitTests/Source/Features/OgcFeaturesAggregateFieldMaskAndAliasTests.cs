// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Caching;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Caching;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features;

[Protocol(TestProtocols.OgcApiFeatures)]
public sealed class OgcFeaturesAggregateFieldMaskAndAliasTests
{
    private const string CountBody = """{"figures":{"total":{"kind":"count"}}}""";

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/aggregate")]
    public async Task HandleAggregateAsync_MaskedFieldInFilter_RejectsIdenticallyToUnknownField()
    {
        var (handler, services, reader, _) = CreateHarness(maskedFields: ["salary"], aliases: null);
        await using var _ = services;

        var maskedInt = await PostAggregateAsync(handler, services, "?filter=salary%20%3E%20100");
        var maskedStr = await PostAggregateAsync(handler, services, "?filter=salary%20%3D%20'text'");
        var unknownStr = await PostAggregateAsync(handler, services, "?filter=no_such_col%20%3D%20'text'");

        maskedInt.Status.Should().Be(StatusCodes.Status400BadRequest);
        maskedStr.Status.Should().Be(StatusCodes.Status400BadRequest);
        unknownStr.Status.Should().Be(StatusCodes.Status400BadRequest);
        maskedStr.Detail.Should().NotBeNull();
        maskedStr.Detail!.Replace("salary", "no_such_col", StringComparison.Ordinal).Should().Be(unknownStr.Detail);
        await reader.DidNotReceiveWithAnyArgs().CountAsync(default, default, default);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/aggregate")]
    public async Task HandleAggregateAsync_AliasedFieldInFilterAndQueryable_ResolvesPhysicalColumn()
    {
        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["category"] = "cat_public"
        };
        var (handler, services, _, translatedFields) = CreateHarness(maskedFields: [], aliases: aliases);
        await using var _ = services;

        var fromFilter = await PostAggregateAsync(handler, services, "?filter=cat_public%20%3D%20'test'");
        var fromQueryable = await PostAggregateAsync(handler, services, "?cat_public=test");

        fromFilter.Status.Should().Be(StatusCodes.Status200OK);
        fromQueryable.Status.Should().Be(StatusCodes.Status200OK);
        translatedFields.Should().Equal("category", "category");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    [Endpoint("POST /ogc/features/collections/{collectionId}/aggregate")]
    public async Task HandleAggregateAsync_TransientDatabaseOutage_PropagatesExceptionInsteadOfReturning200()
    {
        var (handler, services, reader, _) = CreateHarness(maskedFields: [], aliases: null);
        await using var _ = services;
        var outage = new TimeoutException("database timed out");
        reader.QueryStatisticsAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns<ImmutableArray<IReadOnlyDictionary<string, object?>>>(_ => throw outage);

        var act = () => PostAggregateAsync(handler, services, string.Empty);

        await act.Should().ThrowAsync<TimeoutException>().Where(ex => ReferenceEquals(ex, outage));
        await reader.Received(1).QueryStatisticsAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>());
    }

    private static (OgcFeaturesQueryHandler Handler, ServiceProvider Services, IFeatureReader Reader, List<string> TranslatedFields)
        CreateHarness(string[] maskedFields, IReadOnlyDictionary<string, string>? aliases)
    {
        var graph = BuildGraph(aliases);
        var translatedFields = new List<string>();
        var sqlTranslator = CreateStrictTranslator(translatedFields);
        var filterTranslator = new FilterExpressionTranslator(sqlTranslator);
        var filterService = new FilterExpressionService(filterTranslator);
        var crsRegistry = new WellKnownCrsRegistry();
        var reader = CreateCountReader();
        var queryValidator = Substitute.For<ICommonQueryValidator>();
        queryValidator.QueryLimits.Returns(new QueryLimits());
        queryValidator.ValidateAndNormalizePagination(Arg.Any<int?>(), Arg.Any<int?>(), Arg.Any<PaginationValidationOptions>())
            .Returns(ValidationResult<PaginationValues>.Success(new PaginationValues(0, 10)));

        var filterProcessor = new OgcFilterProcessor(filterService, crsRegistry, NullLogger<OgcFilterProcessor>.Instance);
        var adapter = new OgcFeaturesQueryParameterAdapter(
            filterProcessor, queryValidator, filterTranslator, NullLogger<OgcFeaturesQueryParameterAdapter>.Instance);
        var graphProvider = new TestMetadataV2GraphProvider(graph);
        var queryProcessor = new QueryProcessor(filterTranslator, reader, NullLogger<QueryProcessor>.Instance, graphProvider);

        var handler = new OgcFeaturesQueryHandler(
            new OgcFeaturesQueryDependencies(
                reader,
                Substitute.For<IStreamingFeatureStore>(),
                Substitute.For<IResourceValidator>(),
                queryValidator,
                crsRegistry,
                filterProcessor,
                new OgcFeaturesGeometryServices(
                    Substitute.For<IGeometryService>(),
                    Substitute.For<ICoordinateTransformService>(),
                    Options.Create(new LimitsOptions())),
                adapter,
                queryProcessor,
                Substitute.For<IResponseCache>(),
                new ETagService(),
                Options.Create(new CacheOptions()),
                Options.Create(new OgcFeaturesOptions())),
            NullLogger<OgcFeaturesQueryHandler>.Instance);

        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(maskedFields.ToImmutableArray());

        var services = new ServiceCollection()
            .AddLogging()
            .AddValidationServices()
            .AddSingleton<IMetadataV2GraphProvider>(graphProvider)
            .AddSingleton<IAccessPolicyEvaluator>(new AccessPolicyEvaluator())
            .AddSingleton(Options.Create(new LimitsOptions()))
            .AddSingleton(masks)
            .BuildServiceProvider();

        return (handler, services, reader, translatedFields);
    }

    private static MetadataV2Graph BuildGraph(IReadOnlyDictionary<string, string>? aliases)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-agg",
                "agg_col",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "category", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field { Name = "salary", Type = MetadataV2FieldType.Integer, Nullable = true }
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddStorageBinding("bind-agg", "res-agg", "agg_col", storageLayerId: 12)
            .AddService("svc-ogc", "ogc-svc", protocols: [ServiceProtocols.OgcFeatures], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-agg", "svc-ogc", "res-agg", layerIndex: 12, storageBindingId: "bind-agg")
            .Build();
        if (aliases is null)
        {
            return graph;
        }

        return graph with
        {
            Publications = graph.Publications
                .Select(pub => pub with { FieldAliases = aliases })
                .ToArray()
        };
    }

    private static ISqlFilterTranslator CreateStrictTranslator(List<string> translatedFields)
    {
        var translator = Substitute.For<ISqlFilterTranslator>();
        translator.Translate(Arg.Any<FilterExpression>(), Arg.Any<MetadataV2Object>())
            .Returns(call =>
            {
                var expression = call.Arg<FilterExpression>();
                var resource = call.Arg<MetadataV2Object>();
                var property = FindProperty(expression);
                if (property is not null)
                {
                    var field = resource.SchemaFields.FirstOrDefault(
                        candidate => string.Equals(candidate.Name, property, StringComparison.OrdinalIgnoreCase));
                    if (field is null)
                    {
                        throw new ArgumentException("Unknown field in filter.");
                    }

                    if (field.Type == MetadataV2FieldType.Integer && HasStringLiteral(expression))
                    {
                        throw new ArgumentException($"Type mismatch for integer field '{field.Name}'.");
                    }

                    translatedFields.Add(field.Name);
                }

                return new SqlFragment("1 = 1", []);
            });
        return translator;
    }

    private static IFeatureReader CreateCountReader()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.CountAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(3L));
        return reader;
    }

    private static string? FindProperty(FilterExpression expression) => expression switch
    {
        PropertyReference prop => prop.PropertyName,
        BinaryExpression binary => FindProperty(binary.Left) ?? FindProperty(binary.Right),
        _ => null
    };

    private static bool HasStringLiteral(FilterExpression expression) => expression switch
    {
        Literal literal => literal.Type == LiteralType.Text,
        BinaryExpression binary => HasStringLiteral(binary.Left) || HasStringLiteral(binary.Right),
        _ => false
    };

    private static async Task<(int Status, string? Detail)> PostAggregateAsync(
        OgcFeaturesQueryHandler handler,
        IServiceProvider services,
        string queryString)
    {
        var context = new DefaultHttpContext { RequestServices = services };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/ogc/features/collections/agg_col/aggregate";
        context.Request.QueryString = new QueryString(queryString);
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(CountBody));
        context.Response.Body = new MemoryStream();

        var result = await handler.HandleAggregateAsync("agg_col", context, CancellationToken.None);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(context.Response.Body);
        var detail = doc.RootElement.TryGetProperty("detail", out var detailElement)
            ? detailElement.GetString()
            : null;
        return (context.Response.StatusCode, detail);
    }
}
