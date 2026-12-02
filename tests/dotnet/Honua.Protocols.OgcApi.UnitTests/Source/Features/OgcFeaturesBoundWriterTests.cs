// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Events.Outbox;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OgcApi.UnitTests.Features;

[Protocol(TestProtocols.OgcApiFeatures)]
public sealed class OgcFeaturesBoundWriterTests
{
    [UnitTest]
    [Operation(Operations.Create)]
    public async Task HandleCreateFeatureAsync_SourceBackedWithBoundWriter_WritesThroughBoundWriterAndPublishesEvent()
    {
        var harness = CreateHarness(HarnessMode.Writable);
        var context = harness.CreateRequest(HttpMethods.Post, "application/geo+json",
            """{"type":"Feature","geometry":null,"properties":{"name":"Alpha"}}""");

        var result = await harness.Crud.HandleCreateFeatureAsync("pub-sql", context, CancellationToken.None);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status201Created);
        harness.BoundWriter.ApplyCalls.Should().Be(1);
        harness.HostWriter.ApplyCalls.Should().Be(0);
        await harness.Publisher.Received(1).PublishAsync(
            Arg.Is<FeatureChangeEventRequest>(e => e.Operation == "create" && e.ObjectId == 101),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task HandleReplaceFeatureAsync_SourceBackedWithBoundWriter_WritesThroughBoundWriter()
    {
        var harness = CreateHarness(HarnessMode.Writable);
        var context = harness.CreateRequest(HttpMethods.Put, "application/geo+json",
            """{"type":"Feature","id":42,"geometry":null,"properties":{"name":"Replaced"}}""");

        var result = await harness.Transaction.HandleReplaceFeatureAsync("pub-sql", "42", null, context, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        harness.BoundWriter.ApplyCalls.Should().Be(1);
        harness.HostWriter.ApplyCalls.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task HandlePatchFeatureAsync_SourceBackedWithBoundWriter_WritesThroughBoundWriter()
    {
        var harness = CreateHarness(HarnessMode.Writable);
        var context = harness.CreateRequest(HttpMethods.Patch, "application/merge-patch+json",
            """{"properties":{"name":"Patched"}}""");

        var result = await harness.Transaction.HandlePatchFeatureAsync("pub-sql", "42", null, context, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status200OK);
        harness.BoundWriter.ApplyCalls.Should().Be(1);
        harness.HostWriter.ApplyCalls.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.Delete)]
    public async Task HandleDeleteFeatureAsync_SourceBackedWithBoundWriter_DeletesThroughBoundWriterAndPublishesEvent()
    {
        var harness = CreateHarness(HarnessMode.Writable);
        var context = harness.CreateRequest(HttpMethods.Delete, "application/json", string.Empty);

        var result = await harness.Crud.HandleDeleteFeatureAsync("pub-sql", "42", null, context, CancellationToken.None);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status204NoContent);
        harness.BoundWriter.ApplyCalls.Should().Be(1);
        harness.HostWriter.ApplyCalls.Should().Be(0);
        await harness.Publisher.Received(1).PublishAsync(
            Arg.Is<FeatureChangeEventRequest>(e => e.Operation == "delete" && e.ObjectId == 42),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task HandleBatchOperationAsync_SourceBackedWithBoundWriter_WritesThroughBoundWriter()
    {
        var harness = CreateHarness(HarnessMode.Writable);
        var context = harness.CreateRequest(HttpMethods.Post, "application/json",
            """
            {
              "operations": [
                {"id":"c1","type":"create","feature":{"type":"Feature","geometry":null,"properties":{"name":"New"}}},
                {"id":"u1","type":"update","featureId":"42","feature":{"type":"Feature","id":42,"geometry":null,"properties":{"name":"Upd"}}},
                {"id":"d1","type":"delete","featureId":"42"}
              ]
            }
            """);

        var result = await harness.Transaction.HandleBatchOperationAsync("pub-sql", context, CancellationToken.None);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status200OK);
        harness.BoundWriter.ApplyCalls.Should().Be(1);
        harness.HostWriter.ApplyCalls.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task HandleCreateFeatureAsync_SourceBackedWithoutBoundWriter_Returns501()
    {
        var harness = CreateHarness(HarnessMode.ReadOnly);
        var context = harness.CreateRequest(HttpMethods.Post, "application/geo+json",
            """{"type":"Feature","geometry":null,"properties":{"name":"Blocked"}}""");

        var result = await harness.Crud.HandleCreateFeatureAsync("pub-sql", context, CancellationToken.None);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status501NotImplemented);
        harness.HostWriter.ApplyCalls.Should().Be(0);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public async Task CreateDeleteAndBatch_WhenWriterThrowsNotSupported_MapTo405InsteadOf500()
    {
        var harness = CreateHarness(HarnessMode.Unsupported);

        var createResult = await harness.Crud.HandleCreateFeatureAsync(
            "pub-sql",
            harness.CreateRequest(HttpMethods.Post, "application/geo+json",
                """{"type":"Feature","geometry":null,"properties":{"name":"Alpha"}}"""),
            CancellationToken.None);
        var deleteResult = await harness.Crud.HandleDeleteFeatureAsync(
            "pub-sql", "42", null,
            harness.CreateRequest(HttpMethods.Delete, "application/json", string.Empty),
            CancellationToken.None);
        var batchResult = await harness.Transaction.HandleBatchOperationAsync(
            "pub-sql",
            harness.CreateRequest(HttpMethods.Post, "application/json",
                """{"operations":[{"id":"c1","type":"create","feature":{"type":"Feature","geometry":null,"properties":{"name":"New"}}}]}"""),
            CancellationToken.None);

        createResult.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status405MethodNotAllowed);
        deleteResult.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status405MethodNotAllowed);
        batchResult.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(StatusCodes.Status405MethodNotAllowed);
    }

    private enum HarnessMode
    {
        Writable,
        ReadOnly,
        Unsupported
    }

    private static Harness CreateHarness(HarnessMode mode)
    {
        var connectionId = Guid.NewGuid();
        var snapshot = CreateSnapshot(connectionId);
        var existing = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("name", "Existing"));
        var created = Feature.Create(101, null, ImmutableDictionary<string, object?>.Empty.Add("name", "Alpha"));

        var hostWriter = new RecordingWriter(supportsOutbox: true, throwNotSupported: false);

        var boundReader = Substitute.For<IFeatureReader>();
        boundReader.GetAsync(7, 42, Arg.Any<CancellationToken>()).Returns(existing);
        boundReader.GetAsync(7, 101, Arg.Any<CancellationToken>()).Returns(created);
        boundReader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [existing]));

        var boundWriter = new RecordingWriter(supportsOutbox: false, throwNotSupported: mode == HarnessMode.Unsupported);

        var provider = Substitute.For<IFeatureDataProvider, IBindableFeatureDataProvider>();
        provider.ProviderName.Returns(DataProviderNames.SqlServer);
        provider.Capabilities.Returns(new FeatureProviderCapabilities { SupportsQuery = true });
        provider.Reader.Returns(boundReader);
        ((IBindableFeatureDataProvider)provider).CreateReaderForBinding(Arg.Any<FeatureProviderBinding>()).Returns(boundReader);
        ((IBindableFeatureDataProvider)provider).CreateWriterForBinding(Arg.Any<FeatureProviderBinding>())
            .Returns(mode == HarnessMode.ReadOnly ? null : boundWriter);

        var connectionRegistry = Substitute.For<ISecureConnectionRegistry>();
        connectionRegistry.GetConnectionAsync(connectionId.ToString(), Arg.Any<CancellationToken>())
            .Returns(new DataConnection
            {
                ConnectionId = connectionId,
                Provider = DataProviderNames.SqlServer,
                Name = "rds-sqlserver",
                IsActive = true,
                SecretType = "aws",
                SecretRef = "aws:secretsmanager:test"
            });

        var router = new FeatureProviderQueryRouter(
            connectionRegistry,
            new FeatureDataProviderRegistry([provider]),
            DataProviderNames.Postgis);

        var snapshotProvider = Substitute.For<IMetadataV2GraphProvider>();
        snapshotProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);

        var serviceProvider = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton(snapshotProvider)
            .AddSingleton(router)
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }))
            .BuildServiceProvider();

        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        var events = new FeatureMutationEventService(publisher, outboxCapabilityProvider: hostWriter);
        var geometry = new OgcFeaturesGeometryServices(
            Substitute.For<IGeometryService>(),
            Substitute.For<ICoordinateTransformService>(),
            Options.Create(new LimitsOptions()));
        var adapter = new OgcFeaturesEditParameterAdapter(NullLogger<OgcFeaturesEditParameterAdapter>.Instance);
        var processor = new EditProcessor(NullLogger<EditProcessor>.Instance);
        var validator = new FeatureMutationValidator(Substitute.For<IGeometryValidator>());
        var dependencies = new OgcFeaturesEditDependencies(
            Substitute.For<IFeatureReader>(),
            hostWriter,
            new WellKnownCrsRegistry(),
            geometry,
            adapter,
            processor,
            Substitute.For<IQueryProcessor>(),
            new ETagService(),
            validator,
            events);

        return new Harness(
            new OgcFeaturesCrudHandler(dependencies, NullLogger<OgcFeaturesCrudHandler>.Instance),
            new OgcFeaturesTransactionHandler(dependencies, NullLogger<OgcFeaturesTransactionHandler>.Instance),
            serviceProvider,
            hostWriter,
            boundWriter,
            publisher);
    }

    private static MetadataV2GraphSnapshot CreateSnapshot(Guid connectionId)
    {
        var graphJson = $$"""
            {
              "services": [
                {
                  "metadata": { "id": "svc", "name": "svc" },
                  "protocols": ["OgcFeatures"],
                  "options": { "capabilities": ["Query", "Create", "Update", "Delete", "Editing"] }
                }
              ],
              "connections": [
                { "metadata": { "id": "{{connectionId}}" }, "type": "database", "provider": "sqlserver" }
              ],
              "resources": [
                {
                  "metadata": { "id": "res-sql", "name": "parcels" },
                  "type": "feature-dataset",
                  "storageBindingIds": ["bind-sql"],
                  "schemaFields": [
                    { "name": "objectid", "type": "biginteger", "nullable": false, "semanticRoles": ["id.primary"] },
                    { "name": "name", "type": "string", "nullable": true, "editable": true }
                  ]
                }
              ],
              "storageBindings": [
                {
                  "metadata": { "id": "bind-sql" },
                  "resourceId": "res-sql",
                  "connectionId": "{{connectionId}}",
                  "storageType": "relational-table",
                  "locator": "dbo.parcels",
                  "storageLayerId": 7,
                  "options": { "sourceBacked": true }
                }
              ],
              "publications": [
                {
                  "metadata": { "id": "pub-sql", "name": "parcels" },
                  "resourceId": "res-sql",
                  "serviceId": "svc",
                  "storageBindingId": "bind-sql",
                  "identifier": { "value": "pub-sql", "isNumeric": false }
                }
              ]
            }
            """;

        var graph = JsonSerializer.Deserialize(graphJson, MetadataV2JsonContext.Default.MetadataV2Graph)!;
        return new MetadataV2GraphSnapshot(graph, "etag", DateTimeOffset.UnixEpoch);
    }

    private sealed record Harness(
        OgcFeaturesCrudHandler Crud,
        OgcFeaturesTransactionHandler Transaction,
        IServiceProvider Services,
        RecordingWriter HostWriter,
        RecordingWriter BoundWriter,
        IFeatureChangeEventPublisher Publisher)
    {
        public DefaultHttpContext CreateRequest(string method, string contentType, string body)
        {
            var context = new DefaultHttpContext
            {
                RequestServices = Services,
                TraceIdentifier = "trace-ogc-bound",
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "editor")], "Test"))
            };
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("example.test");
            context.Request.Method = method;
            context.Request.ContentType = contentType;
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentLength = bytes.Length;
            context.Response.Body = new MemoryStream();
            return context;
        }
    }

    private sealed class RecordingWriter(bool supportsOutbox, bool throwNotSupported) : IFeatureWriter, IOutboxCapabilityProvider
    {
        public bool SupportsTransactionalOutbox => supportsOutbox;
        public string? CapabilityLimitationDescription => null;
        public int ApplyCalls { get; private set; }

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            ApplyCalls++;
            if (throwNotSupported)
            {
                throw new NotSupportedException("Operation unsupported.");
            }
            var rows = FeatureEditRows.Enumerate(editBatch);
            ImmutableArray<EditOperationResult> ForKind(FeatureEditOperationKind kind)
                => [.. rows.Where(r => r.Kind == kind).Select(r => EditOperationResult.Success(r.ObjectId ?? 101))];
            var createResults = ForKind(FeatureEditOperationKind.Create);
            var updateResults = ForKind(FeatureEditOperationKind.Update);
            var deleteResults = ForKind(FeatureEditOperationKind.Delete);
            return Task.FromResult(FeatureEditResult.Success(
                createResults.Length,
                updateResults.Length,
                deleteResults.Length,
                createdIds: [.. createResults.Select(r => r.ObjectId!.Value)],
                createResults: createResults,
                updateResults: updateResults,
                deleteResults: deleteResults));
        }
    }
}
