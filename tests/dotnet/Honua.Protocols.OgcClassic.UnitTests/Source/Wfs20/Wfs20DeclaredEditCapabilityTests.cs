// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Infrastructure.Authentication;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.Ogc.Classic.Wfs20;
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
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;
using Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

namespace Honua.Protocols.OgcClassic.UnitTests.Wfs20;

[Protocol(TestProtocols.Wfs20)]
public sealed class Wfs20DeclaredEditCapabilityTests
{
    private const string PublicationId = "svc-cities-layer-1";

    private const string TypeName = "cities:cities";

    // The same layer published by the "cities-catalog" service.
    private const string CatalogTypeName = "cities-catalog:cities";

    // Sorts before PublicationId, like the published "pub-stac-..." beside "pub-svc-...".
    private const string StacPublicationId = "stac-svc-cities-layer-1";

    private static readonly Publications StacSibling = new(["Query", "Create"], StacServiceId: "svc-cities");

    // The feature publication's capabilities, and the service of a STAC publication of the same layer.
    private sealed record Publications(string[]? Capabilities, string? StacServiceId = null);

    private const string InsertAction =
        "<wfs:Insert><cities:cities><cities:name>created</cities:name></cities:cities></wfs:Insert>";

    private const string UpdateAction =
        "<wfs:Update typeName=\"cities:cities\"><wfs:Property><wfs:ValueReference>name</wfs:ValueReference>" +
        "<wfs:Value>changed</wfs:Value></wfs:Property><fes:Filter><fes:ResourceId rid=\"cities.cities.1\"/></fes:Filter></wfs:Update>";

    private const string DeleteAction =
        "<wfs:Delete typeName=\"cities:cities\"><fes:Filter><fes:ResourceId rid=\"cities.cities.1\"/></fes:Filter></wfs:Delete>";

    [UnitTheory]
    [InlineData(InsertAction)]
    [InlineData(UpdateAction)]
    [InlineData(DeleteAction)]
    public async Task HandleTransactionAsync_QueryOnlyPublication_RejectsEveryActionBeforeTheWrite(string action)
    {
        var (status, writer) = await ExecuteAsync(action, ["Query"]);

        status.Should().Be(StatusCodes.Status403Forbidden);
        writer.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task HandleTransactionAsync_CreateOnlyPublication_RejectsDeleteAndAllowsInsert()
    {
        var (deleteStatus, deleteWriter) = await ExecuteAsync(DeleteAction, ["Query", "Create"]);
        deleteStatus.Should().Be(StatusCodes.Status403Forbidden);
        deleteWriter.ReceivedCalls().Should().BeEmpty();

        var (insertStatus, insertWriter) = await ExecuteAsync(InsertAction, ["Query", "Create"]);
        insertStatus.Should().Be(StatusCodes.Status200OK);
        await insertWriter.ReceivedWithAnyArgs(1).ApplyEditsAsync(default, default!, default);
    }

    [UnitTest]
    public async Task HandleTransactionAsync_UnspecifiedCapabilities_KeepsLegacyInsertBehavior()
    {
        var (status, writer) = await ExecuteAsync(InsertAction, capabilities: null);

        status.Should().Be(StatusCodes.Status200OK);
        await writer.ReceivedWithAnyArgs(1).ApplyEditsAsync(default, default!, default);
    }

    [UnitTest]
    public async Task BuildTransactionUpdatedFeatureAsync_ChangingANonEditableField_IsRejected()
    {
        var handler = CreateHandler(CreateProvider(capabilities: null), Substitute.For<IFeatureWriter>());
        var existing = Feature.Create(
            1,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("name", "before").Add("code", "A"));

        var editable = await handler.BuildTransactionUpdatedFeatureAsync(
            existing,
            Resource(),
            Changes("name", "after"),
            CancellationToken.None);
        editable.Attributes.Should().ContainKey("name").WhoseValue.Should().Be("after");
        editable.Attributes.Should().NotContainKey("code", "an untouched read-only field is left to the writer");
        editable.PreserveOmittedMaskedAttributes.Should().BeTrue();
        editable.PreserveOmittedGeometry.Should().BeTrue();

        var readOnly = async () => await handler.BuildTransactionUpdatedFeatureAsync(
            existing,
            Resource(),
            Changes("code", "B"),
            CancellationToken.None);
        await readOnly.Should().ThrowAsync<Exception>().WithMessage("*code*not editable*");
    }

    [UnitTest]
    public async Task BuildTransactionUpdatedFeatureAsync_StoredEpochDateOnAnotherField_IsCarriedThrough()
    {
        var handler = CreateHandler(CreateProvider(capabilities: null), Substitute.For<IFeatureWriter>());
        var existing = Feature.Create(
            1,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("name", "before").Add("inspected", 1_700_000_000_000L));

        var updated = await handler.BuildTransactionUpdatedFeatureAsync(
            existing,
            Resource(),
            Changes("name", "after"),
            CancellationToken.None);

        updated.Attributes.Should().ContainKey("name").WhoseValue.Should().Be("after");
        updated.Attributes.Should().NotContainKey("inspected", "an untouched stored value is left to the writer");
        updated.PreserveOmittedMaskedAttributes.Should().BeTrue();
        updated.PreserveOmittedGeometry.Should().BeTrue();
    }

    [UnitTest]
    public async Task BuildTransactionUpdatedFeatureAsync_OneNamedProperty_LeavesRoundedNumbersToTheWriter()
    {
        var handler = CreateHandler(CreateProvider(capabilities: null), Substitute.For<IFeatureWriter>());
        var existing = Feature.Create(
            1,
            null,
            ImmutableDictionary<string, object?>.Empty
                .Add("name", "before")
                .Add("pin", 1.2345678901234568E+23)
                .Add("beyond_i64", 9.223372036854776E+18)
                .Add("ratio", 0.12345678901234568d));

        var updated = await handler.BuildTransactionUpdatedFeatureAsync(
            existing,
            Resource(),
            Changes("name", "after"),
            CancellationToken.None);

        updated.Attributes.Should().ContainKey("name").WhoseValue.Should().Be("after");
        updated.Attributes.Should().NotContainKeys("pin", "beyond_i64", "ratio");
        updated.PreserveOmittedMaskedAttributes.Should().BeTrue();
        updated.PreserveOmittedGeometry.Should().BeTrue();
    }

    [UnitTest]
    public async Task Wfs20EditParameterAdapter_Update_ForwardsPreservationFlagsAndRemovals()
    {
        var adapter = new Wfs20EditParameterAdapter(NullLogger<Wfs20EditParameterAdapter>.Instance);
        var feature = Feature.Create(
            7,
            null,
            ImmutableDictionary<string, object?>.Empty.Add("name", "after")) with
        {
            PreserveOmittedMaskedAttributes = true,
            PreserveOmittedGeometry = true,
            ExplicitAttributeRemovals = ImmutableArray.Create("obsolete")
        };

        var result = await adapter.ConvertAsync(new Wfs20EditRequest
        {
            Operations = ImmutableArray.Create(new Wfs20EditOperation(FeatureEditOperation.Update(feature), EditUpdateMode.Merge))
        });

        result.IsSuccess.Should().BeTrue();
        var editFeature = result.EditRequest!.Value.Operations!.Value[0].Feature!.Value;
        editFeature.PreserveOmittedMaskedAttributes.Should().BeTrue();
        editFeature.PreserveOmittedGeometry.Should().BeTrue();
        editFeature.ExplicitAttributeRemovals.Should().ContainSingle().Which.Should().Be("obsolete");
    }

    private enum StoredKindCase { Visible, Masked, Missing }

    [UnitTest]
    public Task BuildTransactionUpdatedFeatureAsync_OmittedVisibleSubtypeField_UsesTheStoredSubtypeDomain()
        => RunOmittedSubtypeUpdateAsync(StoredKindCase.Visible);

    [UnitTest]
    public Task BuildTransactionUpdatedFeatureAsync_OmittedMaskedSubtypeField_KeepsTheFieldsOwnDomain()
        => RunOmittedSubtypeUpdateAsync(StoredKindCase.Masked);

    [UnitTest]
    public Task BuildTransactionUpdatedFeatureAsync_OmittedMissingSubtypeField_RejectsTheUpdate()
        => RunOmittedSubtypeUpdateAsync(StoredKindCase.Missing);

    private async Task RunOmittedSubtypeUpdateAsync(StoredKindCase kindCase)
    {
        var handler = CreateHandler(CreateProvider(capabilities: null), Substitute.For<IFeatureWriter>());
        var resource = SubtypedResource();
        long? storedKind = kindCase == StoredKindCase.Missing ? null : 2L;
        var existing = Feature.Create(
            1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "before").Add("kind", storedKind));
        if (kindCase == StoredKindCase.Masked)
        {
            existing = existing with { Attributes = existing.Attributes.Remove("kind"), EditValidationAttributes = existing.Attributes };
        }

        var update = async () => await handler.BuildTransactionUpdatedFeatureAsync(
            existing, resource, Changes("name", "Y"), CancellationToken.None);

        if (kindCase != StoredKindCase.Visible)
        {
            await update.Should().ThrowAsync<Exception>().Where(refusal => refusal.Message.Contains("'name'") && !refusal.Message.Contains("Subtype"));
        }
        else
        {
            (await update()).Attributes["name"].Should().Be("Y");
        }
    }

    private static MetadataV2Object SubtypedResource()
        => Resource() with
        {
            SchemaFields =
            [
                .. Resource().SchemaFields.Select(field => field.Name == "name" ? field with { Domain = Honua.TestKit.MetadataV2FieldDomainFixtures.CodedValue("X") } : field),
                new MetadataV2Field { Name = "kind", Type = MetadataV2FieldType.Integer, Editable = true }
            ],
            Subtypes = new MetadataV2Subtypes
            {
                SubtypeField = "kind",
                Subtypes =
                [
                    new MetadataV2Subtype
                    {
                        Code = JsonElement.Parse("2"),
                        Name = "Service",
                        FieldOverrides = new Dictionary<string, MetadataV2SubtypeFieldOverride>
                        {
                            ["name"] = new() { Domain = Honua.TestKit.MetadataV2FieldDomainFixtures.CodedValue("Y") }
                        }
                    }
                ]
            }
        };

    [UnitTest]
    public async Task BuildTransactionUpdatedFeatureAsync_InvalidSubmittedValue_NamesTheField()
    {
        var handler = CreateHandler(CreateProvider(capabilities: null), Substitute.For<IFeatureWriter>());
        var existing = Feature.Create(1, null, ImmutableDictionary<string, object?>.Empty.Add("name", "before"));

        var update = async () => await handler.BuildTransactionUpdatedFeatureAsync(
            existing,
            Resource(),
            Changes("inspected", "not a date"),
            CancellationToken.None);

        await update.Should().ThrowAsync<Exception>().WithMessage("*'inspected'*");
    }

    [UnitTheory]
    [InlineData("active", "1", true)]
    [InlineData("active", "0", false)]
    [InlineData("amount", "+1.5", "1.5")]
    [InlineData("amount", ".5", "0.5")]
    [InlineData("amount", "1.", "1")]
    [InlineData("amount", "-01.50", "-1.50")]
    [InlineData("observed", "2026-01-01T10:00:00", "2026-01-01T10:00:00Z")]
    [InlineData("reading", "-1.5E3", -1500d)]
    public async Task HandleTransactionAsync_InsertXsdLexicalForm_StoresTheValue(string field, string value, object expected)
    {
        var (status, writer) = await ExecuteAsync(
            $"<wfs:Insert><cities:cities><cities:{field}>{value}</cities:{field}></cities:cities></wfs:Insert>",
            ["Query", "Create"]);

        status.Should().Be(StatusCodes.Status200OK);
        var batch = (FeatureEditBatch)writer.ReceivedCalls().Should().ContainSingle().Which.GetArguments()[1]!;
        batch.Operations[0].Feature!.Value.Attributes[field].Should().Be(expected);
    }

    [UnitTheory]
    [InlineData("INF")]
    [InlineData("-INF")]
    [InlineData("NaN")]
    public async Task HandleTransactionAsync_InsertNonFiniteDouble_IsRejectedBeforeWriting(string value)
    {
        var (status, writer) = await ExecuteAsync(
            $"<wfs:Insert><cities:cities><cities:reading>{value}</cities:reading></cities:cities></wfs:Insert>",
            ["Query", "Create"]);

        status.Should().Be(StatusCodes.Status400BadRequest);
        writer.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("code")]
    [InlineData("globalid")]
    public async Task HandleTransactionAsync_ReplaceChangingProtectedField_IsRejectedBeforeWriting(string field)
    {
        var (status, writer) = await ExecuteAsync(
            ReplaceAction($"<cities:name>after</cities:name><cities:{field}>B</cities:{field}>"),
            ["Query", "Update"]);

        status.Should().Be(StatusCodes.Status400BadRequest);
        writer.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task HandleTransactionAsync_ResourceIdForAnotherFeatureType_ReturnsBadRequestBeforeWriting()
    {
        // A rid ("cities.1") qualified with a type name that is not advertised.
        var (status, writer) = await ExecuteAsync(
            "<wfs:Replace><cities:cities><cities:name>after</cities:name></cities:cities>" +
            "<fes:Filter><fes:ResourceId rid=\"cities.1\"/></fes:Filter></wfs:Replace>",
            ["Query", "Update"]);

        status.Should().Be(StatusCodes.Status400BadRequest);
        writer.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task HandleTransactionAsync_ReplaceOmittingNonEditableField_PreservesStoredValue()
    {
        var (status, writer) = await ExecuteAsync(
            ReplaceAction("<cities:name>after</cities:name>"), ["Query", "Update"]);

        status.Should().Be(StatusCodes.Status200OK);
        var call = writer.ReceivedCalls().Should().ContainSingle().Which;
        var batch = (FeatureEditBatch)call.GetArguments()[1]!;
        var replacement = batch.Operations[0].Feature!.Value;
        replacement.PreserveOmittedMaskedAttributes.Should().BeFalse();
        replacement.PreservedAttributeNames.Should().Contain(["code", "globalid"]);
        replacement.PreservedAttributeNames.Should().NotContain("description");
    }

    [UnitTest]
    public async Task HandleTransactionAsync_InsertInitializingNonEditableField_KeepsCreateBehavior()
    {
        var (status, writer) = await ExecuteAsync(
            "<wfs:Insert><cities:cities><cities:name>created</cities:name><cities:code>A</cities:code></cities:cities></wfs:Insert>",
            ["Query", "Create"]);

        status.Should().Be(StatusCodes.Status200OK);
        await writer.ReceivedWithAnyArgs(1).ApplyEditsAsync(default, default!, default);
    }

    // Publishing writes a STAC collection publication beside the feature publication, and its id
    // sorts first. The layer's one type name must answer with the feature publication and its edits.
    [UnitTest]
    public async Task HandleGetCapabilitiesAsync_LayerWithStacSibling_AdvertisesTheFeaturePublication()
    {
        var provider = CreateProvider(StacSibling);
        var handler = CreateHandler(provider, Substitute.For<IFeatureWriter>());

        var capabilities = await handler.HandleGetCapabilitiesAsync(
            CreateContext(provider, InsertAction), null, null, "http://localhost");

        capabilities.FeatureTypeList!.FeatureTypes.Select(static type => type.Name)
            .Should().Equal(TypeName);
    }

    [UnitTest]
    public async Task HandleTransactionAsync_LayerWithStacSibling_UsesTheFeaturePublicationCapabilities()
    {
        var (insertStatus, insertWriter) = await ExecuteAsync(InsertAction, StacSibling);
        insertStatus.Should().Be(StatusCodes.Status200OK);
        await insertWriter.ReceivedWithAnyArgs(1).ApplyEditsAsync(default, default!, default);

        var (deleteStatus, deleteWriter) = await ExecuteAsync(DeleteAction, StacSibling);
        deleteStatus.Should().Be(StatusCodes.Status403Forbidden);
        deleteWriter.ReceivedCalls().Should().BeEmpty();
    }

    [UnitTest]
    public async Task HandleTransactionAsync_StacPublicationOfAnotherService_KeepsItsOwnCapabilities()
    {
        var insert = InsertAction.Replace(TypeName, CatalogTypeName, StringComparison.Ordinal);
        var (status, writer) = await ExecuteAsync(
            insert, new Publications(["Query", "Create"], StacServiceId: "svc-cities-catalog"));

        status.Should().Be(StatusCodes.Status403Forbidden);
        writer.ReceivedCalls().Should().BeEmpty();
    }

    private static string ReplaceAction(string properties)
        => "<wfs:Replace><cities:cities>" + properties +
           "</cities:cities><fes:Filter><fes:ResourceId rid=\"cities.cities.1\"/></fes:Filter></wfs:Replace>";

    private static Wfs20Handler.TransactionFeatureChanges Changes(string field, string value)
        => new(
            GeometrySpecified: false,
            Geometry: null,
            ImmutableDictionary<string, object?>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase).Add(field, value));

    private static Task<(int Status, IFeatureWriter Writer)> ExecuteAsync(string action, string[]? capabilities)
        => ExecuteAsync(action, new Publications(capabilities));

    private static async Task<(int Status, IFeatureWriter Writer)> ExecuteAsync(string action, Publications publications)
    {
        var provider = CreateProvider(publications);
        var writer = Substitute.For<IFeatureWriter>();
        writer.ApplyEditsAsync(default, default!, default)
            .ReturnsForAnyArgs(FeatureEditResult.Success(
                createdCount: 1,
                updatedCount: 0,
                deletedCount: 0,
                createdIds: ImmutableArray.Create(101L),
                createResults: ImmutableArray.Create(EditOperationResult.Success(101))));
        var handler = CreateHandler(provider, writer);
        var context = CreateContext(provider, action);

        var result = await handler.HandleTransactionAsync(context, CancellationToken.None);
        await result.ExecuteAsync(context);
        return (context.Response.StatusCode, writer);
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
        context.Request.ContentType = "application/xml";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(
            "<wfs:Transaction service=\"WFS\" version=\"2.0.0\" " +
            "xmlns:wfs=\"http://www.opengis.net/wfs/2.0\" " +
            "xmlns:fes=\"http://www.opengis.net/fes/2.0\" " +
            "xmlns:cities=\"http://honua.io/wfs/cities\" " +
            "xmlns:cities-catalog=\"http://honua.io/wfs/cities-catalog\">" + action + "</wfs:Transaction>"));
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static MetadataV2Object Resource()
        => new()
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-layer-1", Name = "cities" },
            Type = MetadataV2ObjectType.FeatureDataset,
            SchemaFields = Fields(),
            Editing = new MetadataV2ObjectEditing { GlobalIdField = "globalid" }
        };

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
            new MetadataV2Field { Name = "code", Type = MetadataV2FieldType.String, Nullable = true, Editable = false },
            new MetadataV2Field { Name = "globalid", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
            new MetadataV2Field { Name = "description", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
            new MetadataV2Field { Name = "inspected", Type = MetadataV2FieldType.DateTime, Nullable = true, Editable = true },
            new MetadataV2Field { Name = "observed", Type = MetadataV2FieldType.TimestampOffset, Nullable = true, Editable = true },
            new MetadataV2Field { Name = "active", Type = MetadataV2FieldType.Boolean, Nullable = true, Editable = true },
            new MetadataV2Field { Name = "amount", Type = MetadataV2FieldType.Decimal, Nullable = true, Editable = true },
            new MetadataV2Field { Name = "reading", Type = MetadataV2FieldType.Double, Nullable = true, Editable = true }
        ];

    private static TestMetadataV2GraphProvider CreateProvider(string[]? capabilities)
        => CreateProvider(new Publications(capabilities));

    private static TestMetadataV2GraphProvider CreateProvider(Publications publications)
    {
        var capabilities = publications.Capabilities;
        var builder = new TestMetadataV2GraphBuilder()
            .AddResource("res-layer-1", "cities", MetadataV2ObjectType.FeatureDataset, fields: Fields())
            .AddStorageBinding("binding-layer-1", "res-layer-1", "test.layers.1", storageLayerId: 1)
            .AddService("svc-cities", "cities", protocols: [MetadataV2ServiceProtocols.Wfs20])
            .AddPublication(
                PublicationId,
                "svc-cities",
                "res-layer-1",
                layerIndex: 1,
                storageBindingId: "binding-layer-1",
                publicationType: MetadataV2LayerType.OgcCollection);
        if (capabilities is not null)
        {
            builder = builder.WithPublicationCapabilities(PublicationId, capabilities);
        }

        if (publications.StacServiceId is { } stacServiceId)
        {
            builder = AddStacPublication(builder, stacServiceId);
        }

        var graph = builder.Build();
        return new TestMetadataV2GraphProvider(graph with
        {
            Resources = graph.Resources.Select(resource => resource with
            {
                Editing = new MetadataV2ObjectEditing { GlobalIdField = "globalid" }
            }).ToArray()
        });
    }

    private static TestMetadataV2GraphBuilder AddStacPublication(TestMetadataV2GraphBuilder builder, string serviceId)
    {
        if (serviceId != "svc-cities")
        {
            builder = builder.AddService(serviceId, "cities-catalog", protocols: [MetadataV2ServiceProtocols.Wfs20]);
        }

        return builder
            .AddPublication(
                StacPublicationId,
                serviceId,
                "res-layer-1",
                layerIndex: 1,
                storageBindingId: "binding-layer-1",
                publicationType: MetadataV2LayerType.StacCollection)
            .WithPublicationCapabilities(StacPublicationId, "Query", "Extract");
    }

    private static IFeatureReader CreateReader()
    {
        var reader = Substitute.For<IFeatureReader>();
        var feature = Feature.Create(1, null,
            ImmutableDictionary<string, object?>.Empty.Add("name", "before").Add("code", "A").Add("globalid", "G"));
        reader.QueryObjectIdsAsync(default, default, default).ReturnsForAnyArgs(ImmutableArray.Create(1L));
        reader.QueryAsync(default, default, default).ReturnsForAnyArgs(
            QueryResult<Feature>.Create(1, [feature]));
        return reader;
    }

    private static Wfs20Handler CreateHandler(IMetadataV2GraphProvider provider, IFeatureWriter writer)
        => Wfs20WriteTestHandler.Create(provider, writer, CreateReader());
}
