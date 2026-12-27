// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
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
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Api.Features;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.Protocols.Ogc.Common;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OgcApi.UnitTests.Features;

[Protocol(TestProtocols.OgcApiFeatures)]
[Operation(Operations.Security)]
public sealed class OgcFeaturesBatchPerOperationAccessTests
{
    private const string ServiceName = "parcels";
    private const string LayerName = "parcels";
    private const string CollectionId = "pub-parcels";

    private const string CreateBatch =
        """{"operations":[{"id":"c1","type":"CREATE","feature":{"type":"Feature","geometry":null,"properties":{"name":"New"}}}]}""";

    private const string UpdateBatch =
        """{"operations":[{"id":"u1","type":"UPDATE","featureId":"42","feature":{"type":"Feature","id":42,"geometry":null,"properties":{"name":"Updated"}}}]}""";

    private const string DeleteBatch =
        """{"operations":[{"id":"d1","type":"DELETE","featureId":"42"}]}""";

    [UnitTheory]
    [InlineData(CreateBatch)]
    [InlineData(DeleteBatch)]
    public async Task HandleBatchOperationAsync_UpdateOnlyAccessPolicyWithEditorRole_RejectsCreateAndDelete(string body)
    {
        var (status, writer) = await ExecuteBatchAsync(new BatchScenario(body, ["update"], ["editor", "update-only"]));

        status.Should().Be(StatusCodes.Status403Forbidden);
        writer.ApplyCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task HandleBatchOperationAsync_UpdateOnlyAccessPolicyWithEditorRole_AllowsUpdate()
    {
        var (status, writer) = await ExecuteBatchAsync(new BatchScenario(UpdateBatch, ["update"], ["editor", "update-only"]));

        status.Should().Be(StatusCodes.Status200OK);
        writer.ApplyCalls.Should().Be(1);
    }

    [UnitTest]
    public async Task HandleBatchOperationAsync_InsertOnlyGrant_AllowsCreateOnlyBatchAndRejectsDelete()
    {
        var (createStatus, createWriter) = await ExecuteBatchAsync(new BatchScenario(CreateBatch, ["insert"], ["insert-only"]));
        createStatus.Should().Be(StatusCodes.Status200OK);
        createWriter.ApplyCalls.Should().Be(1);

        var (deleteStatus, deleteWriter) = await ExecuteBatchAsync(new BatchScenario(DeleteBatch, ["insert"], ["insert-only"]));
        deleteStatus.Should().Be(StatusCodes.Status403Forbidden);
        deleteWriter.ApplyCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task HandleBatchOperationAsync_DeleteOnlyGrant_AllowsDeleteOnlyBatchAndRejectsCreate()
    {
        var (deleteStatus, deleteWriter) = await ExecuteBatchAsync(new BatchScenario(DeleteBatch, ["delete"], ["delete-only"]));
        deleteStatus.Should().Be(StatusCodes.Status200OK);
        deleteWriter.ApplyCalls.Should().Be(1);

        var (createStatus, createWriter) = await ExecuteBatchAsync(new BatchScenario(CreateBatch, ["delete"], ["delete-only"]));
        createStatus.Should().Be(StatusCodes.Status403Forbidden);
        createWriter.ApplyCalls.Should().Be(0);
    }

    [UnitTest]
    public async Task HandleBatchOperationAsync_NoWriteGrants_RejectsBeforeParsingBody()
    {
        var (status, writer) = await ExecuteBatchAsync(new BatchScenario("not-even-json", [], ["viewer"]));

        status.Should().Be(StatusCodes.Status403Forbidden);
        writer.ApplyCalls.Should().Be(0);
    }

    private sealed record BatchScenario(string Body, string[] GrantedOperations, string[] Roles);

    private static async Task<(int Status, RecordingWriter Writer)> ExecuteBatchAsync(BatchScenario scenario)
    {
        var writer = new RecordingWriter();
        var handler = CreateHandler(writer);
        var context = BuildRequestContext(scenario, BuildServices(scenario.GrantedOperations));

        var result = await handler.HandleBatchOperationAsync(CollectionId, context, CancellationToken.None);
        await result.ExecuteAsync(context);
        return (context.Response.StatusCode, writer);
    }

    private static ServiceProvider BuildServices(string[] grantedOperations)
        => new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton(BuildGraphProvider())
            .AddSingleton(CreateDenyFallbackEvaluator())
            .AddSingleton(BuildRoleStore(grantedOperations))
            .AddSingleton<IPermissionResolver, PermissionResolver>()
            .AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }))
            .BuildServiceProvider();

    private static IMetadataV2GraphProvider BuildGraphProvider()
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-parcels",
                LayerName,
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true }
                ])
            .AddStorageBinding("bind-parcels", "res-parcels", "public.parcels", storageLayerId: 7)
            .AddService("svc-parcels", ServiceName, protocols: [ServiceProtocols.OgcFeatures])
            .AddPublication(
                CollectionId, "svc-parcels", "res-parcels", layerIndex: 7, storageBindingId: "bind-parcels",
                isPrimary: true, publicationType: MetadataV2LayerType.OgcCollection)
            .Build();
        var snapshotProvider = Substitute.For<IMetadataV2GraphProvider>();
        snapshotProvider.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(new MetadataV2GraphSnapshot(graph, "\"etag\"", DateTimeOffset.UtcNow));
        return snapshotProvider;
    }

    private static IRoleStore BuildRoleStore(string[] grantedOperations)
    {
        var roleStore = Substitute.For<IRoleStore>();
        roleStore.GetEffectivePermissionsAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new EffectivePermissions
            {
                UserId = call.ArgAt<string>(0),
                Roles = call.ArgAt<IReadOnlyList<string>>(1),
                Permissions = grantedOperations
                    .Select(op => new PermissionGrant { Service = ServiceName, Layer = LayerName, Operation = op })
                    .ToArray()
            }));
        return roleStore;
    }

    private static OgcFeaturesTransactionHandler CreateHandler(RecordingWriter writer)
    {
        var existing = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("name", "Existing"));
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(7, 42, Arg.Any<CancellationToken>()).Returns(existing);
        reader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [existing]));

        var geometry = new OgcFeaturesGeometryServices(
            Substitute.For<IGeometryService>(),
            Substitute.For<ICoordinateTransformService>(),
            Options.Create(new LimitsOptions()));
        var dependencies = new OgcFeaturesEditDependencies(
            reader,
            writer,
            new WellKnownCrsRegistry(),
            geometry,
            new OgcFeaturesEditParameterAdapter(NullLogger<OgcFeaturesEditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance),
            Substitute.For<IQueryProcessor>(),
            new ETagService(),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>()));
        return new OgcFeaturesTransactionHandler(dependencies, NullLogger<OgcFeaturesTransactionHandler>.Instance);
    }

    private static DefaultHttpContext BuildRequestContext(BatchScenario scenario, IServiceProvider services)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            TraceIdentifier = "trace-ogc-batch-auth",
            User = new ClaimsPrincipal(new ClaimsIdentity(
                scenario.Roles.Select(role => new Claim(ClaimTypes.Role, role))
                    .Prepend(new Claim(ClaimTypes.NameIdentifier, "alice")),
                "Test"))
        };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = MediaTypes.Json;
        var bytes = Encoding.UTF8.GetBytes(scenario.Body);
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static IAccessPolicyEvaluator CreateDenyFallbackEvaluator()
    {
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(call => DenyFallback(call.ArgAt<ClaimsPrincipal>(0)));
        evaluator.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(call => Task.FromResult(DenyFallback(call.ArgAt<ClaimsPrincipal>(0))));
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(call => DenyFallback(call.ArgAt<ClaimsPrincipal>(0)));
        evaluator.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(call => Task.FromResult(DenyFallback(call.ArgAt<ClaimsPrincipal>(0))));
        return evaluator;
    }

    private static AccessDecision DenyFallback(ClaimsPrincipal principal)
        => principal.Identity?.IsAuthenticated == true
            ? AccessDecision.Forbidden("Explicit per-operation grant required.")
            : AccessDecision.RequiresAuth("Authentication is required.");

    private sealed class RecordingWriter : IFeatureWriter
    {
        public int ApplyCalls { get; private set; }

        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
        {
            ApplyCalls++;
            var creates = ImmutableArray.CreateBuilder<EditOperationResult>();
            var updates = ImmutableArray.CreateBuilder<EditOperationResult>();
            var deletes = ImmutableArray.CreateBuilder<EditOperationResult>();
            var createdIds = ImmutableArray.CreateBuilder<long>();
            foreach (var row in FeatureEditRows.Enumerate(editBatch))
            {
                if (row.Kind == FeatureEditOperationKind.Create)
                {
                    createdIds.Add(101);
                    creates.Add(EditOperationResult.Success(101));
                }
                else if (row.Kind == FeatureEditOperationKind.Update)
                {
                    updates.Add(EditOperationResult.Success(row.ObjectId ?? 42));
                }
                else if (row.Kind == FeatureEditOperationKind.Delete)
                {
                    deletes.Add(EditOperationResult.Success(row.ObjectId ?? 42));
                }
            }

            return Task.FromResult(FeatureEditResult.Success(
                creates.Count,
                updates.Count,
                deletes.Count,
                createdIds: createdIds.ToImmutable(),
                createResults: creates.ToImmutable(),
                updateResults: updates.ToImmutable(),
                deleteResults: deletes.ToImmutable()));
        }

        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<bool> DeleteAsync(int layerId, long featureId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
