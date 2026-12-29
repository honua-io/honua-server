// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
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
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Validation;
using Honua.Core.Features.Validation.Abstractions;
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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OData.UnitTests.Services;

public sealed class ODataBatchContentIdResolutionTests
{
    private static readonly IReadOnlyDictionary<string, ODataBatchResponseItem> _responsesById =
        new Dictionary<string, ODataBatchResponseItem>(StringComparer.Ordinal)
        {
            ["r1"] = new()
            {
                Id = "r1",
                Status = 201,
                Headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["OData-EntityId"] = "Features(LayerId=1,ObjectId=7)"
                }
            },
            ["failed"] = new()
            {
                Id = "failed",
                Status = 400
            }
        };

    [UnitTest]
    public void TryResolveContentIdReferences_ODataAnnotationJsonElements_ResolvesAndLeavesUserDataUntouched()
    {
        var body = JsonSerializer.Deserialize(
            """{"parent@odata.bind":"$r1","nested":{"@odata.id":"$r1","plain":"$100"},"refs@odata.bind":["$r1","keep"],"Attributes":{"price":"$100","currency":"$","note":"$r1"}}""",
            ODataJsonContext.Default.DictionaryStringObject);
        var request = new ODataBatchRequestItem
        {
            Id = "r2",
            Method = "POST",
            Url = "Features(LayerId=1)",
            Body = body
        };

        var ok = ODataBatchHandler.TryResolveContentIdReferences(
            request, _responsesById, out var resolved, out var error);

        ok.Should().BeTrue(error);
        resolved.Body.Should().NotBeNull();
        resolved.Body!["parent@odata.bind"].Should().Be("Features(LayerId=1,ObjectId=7)");
        var nested = resolved.Body["nested"].Should().BeOfType<Dictionary<string, object?>>().Subject;
        nested["@odata.id"].Should().Be("Features(LayerId=1,ObjectId=7)");
        nested["plain"].Should().BeOfType<JsonElement>().Which.GetString().Should().Be("$100");
        var refs = resolved.Body["refs@odata.bind"].Should().BeOfType<object?[]>().Subject;
        refs[0].Should().Be("Features(LayerId=1,ObjectId=7)");
        refs[1].Should().BeOfType<JsonElement>().Which.GetString().Should().Be("keep");
        var attrs = resolved.Body["Attributes"].Should().BeOfType<JsonElement>().Subject;
        attrs.GetProperty("price").GetString().Should().Be("$100");
        attrs.GetProperty("currency").GetString().Should().Be("$");
        attrs.GetProperty("note").GetString().Should().Be("$r1");
    }

    [UnitTest]
    public void TryResolveContentIdReferences_EntityUnderABasePath_ResolvesToTheLocalPath()
    {
        var created = new ODataBatchResponseItem
        {
            Id = "r1",
            Status = 201,
            Headers = new() { ["OData-EntityId"] = "https://maps.example.com/gis/odata/Features(LayerId=1,ObjectId=7)" }
        };
        var request = new ODataBatchRequestItem { Id = "r2", Method = "GET", Url = "$r1?$select=name" };

        var ok = ODataBatchHandler.TryResolveContentIdReferences(
            request, new Dictionary<string, ODataBatchResponseItem> { ["r1"] = created }, out var resolved, out var error);

        ok.Should().BeTrue(error);
        resolved.Url.Should().Be("odata/Features(LayerId=1,ObjectId=7)?$select=name");
    }

    [UnitTheory]
    [InlineData("""{"parent@odata.bind":"$missing"}""", "Unknown Content-ID reference '$missing'.")]
    [InlineData("""{"nested":{"@odata.id":"$failed"}}""", "Content-ID reference '$failed' points to a failed request.")]
    [InlineData("""{"refs@odata.bind":["$missing"]}""", "Unknown Content-ID reference '$missing'.")]
    public void TryResolveContentIdReferences_InvalidAnnotationReference_ReturnsError(string json, string expectedError)
    {
        var body = JsonSerializer.Deserialize(json, ODataJsonContext.Default.DictionaryStringObject);
        var request = new ODataBatchRequestItem
        {
            Id = "r2",
            Method = "POST",
            Url = "Features(LayerId=1)",
            Body = body
        };

        var ok = ODataBatchHandler.TryResolveContentIdReferences(
            request, _responsesById, out _, out var error);

        ok.Should().BeFalse();
        error.Should().Be(expectedError);
    }

    [UnitTest]
    public async Task HandleBatchRequestAsync_DependentDelete_PublishesDeleteEventForResolvedObjectId()
    {
        var published = new List<FeatureChangeEventRequest>();
        var (provider, operationHandler) = CreateDependentDeleteHarness(published);
        await using var _ = provider;

        const string batchJson = """
            {
              "requests": [
                {
                  "id": "r1",
                  "method": "POST",
                  "url": "Layers(1)/Features",
                  "body": { "Attributes": { "name": "created" } }
                },
                {
                  "id": "r2",
                  "method": "DELETE",
                  "url": "$r1",
                  "dependsOn": ["r1"]
                }
              ]
            }
            """;
        var context = CreateBatchHttpContext(provider, batchJson);

        var result = await operationHandler.HandleBatchRequestAsync(context, CancellationToken.None);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, body);
        published.Should().Contain(evt => evt.Operation == "delete" && evt.LayerId == 1 && evt.ObjectId == 7, body);
    }

    [UnitTest]
    public async Task HandleBatchRequestAsync_AtomicContentIdPatch_PreservesOmittedCreateAttributes()
    {
        var capturedBatches = new List<FeatureEditBatch>();
        var (provider, operationHandler) = CreateAtomicContentIdHarness(capturedBatches);
        await using var _ = provider;

        const string batchJson = """
            {"requests":[
              {"id":"c1","atomicityGroup":"g1","method":"POST","url":"Layers(1)/Features","body":{"name":"Alice","code":"A1"}},
              {"id":"u1","atomicityGroup":"g1","method":"PATCH","url":"$c1","body":{"name":"Bob"}}
            ]}
            """;
        var context = CreateBatchHttpContext(provider, batchJson);

        var result = await operationHandler.HandleBatchRequestAsync(context, CancellationToken.None);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, body);
        using var doc = JsonDocument.Parse(body);
        var responses = doc.RootElement.GetProperty("responses").EnumerateArray().ToList();
        responses.Should().ContainSingle(r => r.GetProperty("id").GetString() == "c1" && r.GetProperty("status").GetInt32() == 201, body);
        responses.Should().ContainSingle(r => r.GetProperty("id").GetString() == "u1" && r.GetProperty("status").GetInt32() == 204, body);

        var created = capturedBatches.Should().ContainSingle().Subject.Creates.Should().ContainSingle().Subject;
        created.Attributes.Should().ContainKey("name").WhoseValue.Should().Be("Bob");
        created.Attributes.Should().ContainKey("code").WhoseValue.Should().Be("A1");
    }

    private static (ServiceProvider Provider, ODataBatchOperationHandler Handler) CreateAtomicContentIdHarness(
        List<FeatureEditBatch> capturedBatches)
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource("res-1", "cities", MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String },
                    new MetadataV2Field { Name = "code", Type = MetadataV2FieldType.String }
                ])
            .AddStorageBinding("bind-1", "res-1", "honua.features", storageLayerId: 1)
            .AddService("svc-1", "test", protocols: [ServiceProtocols.OData])
            .AddPublication("pub-1", "svc-1", "res-1", layerIndex: 1, storageBindingId: "bind-1", isPrimary: true)
            .BuildProvider();

        var writer = new SequentialFeatureWriter(
            capturedBatches,
            FeatureEditResult.Success(1, 0, 0, [7], [EditOperationResult.Success(7)]));
        var reader = Substitute.For<IFeatureReader, IManagedFeatureWriteSupport>();
        ((IManagedFeatureWriteSupport)reader).SupportsManagedWritesAsync(default, default).ReturnsForAnyArgs(true);
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        publisher.PublishAsync(Arg.Any<FeatureChangeEventRequest>(), Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        return CreateBatchHarness(new TestHarnessDependencies
        {
            GraphProvider = graphProvider,
            Reader = reader,
            Writer = writer,
            Publisher = publisher
        });
    }

    private static (ServiceProvider Provider, ODataBatchOperationHandler Handler) CreateBatchHarness(
        TestHarnessDependencies harness)
    {
        var provider = BuildODataServiceProvider(harness);
        var deps = new ODataBatchDependencies(
            harness.Reader,
            harness.Writer,
            Substitute.For<IGeometryService>(),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            Substitute.For<ICrsRegistry>(),
            new EditLimits(),
            new ODataValidationService(
                new CommonQueryValidator(Options.Create(new LimitsOptions())),
                Options.Create(new ODataOptions())),
            new ETagService(),
            new ODataEditParameterAdapter(NullLogger<ODataEditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance),
            new FeatureMutationEventService(harness.Publisher));
        return (provider, new ODataBatchOperationHandler(deps, NullLogger<ODataBatchOperationHandler>.Instance));
    }

    private static (ServiceProvider Provider, ODataBatchOperationHandler Handler) CreateDependentDeleteHarness(
        List<FeatureChangeEventRequest> published)
    {
        var graphProvider = new TestMetadataV2GraphBuilder()
            .AddResource("res-1", "cities", MetadataV2ObjectType.FeatureDataset,
                fields: [new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String }])
            .AddStorageBinding("bind-1", "res-1", "honua.features", storageLayerId: 1)
            .AddService("svc-1", "test", protocols: [ServiceProtocols.OData])
            .AddPublication("pub-1", "svc-1", "res-1", layerIndex: 1, storageBindingId: "bind-1", isPrimary: true)
            .BuildProvider();

        var writer = new SequentialFeatureWriter(
            FeatureEditResult.Success(1, 0, 0, [7], [EditOperationResult.Success(7)]),
            FeatureEditResult.Success(0, 0, 1, deleteResults: [EditOperationResult.Success(7)]));
        var reader = Substitute.For<IFeatureReader, IManagedFeatureWriteSupport>();
        ((IManagedFeatureWriteSupport)reader).SupportsManagedWritesAsync(default, default).ReturnsForAnyArgs(true);
        reader.GetAsync(1, 7, Arg.Any<CancellationToken>())
            .Returns(Feature.Create(7, null, ImmutableDictionary<string, object?>.Empty.Add("name", "created")));

        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        publisher.PublishAsync(Arg.Do<FeatureChangeEventRequest>(published.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        return CreateBatchHarness(new TestHarnessDependencies
        {
            GraphProvider = graphProvider,
            Reader = reader,
            Writer = writer,
            Publisher = publisher
        });
    }

    private sealed class TestHarnessDependencies
    {
        public required IMetadataV2GraphProvider GraphProvider { get; init; }
        public required IFeatureReader Reader { get; init; }
        public required IFeatureWriter Writer { get; init; }
        public required IFeatureChangeEventPublisher Publisher { get; init; }
    }

    private static ServiceProvider BuildODataServiceProvider(TestHarnessDependencies harness)
    {
        var services = new ServiceCollection();
        RegisterODataCoreServices(services, harness);
        RegisterODataStubServices(services);
        services.AddOData();
        return services.BuildServiceProvider();
    }

    private static void RegisterODataCoreServices(ServiceCollection services, TestHarnessDependencies harness)
    {
        services.AddLogging();
        services.AddValidationServices();
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        services.AddSingleton(harness.GraphProvider);
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        var postgisProvider = Substitute.For<IFeatureDataProvider>();
        postgisProvider.ProviderName.Returns(DataProviderNames.Postgis);
        postgisProvider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        postgisProvider.Reader.Returns(harness.Reader);
        postgisProvider.Writer.Returns(harness.Writer);
        var router = new Honua.Core.Features.FeatureStore.Services.FeatureProviderQueryRouter(
            Substitute.For<ISecureConnectionRegistry>(),
            new Honua.Core.Features.FeatureStore.Services.FeatureDataProviderRegistry([postgisProvider]));
        services.AddSingleton(router);
        services.AddSingleton(harness.Reader);
        services.AddSingleton(harness.Writer);
        services.AddSingleton(new FeatureMutationEventService(harness.Publisher));
    }

    private static void RegisterODataStubServices(ServiceCollection services)
    {
        services.AddSingleton(Substitute.For<IRelationshipStore>());
        services.AddSingleton(Substitute.For<IStreamingFeatureStore>());
        services.AddSingleton(Substitute.For<IResponseCache>());
        services.AddSingleton(Options.Create(new CacheOptions()));
        services.AddSingleton(Substitute.For<Honua.Core.Queries.Filters.ISqlFilterTranslator>());
        services.AddSingleton(Substitute.For<IResourceValidator>());
        services.AddSingleton(Substitute.For<IGeometryService>());
        services.AddSingleton(Substitute.For<IGeometryValidator>());
        services.AddSingleton(Substitute.For<ICrsRegistry>());
        services.AddSingleton<IETagService, ETagService>();
        services.AddSingleton(new FeatureMutationValidator(Substitute.For<IGeometryValidator>()));
        services.AddSingleton<IEditParameterAdapter<ODataEditRequest>>(new ODataEditParameterAdapter(NullLogger<ODataEditParameterAdapter>.Instance));
        services.AddSingleton<IEditProcessor>(new EditProcessor(NullLogger<EditProcessor>.Instance));
        services.AddSingleton(Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }));
        services.AddSingleton(Options.Create(new LimitsOptions()));
        services.AddSingleton(Options.Create(new ODataOptions()));
    }

    private static DefaultHttpContext CreateBatchHttpContext(ServiceProvider provider, string batchJson)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = provider,
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "editor")],
                "Test"))
        };
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/odata/$batch";
        context.Request.ContentType = "application/json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(batchJson));
        context.Response.Body = new MemoryStream();
        return context;
    }

    private sealed class SequentialFeatureWriter : IFeatureWriter
    {
        private readonly FeatureEditResult[] _results;
        private readonly List<FeatureEditBatch>? _capturedBatches;
        private int _index;

        public SequentialFeatureWriter(params FeatureEditResult[] results)
            => _results = results;

        public SequentialFeatureWriter(List<FeatureEditBatch> capturedBatches, params FeatureEditResult[] results)
        {
            _capturedBatches = capturedBatches;
            _results = results;
        }

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            _capturedBatches?.Add(editBatch);
            return Task.FromResult(_results[_index++]);
        }
    }
}
