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
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Features.Shared.Models;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OData.UnitTests;

public sealed partial class OData401Wave3RegressionTests
{
    private static void AssertCountAndFeatureRowEncodedAsStrings(JsonElement root)
    {
        root.GetProperty("@odata.count").ValueKind.Should().Be(JsonValueKind.String);
        root.GetProperty("@odata.count").GetString().Should().Be("1");
        AssertFeatureRowEncodedAsStrings(root.GetProperty("value")[0]);
    }

    private static void AssertFeatureRowEncodedAsStrings(JsonElement row)
    {
        row.GetProperty("ObjectId").ValueKind.Should().Be(JsonValueKind.String);
        row.GetProperty("ObjectId").GetString().Should().Be("9007199254740993");
        row.GetProperty("big").ValueKind.Should().Be(JsonValueKind.String);
        row.GetProperty("big").GetString().Should().Be("9007199254740993");
        row.GetProperty("dec").ValueKind.Should().Be(JsonValueKind.String);
        row.GetProperty("dec").GetString().Should().Be("12345678901234567.8901");
        AssertNumber(row, "a", 5);
        AssertNumber(row, "ratio", 5);
        AssertNumber(row.GetProperty("details"), "floors", 3);
    }

    private static void AssertNumber(JsonElement row, string property, int expected)
    {
        row.GetProperty(property).ValueKind.Should().Be(JsonValueKind.Number, property);
        row.GetProperty(property).GetInt32().Should().Be(expected);
    }

    private static ServiceProvider CreateIeee754ServiceProvider(params MetadataV2Relationship[] relationships)
    {
        var feature = Feature.Create(
            9007199254740993L,
            null,
            ImmutableDictionary<string, object?>.Empty
                .Add("big", 9007199254740993L)
                .Add("dec", 12345678901234567.8901m)
                .Add("a", 5L)
                .Add("ratio", 5L)
                .Add("details", JsonElement.Parse("""{"floors":3}"""))
                .Add("name", "alpha"));
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource("res-1", "items", MetadataV2ObjectType.FeatureDataset, fields: [.. NumericResource().SchemaFields.Select(static field => field with { Nullable = true })])
            .WithRelationships("res-1", relationships)
            .AddStorageBinding("bind-1", "res-1", "honua.features", storageLayerId: 1)
            .AddService("svc-1", "test", protocols: [ServiceProtocols.OData], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-1", "svc-1", "res-1", layerIndex: 1, storageBindingId: "bind-1", isPrimary: true)
            .BuildProvider();

        var reader = Substitute.For<IFeatureReader, IManagedFeatureWriteSupport>();
        ((IManagedFeatureWriteSupport)reader).SupportsManagedWritesAsync(default, default).ReturnsForAnyArgs(true);
        reader.QueryAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [feature]));
        reader.CountAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>()).Returns(1L);
        reader.GetAsync(1, 9007199254740993L, Arg.Any<CancellationToken>()).Returns(feature);
        reader.QueryStatisticsAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(default(ImmutableArray<IReadOnlyDictionary<string, object?>>));
        var streamingStore = Substitute.For<IStreamingFeatureStore>();
        streamingStore.StreamFeaturesAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(_ => ToAsyncEnumerable(feature));

        var services = new ServiceCollection();
        RegisterIeee754Dependencies(services, graphProvider, reader);
        services.AddSingleton(streamingStore);
        services.AddOData();
        return services.BuildServiceProvider();
    }

    private static void RegisterIeee754Dependencies(
        IServiceCollection services,
        IMetadataV2GraphProvider graphProvider,
        IFeatureReader reader)
    {
        services.AddLogging();
        services.AddValidationServices();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        var postgisProvider = Substitute.For<IFeatureDataProvider>();
        postgisProvider.ProviderName.Returns(DataProviderNames.Postgis);
        postgisProvider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        postgisProvider.Reader.Returns(reader);
        var writer = Substitute.For<IFeatureWriter>();
        writer.ApplyEditsAsync(default, default, default)
            .ReturnsForAnyArgs(FeatureEditResult.Success(1, 0, 0, [9007199254740993L], [EditOperationResult.Success(9007199254740993L)]));
        postgisProvider.Writer.Returns(writer);
        services.AddSingleton(new Honua.Core.Features.FeatureStore.Services.FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(),
            new Honua.Core.Features.FeatureStore.Services.FeatureDataProviderRegistry([postgisProvider])));
        services.AddSingleton(reader);
        services.AddSingleton(writer);
        services.AddSingleton(new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>()));
        services.AddSingleton(CreateRelationshipStore());
        services.AddSingleton(Substitute.For<IResponseCache>());
        services.AddSingleton(Options.Create(new CacheOptions()));
        services.AddSingleton(Substitute.For<IFilterExpressionTranslator>());
        services.AddSingleton(Substitute.For<ISqlFilterTranslator>());
        services.AddSingleton(Substitute.For<IResourceValidator>());
        services.AddSingleton(Substitute.For<IGeometryService>());
        services.AddSingleton(Substitute.For<IGeometryValidator>());
        services.AddSingleton(Substitute.For<ICrsRegistry>());
        services.AddSingleton<IETagService, ETagService>();
        services.AddSingleton(new FeatureMutationValidator(Substitute.For<IGeometryValidator>()));
        services.AddSingleton(Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }));
        services.AddSingleton(Options.Create(new LimitsOptions()));
        services.AddSingleton(Options.Create(new ODataOptions()));
    }

    private static IRelationshipStore CreateRelationshipStore()
    {
        var store = Substitute.For<IRelationshipStore>();
        store.QueryRelatedAsync(default, default, default).ReturnsForAnyArgs(call =>
        {
            var query = call.ArgAt<RelatedQuery>(1);
            return QueryResult<Feature>.Create(1, [Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty
                .Add("name", query.DestinationForeignKeyField)
                .Add(RelatedQuery.OriginObjectIdsAttribute, query.ObjectIds))]);
        });
        return store;
    }

    private static DefaultHttpContext CreateIeee754HttpContext(IServiceProvider provider, string path)
    {
        var context = new DefaultHttpContext { RequestServices = provider };
        context.Request.Method = HttpMethods.Get;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Path = path;
        context.Request.Headers.Accept = "application/json;IEEE754Compatible=true";
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task<JsonDocument> ExecuteJsonResultAsync(HttpContext context, IResult result)
    {
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, body);
        return JsonDocument.Parse(body);
    }
}
