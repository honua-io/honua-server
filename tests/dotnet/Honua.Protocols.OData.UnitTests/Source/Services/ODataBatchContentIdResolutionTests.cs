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
using Microsoft.Extensions.Logging;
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
        var published = new List<FeatureChangeEventRequest>();
        publisher.PublishAsync(Arg.Do<FeatureChangeEventRequest>(published.Add), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);

        var loggedErrors = new List<string>();
        var loggerProvider = new CapturingLoggerProvider(loggedErrors);
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(loggerProvider));
        services.AddValidationServices();
        services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build());
        services.AddSingleton<IMetadataV2GraphProvider>(graphProvider);
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        var postgisProvider = Substitute.For<IFeatureDataProvider>();
        postgisProvider.ProviderName.Returns(Honua.Core.Features.FeatureStore.Domain.DataProviderNames.Postgis);
        postgisProvider.Capabilities.Returns(FeatureProviderCapabilities.ReadWritePostgis);
        postgisProvider.Reader.Returns(reader);
        postgisProvider.Writer.Returns(writer);
        var router = new Honua.Core.Features.FeatureStore.Services.FeatureProviderQueryRouter(
            Substitute.For<Honua.Core.Features.Security.Abstractions.ISecureConnectionRegistry>(),
            new Honua.Core.Features.FeatureStore.Services.FeatureDataProviderRegistry([postgisProvider]));
        services.AddSingleton(router);
        services.AddSingleton<IFeatureReader>(reader);
        services.AddSingleton<IFeatureWriter>(writer);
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
        services.AddSingleton(new FeatureMutationEventService(publisher));
        services.AddSingleton(Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }));
        services.AddSingleton(Options.Create(new LimitsOptions()));
        services.AddSingleton(Options.Create(new ODataOptions()));
        services.AddOData();
        using var provider = services.BuildServiceProvider();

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

        var deps = new ODataBatchDependencies(
            reader,
            writer,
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
            new FeatureMutationEventService(publisher));
        var operationHandler = new ODataBatchOperationHandler(deps, loggerProvider.CreateLogger<ODataBatchOperationHandler>());

        var result = await operationHandler.HandleBatchRequestAsync(context, CancellationToken.None);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var body = await new StreamReader(context.Response.Body).ReadToEndAsync();
        var details = $"{body} | logs={string.Join(" ;; ", loggedErrors)}";

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK, details);
        published.Should().Contain(evt => evt.Operation == "delete" && evt.LayerId == 1 && evt.ObjectId == 7, details);
    }

    private sealed class SequentialFeatureWriter(params FeatureEditResult[] results) : IFeatureWriter
    {
        private int _index;

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
            => Task.FromResult(results[_index++]);
    }

    private sealed class CapturingLoggerProvider(List<string> messages) : Microsoft.Extensions.Logging.ILoggerProvider
    {
        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName)
            => new CapturingLogger(categoryName, messages);

        public Microsoft.Extensions.Logging.ILogger<T> CreateLogger<T>()
            => new CapturingTypedLogger<T>(messages);

        public void Dispose() { }

        private sealed class CapturingLogger(string category, List<string> messages) : Microsoft.Extensions.Logging.ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => logLevel >= Microsoft.Extensions.Logging.LogLevel.Warning;
            public void Log<TState>(
                Microsoft.Extensions.Logging.LogLevel logLevel,
                Microsoft.Extensions.Logging.EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    messages.Add($"[{category}] {formatter(state, exception)} {exception}");
                }
            }
        }

        private sealed class CapturingTypedLogger<T>(List<string> messages) : Microsoft.Extensions.Logging.ILogger<T>
        {
            private readonly CapturingLogger _inner = new(typeof(T).Name, messages);
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => _inner.BeginScope(state);
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => _inner.IsEnabled(logLevel);
            public void Log<TState>(
                Microsoft.Extensions.Logging.LogLevel logLevel,
                Microsoft.Extensions.Logging.EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter) => _inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}
