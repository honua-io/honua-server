// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.FeatureStore.Services;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.OgcClassic.UnitTests.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20TransactionTargetingTests
{
    private const string RenameAction =
        "<wfs:Update typeName=\"cities:cities\"><wfs:Property><wfs:ValueReference>name</wfs:ValueReference>" +
        "<wfs:Value>renamed</wfs:Value></wfs:Property><fes:Filter><fes:ResourceId rid=\"cities.cities.1\"/></fes:Filter></wfs:Update>";

    [UnitTest]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task HandleTransactionAsync_UnconditionalUpdateLosingTheSnapshotRace_RereadsAndLastWriterWins()
    {
        var store = new RacingStore(losingWrites: 1);

        var (status, body) = await ExecuteAsync(RenameAction, store);

        status.Should().Be(StatusCodes.Status200OK, body);
        body.Should().Contain("totalUpdated>1<");
        store.Written.Should().HaveCount(2);
        var replayed = store.Written[1];
        replayed.Operations.Should().ContainSingle().Which.Feature!.Value.Attributes["name"].Should().Be("renamed");
        replayed.Operations[0].Feature!.Value.Attributes.Should().NotContainKey("code", "untouched attributes stay in the store");
        replayed.Operations[0].Feature!.Value.PreserveOmittedMaskedAttributes.Should().BeTrue();
        replayed.Operations[0].Feature!.Value.PreserveOmittedGeometry.Should().BeTrue();
        replayed.Preconditions.Should().ContainSingle()
            .Which.ExpectedStateToken.Should().Be(FeatureStateToken.FromReadSnapshot(RacingStore.ChangedRow));
    }

    [UnitTest]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task HandleTransactionAsync_ActionsOnOneLayer_NameThatLayerToTheWriter()
    {
        var store = new RacingStore(losingWrites: 0);

        var (status, body) = await ExecuteAsync(
            "<wfs:Insert><cities:cities><cities:name>created</cities:name></cities:cities></wfs:Insert>" + RenameAction,
            store);

        status.Should().Be(StatusCodes.Status200OK, body);
        store.WrittenUnder.Should().Equal("svc-cities-layer-1");
    }

    [UnitTest]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task HandleTransactionAsync_SnapshotRaceNeverSettles_ReportsAConcurrentChangeConflict()
    {
        var store = new RacingStore(losingWrites: int.MaxValue);

        var (status, body) = await ExecuteAsync(RenameAction, store);

        status.Should().Be(StatusCodes.Status409Conflict, body);
        body.Should().Contain("ExceptionReport").And.Contain("exceptionCode=\"OperationProcessingFailed\"");
        body.Should().Contain(EditOperationResult.ConcurrentChangeMessage);
        body.Should().NotContain("precondition");
        store.Written.Count.Should().BeGreaterThan(1);
    }

    [UnitTest]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    public async Task HandleTransactionAsync_TransactionThatAlsoInserts_IsNotReplayed()
    {
        var store = new RacingStore(losingWrites: int.MaxValue);

        var (status, body) = await ExecuteAsync(
            "<wfs:Insert><cities:cities><cities:name>created</cities:name></cities:cities></wfs:Insert>" + RenameAction,
            store);

        status.Should().Be(StatusCodes.Status409Conflict, body);
        store.Written.Should().ContainSingle();
    }

    [UnitTheory]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [InlineData("<wfs:Insert><gone:cities xmlns:gone=\"http://honua.io/wfs/gone\"><gone:name>x</gone:name></gone:cities></wfs:Insert>")]
    [InlineData("<wfs:Insert><d:cities xmlns:d=\"gone\"><d:name>x</d:name></d:cities></wfs:Insert>")]
    [InlineData("<wfs:Update typeName=\"gone:cities\" xmlns:gone=\"http://honua.io/wfs/gone\"><wfs:Property><wfs:ValueReference>name</wfs:ValueReference>" +
        "<wfs:Value>x</wfs:Value></wfs:Property><fes:Filter><fes:ResourceId rid=\"cities.cities.1\"/></fes:Filter></wfs:Update>")]
    [InlineData("<wfs:Delete typeName=\"gone:cities\"><fes:Filter><fes:ResourceId rid=\"cities.cities.1\"/></fes:Filter></wfs:Delete>")]
    public async Task HandleTransactionAsync_TypeOfAnUnpublishedService_IsRefusedWithoutFallingBackToTheLayerName(string action)
    {
        var store = new RacingStore(losingWrites: 0);

        var (status, body) = await ExecuteAsync(action, store);

        status.Should().Be(StatusCodes.Status400BadRequest, body);
        body.Should().Contain("Unknown feature type");
        store.Written.Should().BeEmpty();
    }

    [UnitTheory]
    [Endpoint("POST /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "Transaction")]
    [InlineData("<wfs:Insert><c:cities xmlns:c=\"http://honua.io/wfs/cities\"><c:name>x</c:name></c:cities></wfs:Insert>")]
    [InlineData("<wfs:Insert><cities><name>x</name></cities></wfs:Insert>")]
    [InlineData("<wfs:Update typeName=\"c:cities\" xmlns:c=\"http://honua.io/wfs/cities\"><wfs:Property><wfs:ValueReference>name</wfs:ValueReference>" +
        "<wfs:Value>x</wfs:Value></wfs:Property><fes:Filter><fes:ResourceId rid=\"cities.cities.1\"/></fes:Filter></wfs:Update>")]
    public async Task HandleTransactionAsync_ClientPrefixBoundToThePublishedNamespace_ResolvesTheType(string action)
    {
        var store = new RacingStore(losingWrites: 0);

        var (status, body) = await ExecuteAsync(action, store);

        status.Should().Be(StatusCodes.Status200OK, body);
        store.Written.Should().ContainSingle();
    }

    private static async Task<(int Status, string Body)> ExecuteAsync(string action, RacingStore store)
    {
        var provider = CreateProvider();
        var handler = Wfs20WriteTestHandler.Create(provider, store.Writer, store.Reader);
        var context = CreateContext(provider, action);

        var result = await handler.HandleTransactionAsync(context, CancellationToken.None);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body);
        return (context.Response.StatusCode, await reader.ReadToEndAsync());
    }

    private static DefaultHttpContext CreateContext(IMetadataV2GraphProvider provider, string action)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }));
        services.AddSingleton(provider);
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "editor")],
            "Test"));
        context.Request.Method = HttpMethods.Post;
        context.Request.Path = "/wfs";
        context.Request.ContentType = "application/xml";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
            "<wfs:Transaction service=\"WFS\" version=\"2.0.0\" " +
            "xmlns:wfs=\"http://www.opengis.net/wfs/2.0\" " +
            "xmlns:fes=\"http://www.opengis.net/fes/2.0\" " +
            "xmlns:cities=\"http://honua.io/wfs/cities\">" + action + "</wfs:Transaction>"));
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static TestMetadataV2GraphProvider CreateProvider()
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-layer-1", "cities", MetadataV2ObjectType.FeatureDataset, fields: Fields())
            .AddStorageBinding("binding-layer-1", "res-layer-1", "test.layers.1", storageLayerId: 1)
            .AddService("svc-cities", "cities", protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddPublication(
                "svc-cities-layer-1",
                "svc-cities",
                "res-layer-1",
                layerIndex: 1,
                storageBindingId: "binding-layer-1",
                publicationType: MetadataV2LayerType.OgcCollection)
            .BuildProvider();

    private static MetadataV2Field[] Fields()
        =>
        [
            new MetadataV2Field
            {
                Name = "objectid",
                Type = MetadataV2FieldType.Integer,
                Nullable = false,
                SemanticRoles = ["id.primary"]
            },
            new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
            new MetadataV2Field { Name = "code", Type = MetadataV2FieldType.String, Nullable = true, Editable = true }
        ];

    // Another writer commits between this request's read and its write, the given number of times.
    private sealed class RacingStore
    {
        public static readonly Feature StoredRow = Row("before");

        public static readonly Feature ChangedRow = Row("changed elsewhere");

        private readonly int _losingWrites;

        public RacingStore(int losingWrites)
        {
            _losingWrites = losingWrites;
            Reader = Substitute.For<IFeatureReader>();
            Reader.QueryObjectIdsAsync(default, default, default).ReturnsForAnyArgs(ImmutableArray.Create(1L));
            Reader.QueryAsync(default, default, default).ReturnsForAnyArgs(_ =>
                QueryResult<Feature>.Create(1, [Written.Count == 0 ? StoredRow : ChangedRow]));
            Writer = Substitute.For<IFeatureWriter>();
            Writer.ApplyEditsAsync(default, default!, default).ReturnsForAnyArgs(call =>
            {
                var batch = call.ArgAt<FeatureEditBatch>(1);
                Written.Add(batch);
                WrittenUnder.Add(LayerDefinitionFilterScope.Current?.Metadata.Id);
                return Task.FromResult(Written.Count <= _losingWrites ? Lost(batch) : Won(batch));
            });
        }

        public IFeatureReader Reader { get; }

        public IFeatureWriter Writer { get; }

        public List<FeatureEditBatch> Written { get; } = [];

        public List<string?> WrittenUnder { get; } = [];

        private static Feature Row(string code)
            => Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "before").Add("code", code));

        private static FeatureEditResult Lost(FeatureEditBatch batch)
            => FeatureEditResult.Rollback(
                createResults: [.. batch.Operations.Where(static op => op.Kind == FeatureEditOperationKind.Create)
                    .Select(static _ => EditOperationResult.Success(101))],
                updateResults: [.. batch.Operations.Where(static op => op.Kind == FeatureEditOperationKind.Update)
                    .Select(static op => EditOperationResult.PreconditionFailed(op.Feature!.Value.Id))]);

        private static FeatureEditResult Won(FeatureEditBatch batch)
        {
            var creates = batch.Operations.Count(static op => op.Kind == FeatureEditOperationKind.Create);
            var updates = batch.Operations.Where(static op => op.Kind == FeatureEditOperationKind.Update)
                .Select(static op => EditOperationResult.Success(op.Feature!.Value.Id))
                .ToImmutableArray();
            return FeatureEditResult.Success(
                creates,
                updates.Length,
                0,
                createdIds: [.. Enumerable.Range(101, creates).Select(static id => (long)id)],
                createResults: [.. Enumerable.Range(101, creates).Select(static id => EditOperationResult.Success(id))],
                updateResults: updates);
        }
    }
}
