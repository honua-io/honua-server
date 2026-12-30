// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Query;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Http;
using NSubstitute;

namespace Honua.Protocols.OData.UnitTests.Services;

public sealed class ODataAtomicBatchCumulativePatchTests
{
    private const long FeatureObjectId = 5;

    [UnitTest]
    public async Task ProcessAtomicGroup_SequentialPatchesOnSameFeature_ValidatesCombinedAttributeState()
    {
        var existing = CreateTicketFeature("open", "a");
        var reader = CreateReader(existing);
        var writer = new AuditFixODataBatch4Tests.RecordingFeatureWriter();
        var (graphProvider, _) = await CreateRuleGraphProviderAsync();

        const string batchJson = """
        {
          "requests": [
            {
              "id": "1",
              "atomicityGroup": "g1",
              "method": "PATCH",
              "url": "Layers(1)/Features(5)",
              "headers": { "content-type": "application/json" },
              "body": { "status": "closed" }
            },
            {
              "id": "2",
              "atomicityGroup": "g1",
              "method": "PATCH",
              "url": "Layers(1)/Features(5)",
              "headers": { "content-type": "application/json" },
              "body": { "note": "b" }
            }
          ]
        }
        """;

        var responses = await ExecuteAtomicBatchResponsesAsync((reader, writer, graphProvider), batchJson);
        responses.Should().HaveCount(2);
        responses.Should().OnlyContain(response => response.GetProperty("status").GetInt32() == 400);
        responses[1].ToString().Should().Contain("Closed features cannot carry note b.");
        writer.CapturedBatch.Should().BeNull();
    }

    [UnitTest]
    public async Task ProcessAtomicGroup_SequentialPatchesOnSameFeature_ComputesCumulativeSnapshotForIfMatch()
    {
        var existing = CreateTicketFeature("open", "a");
        var reader = CreateReader(existing);
        var writer = new AuditFixODataBatch4Tests.RecordingFeatureWriter();
        var (graphProvider, resource) = await CreateRuleGraphProviderAsync();

        var expectedAfterFirstPatch = CreateTicketFeature("closed", "a");
        var escapedEtag = JsonSerializer.Serialize(FeatureVersionToken.Compute(expectedAfterFirstPatch, resource));

        var batchJson = $$"""
        {
          "requests": [
            {
              "id": "1",
              "atomicityGroup": "g1",
              "method": "PATCH",
              "url": "Layers(1)/Features(5)",
              "headers": { "content-type": "application/json" },
              "body": { "status": "closed" }
            },
            {
              "id": "2",
              "atomicityGroup": "g1",
              "method": "PATCH",
              "url": "Layers(1)/Features(5)",
              "headers": { "content-type": "application/json", "If-Match": {{escapedEtag}} },
              "body": { "note": "c" }
            }
          ]
        }
        """;

        var responses = await ExecuteAtomicBatchResponsesAsync((reader, writer, graphProvider), batchJson);
        responses.Should().HaveCount(2);
        responses.Should().OnlyContain(response =>
            response.GetProperty("status").GetInt32() == 200 || response.GetProperty("status").GetInt32() == 204);
        writer.CapturedBatch.Should().NotBeNull();
        writer.CapturedBatch!.Value.Updates[1].Attributes.Should().BeEquivalentTo(
            new Dictionary<string, object?> { ["status"] = "closed", ["note"] = "c" });
    }

    [UnitTest]
    public async Task ProcessAtomicGroup_PutThenPatchOnSameFeature_StagesPatchOnReplacementValues()
    {
        var reader = CreateReader(CreateTicketFeature("open", "b"));
        var writer = new AuditFixODataBatch4Tests.RecordingFeatureWriter();
        var (graphProvider, _) = await CreateRuleGraphProviderAsync();

        const string batchJson = """
        {
          "requests": [
            {
              "id": "1",
              "atomicityGroup": "g1",
              "method": "PUT",
              "url": "Layers(1)/Features(5)",
              "headers": { "content-type": "application/json" },
              "body": { "status": "open", "note": "a" }
            },
            {
              "id": "2",
              "atomicityGroup": "g1",
              "method": "PATCH",
              "url": "Layers(1)/Features(5)",
              "headers": { "content-type": "application/json" },
              "body": { "status": "closed" }
            }
          ]
        }
        """;

        var responses = await ExecuteAtomicBatchResponsesAsync((reader, writer, graphProvider), batchJson);
        responses.Should().HaveCount(2);
        responses.Should().OnlyContain(response =>
            response.GetProperty("status").GetInt32() == 200 || response.GetProperty("status").GetInt32() == 204);
        writer.CapturedBatch.Should().NotBeNull();
        var updates = writer.CapturedBatch!.Value.Updates;
        updates[1].Attributes.Should().BeEquivalentTo(
            new Dictionary<string, object?> { ["status"] = "closed", ["note"] = "a" });
        updates[1].PreserveOmittedMaskedAttributes.Should().BeFalse();
        updates[1].PreservedAttributeNames.Should().Equal("objectid");
    }

    private static Feature CreateTicketFeature(string status, string note)
        => Feature.Create(
            FeatureObjectId,
            null,
            ImmutableDictionary<string, object?>.Empty
                .Add("status", status)
                .Add("note", note));

    private static IFeatureReader CreateReader(Feature existing)
    {
        var reader = Substitute.For<IFeatureReader>();
        reader.GetAsync(1, FeatureObjectId, Arg.Any<CancellationToken>()).Returns(existing);
        reader.QueryAsync(1, Arg.Any<FeatureQuery>(), Arg.Any<CancellationToken>())
            .Returns(QueryResult<Feature>.Create(1, [existing]));
        return reader;
    }

    private static async Task<(TestMetadataV2GraphProvider Provider, MetadataV2Object Resource)> CreateRuleGraphProviderAsync()
    {
        var provider = new TestMetadataV2GraphBuilder()
            .AddResource(
                "res-tickets",
                "tickets",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false, Editable = false, SemanticRoles = ["id.primary"] },
                    new MetadataV2Field { Name = "status", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
                    new MetadataV2Field { Name = "note", Type = MetadataV2FieldType.String, Nullable = true, Editable = true },
                ],
                accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddService("svc-odata", "odata-svc", protocols: [ServiceProtocols.OData], accessPolicy: new AccessPolicy { AllowAnonymous = true })
            .AddPublication("pub-tickets", "svc-odata", "res-tickets", layerIndex: 1, serviceLocalId: "1")
            .BuildProvider();

        var graph = (await provider.GetCurrentAsync()).Graph;
        var updatedResource = graph.Resources[0] with
        {
            AttributeRules = [CreateNoClosedNoteBRule()],
        };
        provider.SetGraph(graph with
        {
            Revision = graph.Revision + 1,
            Resources = [updatedResource],
        });
        return (provider, updatedResource);
    }

    private static MetadataV2AttributeRule CreateNoClosedNoteBRule() => new()
    {
        Name = "no-closed-note-b",
        Type = MetadataV2AttributeRuleType.Constraint,
        ScriptExpression = "$feature.status != 'closed' || $feature.note != 'b'",
        ErrorMessage = "Closed features cannot carry note b.",
        TriggeringEvents = ["update"],
        IsEnabled = true,
    };

    private static async Task<JsonElement[]> ExecuteAtomicBatchResponsesAsync(
        (IFeatureReader Reader, IFeatureWriter Writer, TestMetadataV2GraphProvider GraphProvider) deps,
        string batchJson)
    {
        using var sp = AuditFixODataBatch4Tests.BuildBatchServiceProvider((deps.Reader, deps.Writer), deps.GraphProvider);
        var ctx = new DefaultHttpContext
        {
            RequestServices = sp,
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "alice"), new Claim(ClaimTypes.Role, "admin")], "test"))
        };
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/odata/$batch";
        ctx.Request.ContentType = "application/json";
        ctx.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(batchJson));
        ctx.Response.Body = new MemoryStream();

        var handler = AuditFixODataBatch4Tests.CreateBatchHandler(deps.Reader, deps.Writer);
        var result = await handler.HandleBatchRequestAsync(ctx);
        await result.ExecuteAsync(ctx);
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        return doc.RootElement.GetProperty("responses").EnumerateArray().Select(static element => element.Clone()).ToArray();
    }
}
