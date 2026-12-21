// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.ReadOnlyProviders;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Honua.TestKit.Helpers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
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
    [Operation(Operations.Create)]
    public async Task HandleCreateFeatureAsync_WhenTheCommittedRowCannotBeReadBack_AcknowledgesTheCreateAndPublishesEvent()
    {
        var harness = CreateHarness(HarnessMode.WritableWithoutReadback);
        var context = harness.CreateRequest(HttpMethods.Post, "application/geo+json",
            """{"type":"Feature","geometry":null,"properties":{"name":"Alpha"}}""");

        var result = await harness.Crud.HandleCreateFeatureAsync("pub-sql", context, CancellationToken.None);

        result.Should().BeAssignableTo<IStatusCodeHttpResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status201Created);
        await harness.Publisher.Received(1).PublishAsync(
            Arg.Is<FeatureChangeEventRequest>(e => e.Operation == "create" && e.ObjectId == 101),
            Arg.Any<CancellationToken>());
    }

    [UnitTest]
    [Operation(Operations.Update)]
    public async Task HandleReplaceFeatureAsync_WhenTheCommittedRowCannotBeReadBack_AcknowledgesTheUpdateAndPublishesEvent()
    {
        var harness = CreateHarness(HarnessMode.WritableWithoutReadback);
        var context = harness.CreateRequest(HttpMethods.Put, "application/geo+json",
            """{"type":"Feature","id":42,"geometry":null,"properties":{"name":"Replaced"}}""");

        var result = await harness.Transaction.HandleReplaceFeatureAsync("pub-sql", "42", null, context, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status204NoContent);
        harness.BoundWriter.ApplyCalls.Should().Be(1);
        await harness.Publisher.Received(1).PublishAsync(
            Arg.Is<FeatureChangeEventRequest>(e => e.Operation == "update" && e.ObjectId == 42),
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
        WritableWithoutReadback,
        ReadOnly,
        Unsupported
    }

    private static Harness CreateHarness(HarnessMode mode)
    {
        var connectionId = Guid.NewGuid();
        var bundle = BoundSqlServerEditFixture.CreateSnapshot(connectionId, new SourceBackedGraphSpec
        {
            Protocol = ServiceProtocols.OgcFeatures,
            Identifier = "pub-sql",
            NumericIdentifier = false
        });
        var hostWriter = new StubOutboxFeatureWriter { SupportsTransactionalOutbox = true };
        var boundWriter = new StubOutboxFeatureWriter
        {
            SupportsTransactionalOutbox = false,
            ThrowNotSupported = mode == HarnessMode.Unsupported
        };
        var services = BuildServiceProvider(
            connectionId,
            bundle.Snapshot,
            CreateBoundReader(mode == HarnessMode.WritableWithoutReadback ? boundWriter : null),
            mode == HarnessMode.ReadOnly ? null : boundWriter);
        var publisher = Substitute.For<IFeatureChangeEventPublisher>();
        var dependencies = CreateDependencies(hostWriter, publisher);
        return new Harness
        {
            Crud = new OgcFeaturesCrudHandler(dependencies, NullLogger<OgcFeaturesCrudHandler>.Instance),
            Transaction = new OgcFeaturesTransactionHandler(dependencies, NullLogger<OgcFeaturesTransactionHandler>.Instance),
            Services = services,
            HostWriter = hostWriter,
            BoundWriter = boundWriter,
            Publisher = publisher
        };
    }

    private static ServiceProvider BuildServiceProvider(
        Guid connectionId, MetadataV2GraphSnapshot snapshot, IFeatureReader boundReader, IFeatureWriter? boundWriter)
    {
        var snapshotProvider = Substitute.For<IMetadataV2GraphProvider>();
        snapshotProvider.GetCurrentAsync(Arg.Any<CancellationToken>()).Returns(snapshot);
        return new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton(snapshotProvider)
            .AddSingleton(BoundSqlServerEditFixture.CreateRouter(connectionId, boundReader, boundWriter))
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }))
            .BuildServiceProvider();
    }

    private static IFeatureReader CreateBoundReader(StubOutboxFeatureWriter? writerWhoseCommitsCannotBeReadBack)
    {
        var existing = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("name", "Existing"));
        var created = Feature.Create(101, null, ImmutableDictionary<string, object?>.Empty.Add("name", "Alpha"));
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(7, 42, Arg.Any<CancellationToken>())
            .Returns(_ => writerWhoseCommitsCannotBeReadBack is { ApplyCalls: > 0 } ? null : existing);
        reader.GetAsync(7, 101, Arg.Any<CancellationToken>())
            .Returns(_ => writerWhoseCommitsCannotBeReadBack is null ? created : null);
        reader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [existing]));
        return reader;
    }

    private static OgcFeaturesEditDependencies CreateDependencies(
        StubOutboxFeatureWriter hostWriter, IFeatureChangeEventPublisher publisher)
    {
        var events = new FeatureMutationEventService(publisher, outboxCapabilityProvider: hostWriter);
        var geometry = new OgcFeaturesGeometryServices(
            Substitute.For<IGeometryService>(),
            Substitute.For<ICoordinateTransformService>(),
            Options.Create(new LimitsOptions()));
        return new OgcFeaturesEditDependencies(
            Substitute.For<IFeatureReader>(),
            hostWriter,
            new WellKnownCrsRegistry(),
            geometry,
            new OgcFeaturesEditParameterAdapter(NullLogger<OgcFeaturesEditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance),
            Substitute.For<IQueryProcessor>(),
            new ETagService(),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            events);
    }

    private sealed record Harness
    {
        public required OgcFeaturesCrudHandler Crud { get; init; }
        public required OgcFeaturesTransactionHandler Transaction { get; init; }
        public required IServiceProvider Services { get; init; }
        public required StubOutboxFeatureWriter HostWriter { get; init; }
        public required StubOutboxFeatureWriter BoundWriter { get; init; }
        public required IFeatureChangeEventPublisher Publisher { get; init; }

        public DefaultHttpContext CreateRequest(string method, string contentType, string body)
        {
            var context = new DefaultHttpContext
            {
                RequestServices = Services,
                TraceIdentifier = "trace-ogc-bound",
                User = BoundSqlServerEditFixture.CreateEditorPrincipal()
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
}
