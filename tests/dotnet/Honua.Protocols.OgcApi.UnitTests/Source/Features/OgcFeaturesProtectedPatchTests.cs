// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.Ogc.Api.Features;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OgcApi.UnitTests.Features;

public sealed partial class OgcFeaturesOwnerEditPolicyTests
{
    [UnitTheory]
    [InlineData("code")]
    [InlineData("CODE")]
    [InlineData("globalid")]
    [InlineData("GLOBALID")]
    public async Task HandlePatchFeatureAsync_NullProtectedProperty_IsRejectedBeforeWrite(string field)
    {
        var existing = ImmutableDictionary<string, object?>.Empty.WithComparers(StringComparer.OrdinalIgnoreCase)
            .Add("name", "before").Add(field.ToLowerInvariant(), "stable");
        var result = await ExecuteProtectedPatchAsync($"{{\"properties\":{{\"{field}\":null}}}}", existing);

        result.Status.Should().Be(StatusCodes.Status400BadRequest);
        result.Batch.Should().BeNull();
    }

    [UnitTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HandlePatchFeatureAsync_EditableChangeWithProtectedFields_Succeeds(bool masked)
    {
        var existing = ImmutableDictionary<string, object?>.Empty.Add("name", "before");
        if (!masked)
        {
            existing = existing.Add("code", "A").Add("globalid", "stable-id");
        }

        var result = await ExecuteProtectedPatchAsync("{\"properties\":{\"name\":\"after\"}}", existing);

        result.Status.Should().Be(StatusCodes.Status200OK);
        result.Batch.HasValue.Should().BeTrue();
        var replacement = result.Batch.GetValueOrDefault().Updates[0];
        replacement.Attributes["name"].Should().Be("after");
        replacement.PreserveOmittedMaskedAttributes.Should().BeTrue();
    }

    [UnitTest]
    public async Task HandlePatchFeatureAsync_OneNamedProperty_LeavesEveryOtherValueToTheWriter()
    {
        var existing = ImmutableDictionary<string, object?>.Empty.Add("name", "before").Add("pin", 1.2345678901234568E+23);

        var result = await ExecuteProtectedPatchAsync("{\"properties\":{\"name\":\"after\"}}", existing);

        var update = result.Batch!.Value.Updates.Single();
        update.Attributes.Should().ContainKey("name").And.NotContainKey("pin");
        update.ExplicitAttributeRemovals.Should().BeEmpty();
        update.PreserveOmittedMaskedAttributes.Should().BeTrue();
        update.PreserveOmittedGeometry.Should().BeTrue();
    }

    [UnitTest]
    public async Task HandlePatchFeatureAsync_OneMemberOfAJsonField_KeepsTheDigitsOfTheOthers()
    {
        using var stored = JsonDocument.Parse("""{"pin":123456789012345678901234,"nested":{"ratio":0.12345678901234567890},"note":"a"}""");
        var existing = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("details", stored.RootElement));

        var result = await ExecuteProtectedPatchAsync(
            """{"properties":{"details":{"note":"b","nested":{"unit":"m"}}}}""",
            existing,
            ProtectedPatchProvider(tracking: null, static resource => resource with
            {
                SchemaFields = [.. resource.SchemaFields, new() { Name = "details", Type = MetadataV2FieldType.Json, Nullable = true, Editable = true }]
            }));

        var details = result.Batch!.Value.Updates.Single().Attributes["details"].Should().BeOfType<JsonElement>().Subject;
        details.GetProperty("pin").GetRawText().Should().Be("123456789012345678901234");
        details.GetProperty("nested").GetProperty("ratio").GetRawText().Should().Be("0.12345678901234567890");
        details.GetProperty("nested").GetProperty("unit").GetString().Should().Be("m");
        details.GetProperty("note").GetString().Should().Be("b");
    }

    [UnitTest]
    public async Task HandlePatchFeatureAsync_HighPrecisionDecimalAndJsonNumbers_PreservesExactDigits()
    {
        using var stored = JsonDocument.Parse("""{"keep":987654321098765432109876,"note":"a"}""");
        var existing = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty
            .Add("name", "before")
            .Add("amount", "1.000000")
            .Add("details", stored.RootElement));

        var result = await ExecuteProtectedPatchAsync(
            """{"properties":{"amount":123456789012345678.123456,"details":{"pin":123456789012345678901234,"nested":{"ratio":0.12345678901234567890}}}}""",
            existing,
            ProtectedPatchProvider(tracking: null, static resource => resource with
            {
                SchemaFields =
                [
                    .. resource.SchemaFields,
                    new() { Name = "amount", Type = MetadataV2FieldType.Decimal, Precision = 24, Scale = 6, Nullable = true, Editable = true },
                    new() { Name = "details", Type = MetadataV2FieldType.Json, Nullable = true, Editable = true }
                ]
            }));

        result.Status.Should().Be(StatusCodes.Status200OK);
        var update = result.Batch!.Value.Updates.Single();
        update.Attributes["amount"].Should().Be("123456789012345678.123456");
        var details = update.Attributes["details"].Should().BeOfType<JsonElement>().Subject;
        details.GetProperty("keep").GetRawText().Should().Be("987654321098765432109876");
        details.GetProperty("pin").GetRawText().Should().Be("123456789012345678901234");
        details.GetProperty("nested").GetProperty("ratio").GetRawText().Should().Be("0.12345678901234567890");
        details.GetProperty("note").GetString().Should().Be("a");
    }

    [UnitTest]
    public async Task HandlePatchFeatureAsync_EditableChangeWithProtectedFields_NullRemovalOfNonnullableEditableFieldSucceeds()
    {
        var existing = ImmutableDictionary<string, object?>.Empty.Add("name", "before");

        var result = await ExecuteProtectedPatchAsync("{\"properties\":{\"name\":null}}", existing);

        result.Status.Should().Be(StatusCodes.Status200OK);
        var replacement = result.Batch!.Value.Updates[0];
        replacement.Attributes.Should().NotContainKey("name");
        replacement.ExplicitAttributeRemovals.Should().ContainSingle().Which.Should().Be("name");
    }

    [UnitTest]
    public async Task HandlePatchFeatureAsync_NullProperties_ClearsEditableFieldsAndPreservesOnlyProtectedFields()
    {
        var existing = ImmutableDictionary<string, object?>.Empty
            .Add("name", "before").Add("code", "A").Add("globalid", "stable-id");

        var result = await ExecuteProtectedPatchAsync("{\"properties\":null}", existing);

        result.Status.Should().Be(StatusCodes.Status200OK);
        var replacement = result.Batch!.Value.Updates[0];
        replacement.Attributes.Should().BeEmpty();
        replacement.ExplicitAttributeRemovals.Should().Contain("name");
        replacement.PreservedAttributeNames.Should().BeEquivalentTo(["code", "globalid"]);
    }

    [UnitTheory]
    [InlineData("""{"properties":{"name":"Y"}}""", null, StatusCodes.Status200OK)]
    [InlineData("""{"properties":{"name":"Y"}}""", "kind", StatusCodes.Status400BadRequest)]
    [InlineData("""{"properties":{"name":"Z"}}""", null, StatusCodes.Status400BadRequest)]
    [InlineData("""{"properties":{"name":"Y","kind":null}}""", null, StatusCodes.Status400BadRequest)]
    public async Task HandlePatchFeatureAsync_OmittedSubtypeField_UsesTheStoredSubtypeDomain(
        string payload, string? maskedAttribute, int expectedStatus)
    {
        var attributes = ImmutableDictionary<string, object?>.Empty.Add("name", "before").Add("kind", 2L);
        var existing = Feature.Create(42, null, attributes);
        if (maskedAttribute is not null)
        {
            existing = existing with { Attributes = attributes.Remove(maskedAttribute), EditValidationAttributes = attributes };
        }

        var result = await ExecuteProtectedPatchAsync(payload, existing, ProtectedPatchProvider(tracking: null, WithNameSubtypes));

        result.Status.Should().Be(expectedStatus);
        result.Batch.HasValue.Should().Be(expectedStatus == StatusCodes.Status200OK);
    }

    private static MetadataV2Object WithNameSubtypes(MetadataV2Object resource)
        => resource with
        {
            SchemaFields =
            [
                .. resource.SchemaFields.Select(field => field.Name == "name" ? field with { Domain = Honua.TestKit.MetadataV2FieldDomainFixtures.CodedValue("X") } : field),
                new() { Name = "kind", Type = MetadataV2FieldType.Integer, Nullable = true, Editable = true }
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

    [UnitTheory]
    [InlineData("null")]
    [InlineData("\"invalid timestamp\"")]
    public async Task HandlePatchFeatureAsync_ClientTrackingValues_AreIgnoredBeforeValidation(string value)
    {
        var existing = ImmutableDictionary<string, object?>.Empty.Add("name", "before")
            .Add("creator", "original").Add("created", DateTime.UnixEpoch);
        var result = await ExecuteProtectedPatchAsync(
            $"{{\"properties\":{{\"name\":\"after\",\"CREATED\":{value},\"updated\":{value}}}}}", existing, tracking: new MetadataV2ObjectEditing
            {
                GlobalIdField = "globalid",
                CreatorField = "creator",
                CreatedAtField = "created",
                EditorField = "editor",
                UpdatedAtField = "updated",
            });

        result.Status.Should().Be(StatusCodes.Status200OK);
        var update = result.Batch!.Value.Updates.Single();
        update.Attributes.Should().Contain("name", "after").And.NotContainKey("created").And.NotContainKey("creator");
        update.Attributes["updated"].Should().BeOfType<DateTime>();
        update.PreservedAttributeNames.Should().Contain(["creator", "created"]);
        update.ExplicitAttributeRemovals.Should().BeEmpty();
    }

    [UnitTheory]
    [InlineData("application/json")]
    [InlineData("application/geo+json")]
    [InlineData("")]
    public async Task HandlePatchFeatureAsync_NonMergePatchContentType_Returns415EvenWithZeroContentLength(string contentType)
    {
        var reader = Substitute.For<IFeatureReader>();
        var existing = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("name", "before"));
        reader.GetAsync(default, default, default).ReturnsForAnyArgs((Feature?)existing);
        reader.QueryAsync(default, default, default).ReturnsForAnyArgs(QueryResult<Feature>.Create(1, [existing]));
        var writer = Substitute.For<IFeatureWriter>();
        var (_, handler) = CreateHandlers(reader, writer);
        var context = ProtectedPatchContext(string.Empty, ProtectedPatchProvider(tracking: null));
        context.Request.ContentType = string.IsNullOrEmpty(contentType) ? null : contentType;
        context.Request.ContentLength = 0;

        var result = await handler.HandlePatchFeatureAsync("pub-cities", "42", null, context, CancellationToken.None);
        await result.ExecuteAsync(context);

        context.Response.StatusCode.Should().Be(StatusCodes.Status415UnsupportedMediaType);
    }

    [UnitTest]
    public async Task HandlePatchFeatureAsync_NestedObjectProperties_AppliesRecursiveJsonMergePatch()
    {
        var existingMeta = new Dictionary<string, object?>
        {
            ["keep"] = "original",
            ["removeMe"] = "gone",
            ["nested"] = new Dictionary<string, object?>
            {
                ["innerKeep"] = 1L,
                ["innerRemove"] = 2L
            }
        };
        var existing = ImmutableDictionary<string, object?>.Empty
            .Add("name", "before")
            .Add("metadata", existingMeta);

        var result = await ExecuteProtectedPatchAsync(
            """{"properties":{"metadata":{"removeMe":null,"added":"new","nested":{"innerRemove":null,"innerAdd":3}}}}""",
            existing);

        result.Status.Should().Be(StatusCodes.Status200OK);
        var updated = result.Batch!.Value.Updates.Single();
        var metadata = updated.Attributes["metadata"].Should().BeOfType<JsonElement>().Subject;
        JsonElement.DeepEquals(metadata, JsonElement.Parse("""{"keep":"original","nested":{"innerKeep":1,"innerAdd":3},"added":"new"}"""))
            .Should().BeTrue(metadata.GetRawText());
    }

    [UnitTheory]
    [InlineData("PUT")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task Mutations_WithIfNoneMatchStarOrMatchingEtag_Return412PreconditionFailed(string method)
    {
        var reader = Substitute.For<IFeatureReader>();
        var existing = Feature.Create(42, null, ImmutableDictionary<string, object?>.Empty.Add("name", "before"));
        reader.GetAsync(default, default, default).ReturnsForAnyArgs((Feature?)existing);
        reader.QueryAsync(default, default, default).ReturnsForAnyArgs(QueryResult<Feature>.Create(1, [existing]));
        var writer = Substitute.For<IFeatureWriter>();
        var (crud, transaction) = CreateHandlers(reader, writer);
        var currentEtag = Honua.Protocols.Ogc.Api.Features.Services.OgcFeatureEntityTag.Compute(
            existing,
            new Honua.Infrastructure.Caching.ETagService());

        foreach (var ifNoneMatch in new[] { "*", currentEtag })
        {
            var context = ProtectedPatchContext(
                """{"type":"Feature","id":42,"geometry":null,"properties":{"name":"after"}}""", ProtectedPatchProvider(tracking: null));
            context.Request.Method = method;
            context.Request.ContentType = method == "PATCH" ? "application/merge-patch+json" : "application/geo+json";
            context.Request.Headers.IfNoneMatch = ifNoneMatch;

            var result = method switch
            {
                "PUT" => await transaction.HandleReplaceFeatureAsync("pub-cities", "42", null, context, CancellationToken.None),
                "PATCH" => await transaction.HandlePatchFeatureAsync("pub-cities", "42", null, context, CancellationToken.None),
                _ => await crud.HandleDeleteFeatureAsync("pub-cities", "42", null, context, CancellationToken.None)
            };
            await result.ExecuteAsync(context);

            context.Response.StatusCode.Should().Be(StatusCodes.Status412PreconditionFailed);
        }
    }

    private static Task<(int Status, FeatureEditBatch? Batch)> ExecuteProtectedPatchAsync(
        string payload, ImmutableDictionary<string, object?> attributes, MetadataV2ObjectEditing? tracking = null)
        => ExecuteProtectedPatchAsync(payload, Feature.Create(42, null, attributes), ProtectedPatchProvider(tracking));

    private static async Task<(int Status, FeatureEditBatch? Batch)> ExecuteProtectedPatchAsync(
        string payload, Feature existing, IMetadataV2GraphProvider metadata)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(default, default, default).ReturnsForAnyArgs((Feature?)existing);
        reader.QueryAsync(default, default, default).ReturnsForAnyArgs(QueryResult<Feature>.Create(1, [existing]));
        var writer = Substitute.For<IFeatureWriter>();
        writer.ApplyEditsAsync(default, default, default).ReturnsForAnyArgs(
            FeatureEditResult.Success(0, 1, 0, updateResults: [EditOperationResult.Success(42)]));
        var logger = Substitute.For<ILogger<OgcFeaturesTransactionHandler>>();
        logger.IsEnabled(default).ReturnsForAnyArgs(true);
        var (_, handler) = CreateHandlers(reader, writer, logger);
        var context = ProtectedPatchContext(payload, metadata);

        var result = await handler.HandlePatchFeatureAsync("pub-cities", "42", null, context, CancellationToken.None);
        await result.ExecuteAsync(context);

        logger.ReceivedCalls().SelectMany(call => call.GetArguments()).OfType<Exception>()
            .Should().BeEmpty("the PATCH fixture must reach the expected response without a caught exception");
        var calls = writer.ReceivedCalls().ToArray();
        return (context.Response.StatusCode, calls.Length == 0 ? null : (FeatureEditBatch)calls[0].GetArguments()[1]!);
    }

    private static DefaultHttpContext ProtectedPatchContext(string payload, IMetadataV2GraphProvider metadata)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton(metadata);
        services.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        services.AddSingleton<IOptions<RbacOptions>>(Options.Create(new RbacOptions { DataEditorRoles = ["editor"] }));
        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim(ClaimTypes.Role, "editor")], "Test"));
        context.Request.Method = HttpMethods.Patch;
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("example.test");
        context.Request.Path = "/ogc/features/collections/pub-cities/items/42";
        context.Request.ContentType = "application/merge-patch+json";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(payload));
        context.Request.ContentLength = context.Request.Body.Length;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static TestMetadataV2GraphProvider ProtectedPatchProvider(
        MetadataV2ObjectEditing? tracking, Func<MetadataV2Object, MetadataV2Object>? customize = null)
    {
        MetadataV2Field[] fields =
        [
            new() { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, SemanticRoles = ["id.primary"] },
            new() { Name = "name", Type = MetadataV2FieldType.String, Nullable = false, Editable = true },
            new() { Name = "metadata", Type = MetadataV2FieldType.Json, Nullable = true, Editable = true },
            new() { Name = "code", Type = MetadataV2FieldType.String, Nullable = true, Editable = false },
            new() { Name = "globalid", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
            new() { Name = "creator", Type = MetadataV2FieldType.String, Nullable = true, Editable = false },
            new() { Name = "created", Type = MetadataV2FieldType.DateTime, Nullable = true, Editable = false },
            new() { Name = "editor", Type = MetadataV2FieldType.String, Nullable = true, Editable = false },
            new() { Name = "updated", Type = MetadataV2FieldType.DateTime, Nullable = true, Editable = false }
        ];
        if (tracking is null)
        {
            fields = fields.Where(field => field.Name is not ("creator" or "created" or "editor" or "updated")).ToArray();
        }
        var graph = new TestMetadataV2GraphBuilder()
            .AddResource("resource", "cities", MetadataV2ObjectType.FeatureDataset, fields: fields)
            .AddStorageBinding("binding", "resource", "test.layers.7", storageLayerId: 7)
            .AddService("service", "cities", protocols: [ServiceProtocols.OgcFeatures])
            .AddPublication("pub-cities", "service", "resource", layerIndex: 1,
                storageBindingId: "binding", publicationType: MetadataV2LayerType.OgcCollection)
            .Build();
        return new TestMetadataV2GraphProvider(graph with
        {
            Resources = graph.Resources.Select(resource => (customize?.Invoke(resource) ?? resource) with
            {
                Editing = tracking ?? new MetadataV2ObjectEditing { GlobalIdField = "globalid" }
            }).ToArray()
        });
    }
}
