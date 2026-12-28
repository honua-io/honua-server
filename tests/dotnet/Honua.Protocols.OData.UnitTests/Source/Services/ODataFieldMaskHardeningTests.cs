// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Exceptions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Validation;
using Honua.Core.Queries.Filters;
using Honua.Core.Queries.Filters.Cql2;
using Honua.Core.Queries.Filters.OData;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Honua.Tests.OwnerEdit;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using static Honua.Protocols.OData.Tests.Services.ODataCrudServiceFixture;

namespace Honua.Protocols.OData.UnitTests.Services;

public sealed class ODataFieldMaskHardeningTests
{
    [UnitTest]
    public async Task ProtocolEditGate_UpdateWithSpoofedMaskedField_UsesStoredValueForAttributeRules()
    {
        var resource = StatusConstraintResource();
        var stored = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty
            .Add("name", "visible")
            .Add("status", "closed"));
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryAsync(7, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [stored]));

        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(resource, Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("status"));
        var services = new ServiceCollection().AddSingleton(masks).BuildServiceProvider();
        await using var _ = services;
        var httpContext = new DefaultHttpContext { RequestServices = services };

        var spoofedUpdate = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty
            .Add("name", "renamed")
            .Add("status", "open"));

        var gate = await ODataFeatureEditGate.PrepareAsync(
            new ODataFeatureEditGate.Target(7, resource, reader) { HttpContext = httpContext },
            new FeatureEditBatch { Updates = [spoofedUpdate] },
            CancellationToken.None);

        gate.IsAllowed.Should().BeFalse();
        gate.ErrorMessage.Should().Contain("Status must be open");
        gate.Batch.Updates[0].Attributes.Should().NotContainKey("status");
    }

    [UnitTest]
    public async Task ProtocolEditGate_CreateWithMaskedField_StripsMaskedAttribute()
    {
        var resource = StatusConstraintResource() with { AttributeRules = [] };
        var reader = Substitute.For<IFeatureReader>();
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(resource, Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("status"));
        var services = new ServiceCollection().AddSingleton(masks).BuildServiceProvider();
        await using var _ = services;
        var httpContext = new DefaultHttpContext { RequestServices = services };

        var create = Feature.Create(0, null, ImmutableDictionary<string, object?>.Empty
            .Add("name", "created")
            .Add("status", "spoofed"));

        var gate = await ODataFeatureEditGate.PrepareAsync(
            new ODataFeatureEditGate.Target(7, resource, reader) { HttpContext = httpContext },
            new FeatureEditBatch { Creates = [create] },
            CancellationToken.None);

        gate.IsAllowed.Should().BeTrue(gate.ErrorMessage);
        gate.Batch.Creates[0].Attributes.Should().NotContainKey("status");
        gate.Batch.Creates[0].Attributes["name"].Should().Be("created");
    }

    [UnitTest]
    public async Task CreateFeatureAsync_RejectsMaskedAttributeAndEnforcesReadbackModeAndMaskedFiltering()
    {
        var (resource, callerSchema, service) = CreateMaskedReadbackFixture();

        var rejected = await service.CreateFeatureAsync(
            new ODataCreateRequest(LayerId, Payload(new Dictionary<string, object?> { ["name"] = "north", ["secret"] = "leak" }),
                "https://example.test", LayerId, resource, CreateReadbackReader())
            { CallerSchema = callerSchema }, CancellationToken.None);
        rejected.IsSuccess.Should().BeFalse();
        rejected.StatusCode.Should().Be(400);

        var ackOnly = await service.CreateFeatureAsync(
            new ODataCreateRequest(LayerId, Payload(new Dictionary<string, object?> { ["name"] = "north" }),
                "https://example.test", LayerId, resource, CreateReadbackReader())
            { CallerSchema = callerSchema, ReadbackMode = ODataReadbackMode.AcknowledgementOnly }, CancellationToken.None);
        ackOnly.IsSuccess.Should().BeTrue(ackOnly.ErrorMessage);
        ackOnly.ETag.Should().BeNull();
        ackOnly.Data.Should().NotContainKey("name").And.NotContainKey("secret");
        ackOnly.Data!["ObjectId"].Should().Be(9L);
        ackOnly.MutationFeature.Should().NotBeNull();

        var full = await service.CreateFeatureAsync(
            new ODataCreateRequest(LayerId, Payload(new Dictionary<string, object?> { ["name"] = "north" }),
                "https://example.test", LayerId, resource, CreateReadbackReader())
            { CallerSchema = callerSchema, ReadbackMode = ODataReadbackMode.Full }, CancellationToken.None);
        full.IsSuccess.Should().BeTrue(full.ErrorMessage);
        full.Data.Should().ContainKey("name").And.NotContainKey("secret");
    }

    [UnitTest]
    public async Task UpdateFeatureAsync_PatchEchoingReadOnlyMaskedField_Returns400WithoutEqualityOracle()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Editable = true, Nullable = true },
                new MetadataV2Field { Name = "secret_code", Type = MetadataV2FieldType.String, Editable = false, Nullable = true },
            ]
        };
        var callerSchema = resource.WithSchemaFieldsHidden(["secret_code"]);
        var reader = ReaderWithStoredRow(new Dictionary<string, object?> { ["name"] = "north", ["secret_code"] = "exact-match" });
        var service = CreateCommittedService(reader, SucceedingUpdateWriter());

        var echoed = await service.UpdateFeatureAsync(
            new ODataUpdateRequest(LayerId, ObjectId, Payload(new Dictionary<string, object?> { ["secret_code"] = "exact-match" }),
                "https://example.test", null, null, LayerId, false, resource, reader)
            { CallerSchema = callerSchema }, CancellationToken.None);
        var guessed = await service.UpdateFeatureAsync(
            new ODataUpdateRequest(LayerId, ObjectId, Payload(new Dictionary<string, object?> { ["secret_code"] = "wrong-guess" }),
                "https://example.test", null, null, LayerId, false, resource, reader)
            { CallerSchema = callerSchema }, CancellationToken.None);

        echoed.IsSuccess.Should().BeFalse();
        echoed.StatusCode.Should().Be(400);
        echoed.ErrorMessage.Should().Be(guessed.ErrorMessage);
    }

    [UnitTest]
    public async Task UpdateFeatureAsync_PutWithResolvedCallerSchema_RejectsMissingRequiredVisibleField()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Editable = true, Nullable = false },
                new MetadataV2Field { Name = "secret", Type = MetadataV2FieldType.String, Editable = true, Nullable = true },
            ]
        };
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(resource, Arg.Any<CancellationToken>()).Returns(ImmutableArray.Create("secret"));
        var services = new ServiceCollection().AddSingleton(masks).BuildServiceProvider();
        await using var _ = services;
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(new DefaultHttpContext { RequestServices = services });
        var reader = ReaderWithStoredRow(new Dictionary<string, object?> { ["name"] = "north", ["secret"] = "classified" });
        var service = CreateCommittedService(reader, SucceedingUpdateWriter(), accessor);

        var result = await service.UpdateFeatureAsync(
            new ODataUpdateRequest(LayerId, ObjectId, Payload(new Dictionary<string, object?>()),
                "https://example.test", null, null, LayerId, true, resource, reader),
            CancellationToken.None);

        result.IsSuccess.Should().BeFalse();
        result.StatusCode.Should().Be(400);
        result.ErrorMessage.Should().Contain("name");
    }

    [UnitTest]
    public async Task CreateAndUpdateFeatureAsync_RefusedLayerFieldMask_Returns403BeforeValidation()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Editable = true, Nullable = true },
            ]
        };
        var masks = Substitute.For<IFieldMaskSource>();
        masks.ResolveAsync(resource, Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromException<ImmutableArray<string>>(new ResourceAccessDeniedException()));
        var services = new ServiceCollection().AddSingleton(masks).BuildServiceProvider();
        await using var _ = services;
        var accessor = Substitute.For<IHttpContextAccessor>();
        accessor.HttpContext.Returns(new DefaultHttpContext { RequestServices = services });
        var reader = ReaderWithStoredRow(new Dictionary<string, object?> { ["objectid"] = 42, ["name"] = "north" });
        var service = CreateCommittedService(reader, SucceedingUpdateWriter(), accessor);
        var invalidPayload = Payload(new Dictionary<string, object?> { ["unknown_field"] = "bad" });

        var created = await service.CreateFeatureAsync(
            new ODataCreateRequest(LayerId, invalidPayload, "https://example.test", LayerId, resource, reader), CancellationToken.None);
        var updated = await service.UpdateFeatureAsync(
            new ODataUpdateRequest(LayerId, ObjectId, invalidPayload, "https://example.test", null, null, LayerId, false, resource, reader), CancellationToken.None);

        created.StatusCode.Should().Be(403);
        updated.StatusCode.Should().Be(403);
    }

    private static IFeatureReader CreateReadbackReader()
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(LayerId, 9, Arg.Any<CancellationToken>()).Returns(Feature.Create(
            9, null, ImmutableDictionary<string, object?>.Empty.Add("name", "north").Add("secret", "classified")));
        return reader;
    }

    private static (MetadataV2Object Resource, MetadataV2Object CallerSchema, ODataCrudService Service) CreateMaskedReadbackFixture()
    {
        var resource = new MetadataV2Object
        {
            SchemaFields =
            [
                new MetadataV2Field { Name = "name", Type = MetadataV2FieldType.String, Editable = true, Nullable = true },
                new MetadataV2Field { Name = "secret", Type = MetadataV2FieldType.String, Editable = true, Nullable = true },
            ]
        };
        var writer = new StubFeatureWriter(FeatureEditResult.Success(1, 0, 0, [9], [EditOperationResult.Success(9)]));
        return (resource, resource.WithSchemaFieldsHidden(["secret"]), CreateCommittedService(CreateReadbackReader(), writer));
    }

    [UnitTest]
    public async Task AggregationStatisticsPushdown_CapsGroupByLimitAndThrowsWhenCeilingExceeded()
    {
        FeatureQuery? captured = null;
        var reader = Substitute.For<IFeatureReader>();
        reader.QueryStatisticsAsync(1, Arg.Do<FeatureQuery>(q => captured = q), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create<IReadOnlyDictionary<string, object?>>(
                new Dictionary<string, object?> { ["region"] = "a", ["agg_0"] = 1L },
                new Dictionary<string, object?> { ["region"] = "b", ["agg_0"] = 1L },
                new Dictionary<string, object?> { ["region"] = "c", ["agg_0"] = 1L }));
        var queryService = new ODataQueryService(
            new FilterExpressionService(Substitute.For<IFilterExpressionTranslator>()),
            Substitute.For<IQueryParameterAdapter<ODataQueryParameters>>(),
            Substitute.For<IQueryProcessor>());
        var handler = new ODataAggregationHandler(reader, streamingFeatureStore: null, queryService, maxInputRows: 2);
        var resource = new MetadataV2Object
        {
            SchemaFields = [new MetadataV2Field { Name = "region", Type = MetadataV2FieldType.String }]
        };

        Func<Task> act = () => handler.ProcessAggregationAsync(
            new ODataAggregationRequest(1, resource, "groupby((region))") { BaseUrl = "https://example.test", PublicLayerId = 1 },
            CancellationToken.None);

        await act.Should().ThrowAsync<ValidationException>();
        captured.Should().NotBeNull();
        captured!.Value.Limit.Should().Be(3);
    }

    [UnitTest]
    public async Task DirectFilterParsersAndSridGuard_EnforceInputLengthBounds()
    {
        var oversizedDirect = "name eq '" + new string('a', ODataFilterParser.MaxDirectInputLength + 1) + "'";

        Action parseOData = () => new ODataFilterParser().Parse(oversizedDirect);
        Action parseODataOrder = () => new ODataFilterParser().ParseOrderExpression(oversizedDirect);
        Action parseCql2 = () => new Cql2Parser().Parse(oversizedDirect);
        Action parseCql2Json = () => new Cql2JsonParser().Parse(
            "{\"op\":\"=\",\"args\":[{\"property\":\"name\"},\"" + new string('a', ODataFilterParser.MaxDirectInputLength + 1) + "\"]}");

        parseOData.Should().Throw<ODataFilterParseException>();
        parseODataOrder.Should().Throw<ODataFilterParseException>();
        parseCql2.Should().Throw<ArgumentException>();
        parseCql2Json.Should().Throw<ArgumentException>();

        var crsRegistry = Substitute.For<Honua.Core.Features.Infrastructure.Abstractions.ICrsRegistry>();
        var oversizedQuery = new string(' ', ODataFilterParser.MaxQueryFilterLength + 1) + "geo.intersects(geom, geography'SRID=999999;POINT(0 0)')";
        Action parseQuery = () => new ODataFilterParser().ParseQueryFilter(oversizedQuery);
        parseQuery.Should().Throw<ODataFilterParseException>();
        var sridError = await ODataGeometrySridGuard.FindUnsupportedSridErrorAsync(crsRegistry, [oversizedQuery], CancellationToken.None);
        sridError.Should().BeNull();
        await crsRegistry.DidNotReceiveWithAnyArgs().IsSridSupportedAsync(default, default);
    }

    private static MetadataV2Object StatusConstraintResource()
    {
        var resource = OwnerEditTestFixtures.CitiesResource(null);
        return resource with
        {
            SchemaFields =
            [
                .. resource.SchemaFields,
                new MetadataV2Field { Name = "status", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
            ],
            AttributeRules =
            [
                new MetadataV2AttributeRule
                {
                    Name = "status-open",
                    Type = MetadataV2AttributeRuleType.Constraint,
                    ScriptExpression = "$feature.status == 'open'",
                    ErrorMessage = "Status must be open.",
                    TriggeringEvents = ["update"],
                    IsEnabled = true,
                },
            ],
        };
    }
}
