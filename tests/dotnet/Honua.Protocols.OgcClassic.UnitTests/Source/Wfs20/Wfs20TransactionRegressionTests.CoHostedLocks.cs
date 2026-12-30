// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Collaboration.FeatureLocks;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Collaboration;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.OgcClassic.UnitTests.Wfs20;

public sealed partial class Wfs20TransactionRegressionTests
{
    private const string CoHostedUpdateBody = """
        <wfs:Update typeName="svcA:shared">
          <wfs:Property><wfs:ValueReference>name</wfs:ValueReference><wfs:Value>updated1</wfs:Value></wfs:Property>
          <fes:Filter><fes:ResourceId rid="svcA.shared.1"/></fes:Filter>
        </wfs:Update>
        <wfs:Update typeName="svcB:shared">
          <wfs:Property><wfs:ValueReference>name</wfs:ValueReference><wfs:Value>updated2</wfs:Value></wfs:Property>
          <fes:Filter><fes:ResourceId rid="svcB.shared.2"/></fes:Filter>
        </wfs:Update>
        """;

    [UnitTest]
    public async Task HandleTransactionAsync_CoHostedPublicationsSharingStorageLayer_EnforcesLockOnSecondPublication()
    {
        var provider = CreateCoHostedPublicationsProvider();
        var reader = CreateCoHostedFeatureReader(new Dictionary<(int, long), Feature>
        {
            [(10, 1)] = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "row1")),
            [(10, 2)] = Feature.Create(2, null, ImmutableDictionary<string, object?>.Empty.Add("name", "row2"))
        });

        var appliedLayerBatches = new List<FeatureEditBatch>();
        var tx = new RecordingWriterTransaction(_ =>
            FeatureEditResult.Success(0, 1, 0, updateResults: [EditOperationResult.Success(1)]));
        var writer = new RecordingMultiModeWriter(tx, batch =>
        {
            appliedLayerBatches.Add(batch);
            return FeatureEditResult.Success(0, batch.Operations.Length, 0,
                updateResults: [.. batch.Operations.Select(op => EditOperationResult.Success(op.Feature!.Value.Id))]);
        });
        var handler = Wfs20WriteTestHandler.Create(provider, writer, reader);
        var lockService = await CreateLockedSecondPublicationServiceAsync();

        var (status, response) = await ExecuteWithLockServiceAsync(CoHostedUpdateBody, (provider, handler), lockService);

        status.Should().Be(StatusCodes.Status400BadRequest, response);
        appliedLayerBatches.Should().BeEmpty();
        tx.RollbackCount.Should().Be(1);
    }

    private static async Task<InMemoryFeatureLockService> CreateLockedSecondPublicationServiceAsync()
    {
        var lockService = new InMemoryFeatureLockService();
        (await lockService.ClaimAsync(
            FeatureRef.Canonical("svcB", 1, 2),
            new LockHolder("alice", SessionId: "sess-alice"),
            TimeSpan.FromMinutes(5),
            FeatureLockAccessContext.AuthorizedWrite,
            CancellationToken.None)).IsSuccess.Should().BeTrue();
        return lockService;
    }

    private static async Task<(int Status, string Body)> ExecuteWithLockServiceAsync(
        string action,
        (IMetadataV2GraphProvider Provider, Wfs20Handler Handler) target,
        IFeatureLockService lockService)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }));
        services.AddSingleton(target.Provider);
        services.AddSingleton(lockService);
        services.AddSingleton<IFeatureEditGuard>(new FeatureEditGuard(lockService));
        using var sp = services.BuildServiceProvider();

        var context = new DefaultHttpContext { RequestServices = sp };
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "bob"), new Claim(ClaimTypes.Name, "bob"), new Claim(ClaimTypes.Role, "editor")],
            "Test"));
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/wfs";
        context.Request.ContentType = "application/xml";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
            "<wfs:Transaction service=\"WFS\" version=\"2.0.0\" " +
            "xmlns:wfs=\"http://www.opengis.net/wfs/2.0\" " +
            "xmlns:fes=\"http://www.opengis.net/fes/2.0\" " +
            "xmlns:svcA=\"http://honua.io/wfs/svcA\" " +
            "xmlns:svcB=\"http://honua.io/wfs/svcB\">" + action + "</wfs:Transaction>"));
        context.Response.Body = new MemoryStream();

        var result = await target.Handler.HandleTransactionAsync(context, CancellationToken.None);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }

    private static IFeatureReader CreateCoHostedFeatureReader(Dictionary<(int LayerId, long ObjectId), Feature> rows)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryObjectIdsAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var layerId = call.ArgAt<int>(0);
                var query = call.ArgAt<FeatureQuery>(1);
                var matched = rows.Where(kvp => kvp.Key.LayerId == layerId).Select(kvp => kvp.Key.ObjectId);
                if (query.ObjectIds is { IsDefaultOrEmpty: false } requestedIds)
                {
                    matched = matched.Where(id => requestedIds.Contains(id));
                }

                return matched.ToImmutableArray();
            });
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var layerId = call.ArgAt<int>(0);
                var query = call.ArgAt<FeatureQuery>(1);
                var matched = rows.Where(kvp => kvp.Key.LayerId == layerId).Select(kvp => kvp.Value);
                if (query.ObjectIds is { IsDefaultOrEmpty: false } requestedIds)
                {
                    matched = matched.Where(feature => requestedIds.Contains(feature.Id));
                }

                var items = matched.ToImmutableArray();
                return QueryResult<Feature>.Create(items.Length, items);
            });
        return reader;
    }

    private static TestMetadataV2GraphProvider CreateCoHostedPublicationsProvider()
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-shared", "shared", MetadataV2ObjectType.FeatureDataset, fields: CreateCitiesResource().SchemaFields)
            .AddStorageBinding("bind-shared", "res-shared", "test.layers.10", storageLayerId: 10)
            .AddService("svc-a", "svcA", protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddService("svc-b", "svcB", protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddPublication("pub-a", "svc-a", "res-shared", layerIndex: 0, storageBindingId: "bind-shared",
                publicationType: MetadataV2LayerType.OgcCollection)
            .AddPublication("pub-b", "svc-b", "res-shared", layerIndex: 1, storageBindingId: "bind-shared",
                publicationType: MetadataV2LayerType.OgcCollection)
            .BuildProvider();

    private sealed class RecordingMultiModeWriter(
        IFeatureWriterTransaction transaction,
        Func<FeatureEditBatch, FeatureEditResult> onSingleApply) : IFeatureWriter
    {
        public Task<IFeatureWriterTransaction> BeginTransactionAsync(
            System.Data.IsolationLevel isolationLevel = System.Data.IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => Task.FromResult(transaction);
        public Task<Feature> CreateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<Feature> UpdateAsync(int layerId, Feature feature, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<bool> DeleteAsync(int layerId, long objectId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
        public Task<FeatureEditResult> ApplyEditsAsync(int layerId, FeatureEditBatch editBatch, CancellationToken cancellationToken = default)
            => Task.FromResult(onSingleApply(editBatch));
    }
}
