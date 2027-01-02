// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Classic.Wfs20;
using Honua.Protocols.Ogc.Classic.Wfs20.Services;
using Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Protocols.OgcClassic.UnitTests.Wfs20;

[Protocol(TestProtocols.Wfs20)]
[Operation(Operations.Security)]
public sealed partial class Wfs20TransactionFieldMaskTests
{
    private const string ServiceName = "cities";
    private const string LayerName = "cities";

    private const string ValidInsertAction =
        "<wfs:Insert><cities:cities><cities:name>ok</cities:name></cities:cities></wfs:Insert>";

    private const string ValidUpdateAction =
        "<wfs:Update typeName=\"cities:cities\"><wfs:Property><wfs:ValueReference>name</wfs:ValueReference><wfs:Value>ok</wfs:Value></wfs:Property><fes:Filter><fes:ResourceId rid=\"cities.cities.1\"/></fes:Filter></wfs:Update>";

    private const string ValidDeleteAction =
        "<wfs:Delete typeName=\"cities:cities\"><fes:Filter><fes:ResourceId rid=\"cities.cities.1\"/></fes:Filter></wfs:Delete>";

    [UnitTheory]
    [InlineData("<wfs:Insert><cities:cities><cities:name>ok</cities:name><cities:secret>forged</cities:secret></cities:cities></wfs:Insert>")]
    [InlineData("<wfs:Update typeName=\"cities:cities\"><wfs:Property><wfs:ValueReference>secret</wfs:ValueReference><wfs:Value>forged</wfs:Value></wfs:Property><fes:Filter><fes:ResourceId rid=\"cities.cities.1\"/></fes:Filter></wfs:Update>")]
    [InlineData("<wfs:Replace><cities:cities><cities:name>ok</cities:name><cities:secret>forged</cities:secret></cities:cities><fes:Filter><fes:ResourceId rid=\"cities.cities.1\"/></fes:Filter></wfs:Replace>")]
    public async Task HandleTransactionAsync_WriteSupplyingMaskedField_IsRejectedWithoutWriting(string action)
    {
        var (status, writer, _) = await ExecuteAsync(new TransactionScenario
        {
            Provider = CreateProvider(),
            Masks = CreateMaskSource("res-cities", "secret"),
            Action = action
        });

        status.Should().Be(StatusCodes.Status400BadRequest);
        writer.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("<wfs:Insert><cities:cities><cities:name>ok</cities:name><cities:internal_note>forged</cities:internal_note></cities:cities></wfs:Insert>")]
    [InlineData("<wfs:Update typeName=\"cities:cities\"><wfs:Property><wfs:ValueReference>internal_note</wfs:ValueReference><wfs:Value>forged</wfs:Value></wfs:Property><fes:Filter><fes:ResourceId rid=\"cities.cities.1\"/></fes:Filter></wfs:Update>")]
    [InlineData("<wfs:Replace><cities:cities><cities:name>ok</cities:name><cities:internal_note>forged</cities:internal_note></cities:cities><fes:Filter><fes:ResourceId rid=\"cities.cities.1\"/></fes:Filter></wfs:Replace>")]
    public async Task HandleTransactionAsync_WriteSupplyingHiddenSchemaField_IsRejectedWithoutWriting(string action)
    {
        var (status, writer, _) = await ExecuteAsync(new TransactionScenario
        {
            Provider = CreateProvider(),
            Action = action
        });

        status.Should().Be(StatusCodes.Status400BadRequest);
        writer.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task HandleTransactionAsync_UpdateWithGmlAliasForMaskedField_IsRejectedWithoutWriting()
    {
        const string action =
            "<wfs:Update typeName=\"cities:cities\">" +
            "<wfs:Property><wfs:ValueReference>gml:description</wfs:ValueReference><wfs:Value>forged</wfs:Value></wfs:Property>" +
            "<fes:Filter><fes:ResourceId rid=\"cities.cities.1\"/></fes:Filter>" +
            "</wfs:Update>";

        var (status, writer, _) = await ExecuteAsync(new TransactionScenario
        {
            Provider = CreateProvider(),
            Masks = CreateMaskSource("res-cities", "description"),
            Action = action
        });

        status.Should().Be(StatusCodes.Status400BadRequest);
        writer.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("<wfs:Update typeName=\"cities:cities\"><wfs:Property><wfs:ValueReference>name</wfs:ValueReference><wfs:Value>ok</wfs:Value></wfs:Property><fes:Filter><fes:PropertyIsEqualTo><fes:ValueReference>secret</fes:ValueReference><fes:Literal>probe</fes:Literal></fes:PropertyIsEqualTo></fes:Filter></wfs:Update>")]
    [InlineData("<wfs:Delete typeName=\"cities:cities\"><fes:Filter><fes:PropertyIsEqualTo><fes:ValueReference>secret</fes:ValueReference><fes:Literal>probe</fes:Literal></fes:PropertyIsEqualTo></fes:Filter></wfs:Delete>")]
    [InlineData("<wfs:Replace><cities:cities><cities:name>ok</cities:name></cities:cities><fes:Filter><fes:PropertyIsEqualTo><fes:ValueReference>secret</fes:ValueReference><fes:Literal>probe</fes:Literal></fes:PropertyIsEqualTo></fes:Filter></wfs:Replace>")]
    public async Task HandleTransactionAsync_FilterReferencingMaskedField_IsRejectedBeforeQueryingStore(string action)
    {
        var (status, writer, reader) = await ExecuteAsync(new TransactionScenario
        {
            Provider = CreateProvider(),
            Masks = CreateMaskSource("res-cities", "secret"),
            Action = action
        });

        status.Should().Be(StatusCodes.Status400BadRequest);
        writer.ReceivedCalls().Should().BeEmpty();
        await reader.DidNotReceiveWithAnyArgs().QueryObjectIdsAsync(default, default, default);
    }

    [UnitTest]
    public async Task HandleTransactionAsync_RefusedLayerByFieldMask_Returns403WithoutWriting()
    {
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Is<MetadataV2Object>(r => r.Metadata.Id == "res-cities"), Arg.Any<CancellationToken>())
            .Returns<Task<ImmutableArray<string>>>(_ => throw new ResourceAccessDeniedException());

        var (status, writer, _) = await ExecuteAsync(new TransactionScenario
        {
            Provider = CreateProvider(),
            Masks = masks,
            Action = ValidInsertAction
        });

        status.Should().Be(StatusCodes.Status403Forbidden);
        writer.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task HandleTransactionAsync_UnaddressedRefusedLayerInCatalog_AllowsEditingPermittedLayer()
    {
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Is<MetadataV2Object>(r => r.Metadata.Id == "res-refused"), Arg.Any<CancellationToken>())
            .Returns<Task<ImmutableArray<string>>>(_ => throw new ResourceAccessDeniedException());
        masks.ResolveAsync(Arg.Is<MetadataV2Object>(r => r.Metadata.Id == "res-cities"), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("secret"));

        var (status, writer, _) = await ExecuteAsync(new TransactionScenario
        {
            Provider = CreateProviderWithSecondRefusedLayer(),
            Masks = masks,
            Action = ValidInsertAction
        });

        status.Should().Be(StatusCodes.Status200OK);
        await writer.ReceivedWithAnyArgs(1).ApplyEditsAsync(default, default!, default);
    }

    [UnitTheory]
    [InlineData(ValidInsertAction)]
    [InlineData(ValidDeleteAction)]
    public async Task HandleTransactionAsync_UpdateOnlyAccessPolicyWithEditorRole_RejectsInsertAndDelete(string action)
    {
        var (status, writer, _) = await ExecuteAsync(new TransactionScenario
        {
            Provider = CreateProvider(),
            Action = action,
            GrantedOperations = ["query", "update"],
            Roles = ["editor", "update-only"]
        });

        status.Should().Be(StatusCodes.Status403Forbidden);
        writer.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task HandleTransactionAsync_InsertOnlyGrant_AllowsInsertAndRejectsDelete()
    {
        var (insertStatus, insertWriter, _) = await ExecuteAsync(new TransactionScenario
        { Provider = CreateProvider(), Action = ValidInsertAction, GrantedOperations = ["query", "insert"], Roles = ["insert-only"] });
        insertStatus.Should().Be(StatusCodes.Status200OK);
        await insertWriter.ReceivedWithAnyArgs(1).ApplyEditsAsync(default, default!, default);

        var (deleteStatus, deleteWriter, _) = await ExecuteAsync(new TransactionScenario
        { Provider = CreateProvider(), Action = ValidDeleteAction, GrantedOperations = ["query", "insert"], Roles = ["insert-only"] });
        deleteStatus.Should().Be(StatusCodes.Status403Forbidden);
        deleteWriter.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task HandleTransactionAsync_DeleteOnlyGrant_AllowsDeleteAndRejectsUpdate()
    {
        var (deleteStatus, deleteWriter, _) = await ExecuteAsync(new TransactionScenario
        { Provider = CreateProvider(), Action = ValidDeleteAction, GrantedOperations = ["query", "delete"], Roles = ["delete-only"] });
        deleteStatus.Should().Be(StatusCodes.Status200OK);
        await deleteWriter.ReceivedWithAnyArgs(1).ApplyEditsAsync(default, default!, default);

        var (updateStatus, updateWriter, _) = await ExecuteAsync(new TransactionScenario
        { Provider = CreateProvider(), Action = ValidUpdateAction, GrantedOperations = ["query", "delete"], Roles = ["delete-only"] });
        updateStatus.Should().Be(StatusCodes.Status403Forbidden);
        updateWriter.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task ProtocolEditGate_PrepareAsync_StripsSuppliedMaskedFieldsFromCreatesAndUpdates()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions()))
            .AddSingleton(CreateMaskSource("res-cities", "secret"))
            .BuildServiceProvider();
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-cities", Name = LayerName },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = Fields()
        };
        var stored = Feature.Create(
            1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "before").Add("secret", "stored-secret"));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [stored]));
        var batch = FeatureEditBatch.Create(operations:
        [
            FeatureEditOperation.Create(Feature.Create(0, null, ImmutableDictionary<string, object?>.Empty.Add("name", "created").Add("secret", "forged-create"))),
            FeatureEditOperation.Update(Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "updated").Add("secret", "forged-update")))
        ]);

        var prepared = await ProtocolEditGate.PrepareAsync(
            new ProtocolEditGate.Target(new DefaultHttpContext { RequestServices = services }, resource) { LayerId = 1, Reader = reader },
            batch,
            CancellationToken.None);

        prepared.Ended.Should().BeNull();
        prepared.Batch.Operations[0].Feature!.Value.Attributes.Should().ContainKey("name").And.NotContainKey("secret");
        prepared.Batch.Operations[1].Feature!.Value.Attributes.Should().ContainKey("name").And.NotContainKey("secret");
        prepared.Batch.Operations[1].Feature!.Value.PreservedAttributeNames.Should().Contain("secret");
    }

    private sealed record TransactionScenario
    {
        public required IMetadataV2GraphProvider Provider { get; init; }
        public required string Action { get; init; }
        public IFieldMaskSource? Masks { get; init; }
        public string[]? GrantedOperations { get; init; }
        public string[] Roles { get; init; } = ["editor"];
    }

    private static IFieldMaskSource CreateMaskSource(string resourceId, params string[] fields)
    {
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(Arg.Is<MetadataV2Object>(r => r.Metadata.Id == resourceId), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create(fields));
        return masks;
    }

    private static async Task<(int Status, IFeatureWriter Writer, IFeatureReader Reader)> ExecuteAsync(TransactionScenario scenario)
    {
        var reader = CreateReader();
        var writer = CreateWriter();
        var translator = new FilterExpressionTranslator(Substitute.For<ISqlFilterTranslator>());
        var queryServices = new Wfs20QueryServices(
            reader, scenario.Provider, new FilterExpressionService(translator),
            new Wfs20QueryParameterAdapter(NullLogger<Wfs20QueryParameterAdapter>.Instance),
            new QueryProcessor(translator, reader, NullLogger<QueryProcessor>.Instance, scenario.Provider),
            Options.Create(new Wfs20Options()), Substitute.For<IConfiguration>());
        var handler = Wfs20HandlerTestFactory.Create(queryServices, writer);
        var context = BuildContext(scenario);
        var result = await handler.HandleTransactionAsync(context, CancellationToken.None);
        await result.ExecuteAsync(context);
        return (context.Response.StatusCode, writer, reader);
    }

    private static IFeatureReader CreateReader()
    {
        var existing = Feature.Create(
            1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "existing").Add("secret", "keep").Add("description", "desc"));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryObjectIdsAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create(1L));
        reader.QueryAsync(Arg.Any<int>(), Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [existing]));
        return reader;
    }

    private static IFeatureWriter CreateWriter()
    {
        var writer = Substitute.For<IFeatureWriter>();
        writer.ApplyEditsAsync(default, default!, default).ReturnsForAnyArgs(FeatureEditResult.Success(
            createdCount: 1, updatedCount: 1, deletedCount: 1, createdIds: ImmutableArray.Create(101L),
            createResults: ImmutableArray.Create(EditOperationResult.Success(101)),
            updateResults: ImmutableArray.Create(EditOperationResult.Success(1)),
            deleteResults: ImmutableArray.Create(EditOperationResult.Success(1))));
        return writer;
    }

    private static DefaultHttpContext BuildContext(TransactionScenario scenario)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }));
        services.AddSingleton(scenario.Provider);
        ConfigureAccessPolicy(services, scenario.GrantedOperations);
        if (scenario.Masks is not null)
        {
            services.AddSingleton(scenario.Masks);
        }

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            scenario.Roles.Select(role => new Claim(ClaimTypes.Role, role)).Prepend(new Claim(ClaimTypes.NameIdentifier, "alice")), "Test"));
        context.Request.Method = HttpMethods.Post;
        context.Request.ContentType = "application/xml";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
            "<wfs:Transaction service=\"WFS\" version=\"2.0.0\" xmlns:wfs=\"http://www.opengis.net/wfs/2.0\" " +
            "xmlns:fes=\"http://www.opengis.net/fes/2.0\" xmlns:gml=\"http://www.opengis.net/gml/3.2\" " +
            "xmlns:cities=\"http://honua.io/wfs/cities\">" + scenario.Action + "</wfs:Transaction>"));
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static void ConfigureAccessPolicy(IServiceCollection services, string[]? grantedOperations)
    {
        if (grantedOperations is not { } grants)
        {
            services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
            return;
        }

        var roleStore = Substitute.For<IRoleStore>();
        roleStore.GetEffectivePermissionsAsync(Arg.Any<string>(), Arg.Any<IReadOnlyList<string>>(), Arg.Any<CancellationToken>())
            .Returns(call => Task.FromResult(new EffectivePermissions
            {
                UserId = call.ArgAt<string>(0),
                Roles = call.ArgAt<IReadOnlyList<string>>(1),
                Permissions = grants.Select(op => new PermissionGrant { Service = ServiceName, Layer = LayerName, Operation = op }).ToArray()
            }));
        var evaluator = Substitute.For<IAccessPolicyEvaluator>();
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(call => DenyFallback(call.ArgAt<ClaimsPrincipal>(0)));
        evaluator.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<string>(), Arg.Any<string>())
            .Returns(call => Task.FromResult(DenyFallback(call.ArgAt<ClaimsPrincipal>(0))));
        evaluator.Evaluate(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(call => DenyFallback(call.ArgAt<ClaimsPrincipal>(0)));
        evaluator.EvaluateAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<AccessPolicy?>(), Arg.Any<AccessPolicy?>(), Arg.Any<object?>())
            .Returns(call => Task.FromResult(DenyFallback(call.ArgAt<ClaimsPrincipal>(0))));
        services.AddSingleton(roleStore);
        services.AddSingleton<IPermissionResolver, PermissionResolver>();
        services.AddSingleton(evaluator);
    }

    private static AccessDecision DenyFallback(ClaimsPrincipal principal)
        => principal.Identity?.IsAuthenticated == true
            ? AccessDecision.Forbidden("Explicit per-operation grant required.")
            : AccessDecision.RequiresAuth("Authentication is required.");

    private static TestMetadataV2GraphBuilder BaseCitiesBuilder()
        => new TestMetadataV2GraphBuilder()
            .AddResource("res-cities", LayerName, MetadataV2ObjectType.FeatureDataset, fields: Fields())
            .AddStorageBinding("binding-cities", "res-cities", "test.layers.1", storageLayerId: 1)
            .AddService("svc-cities", ServiceName, protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddPublication("pub-cities", "svc-cities", "res-cities", layerIndex: 1, storageBindingId: "binding-cities",
                isPrimary: true, publicationType: MetadataV2LayerType.OgcCollection);

    private static TestMetadataV2GraphProvider CreateProvider() => BaseCitiesBuilder().BuildProvider();

    private static TestMetadataV2GraphProvider CreateProviderWithSecondRefusedLayer()
        => BaseCitiesBuilder()
            .AddResource("res-refused", "refused", MetadataV2ObjectType.FeatureDataset, fields: Fields())
            .AddStorageBinding("binding-refused", "res-refused", "test.layers.2", storageLayerId: 2)
            .AddPublication("pub-refused", "svc-cities", "res-refused", layerIndex: 2, storageBindingId: "binding-refused",
                isPrimary: true, publicationType: MetadataV2LayerType.OgcCollection)
            .BuildProvider();

    private static MetadataV2Field[] Fields() =>
    [
        new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
        new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
        new MetadataV2Field { Name = "description", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
        new MetadataV2Field { Name = "secret", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
        new MetadataV2Field { Name = "internal_note", Type = MetadataV2FieldType.String, Nullable = true, Editable = true, Hidden = true }
    ];
}
