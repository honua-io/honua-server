// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Infrastructure.Caching;
using Honua.Protocols.Ogc.Api.Features.Services;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Api.Features.Services;

public sealed class OgcFeatureEntityTagTests
{
    private static readonly ETagService ETagService = new();

    private static Feature MakeFeature(long id, string name)
        => Feature.Create(
            id,
            geometry: null,
            ImmutableDictionary<string, object?>.Empty.Add("name", name));

    [UnitTest]
    public void Compute_SparseAndNullPaddedAttributes_ProduceSameEntityETag()
    {
        var sparse = MakeFeature(1, "original");
        var projected = sparse with
        {
            Attributes = sparse.Attributes
                .Add("description", null)
                .Add("category", System.Text.Json.JsonSerializer.SerializeToElement<object?>(null))
        };

        var sparseTag = OgcFeatureEntityTag.Compute(sparse, ETagService);
        var projectedTag = OgcFeatureEntityTag.Compute(projected, ETagService);
        projectedTag.Should().Be(sparseTag);
        var representation = OgcFeatureEntityTag.ComputeRepresentation(
            System.Text.Encoding.UTF8.GetBytes("{\"properties\":{\"name\":\"original\",\"description\":null}}"),
            projectedTag, ETagService);
        OgcFeatureEntityTag.MatchesEntityOrRepresentation(representation, sparseTag, ETagService)
            .Should().BeTrue();

        var changed = projected with { Attributes = projected.Attributes.SetItem("description", "added") };
        OgcFeatureEntityTag.Compute(changed, ETagService).Should().NotBe(sparseTag);
    }

    [UnitTest]
    public void SelectEntitySnapshot_SameCrs_UsesResponseFeature()
    {
        var response = MakeFeature(1, "response") with { Geometry = [1, 2] };
        var storage = MakeFeature(1, "storage") with { Geometry = [9, 9] };
        var resolved = MakeFeature(1, "resolved");

        var selected = OgcFeatureEntityTag.SelectEntitySnapshot(4326, 4326, response, storage, resolved);

        selected.Attributes["name"].Should().Be("response");
        OgcFeatureEntityTag.Compute(selected, ETagService)
            .Should().Be(OgcFeatureEntityTag.Compute(response, ETagService));
    }

    [UnitTest]
    public void SelectEntitySnapshot_DifferentCrs_UsesStorageSnapshot()
    {
        var response = MakeFeature(1, "projected") with { Geometry = [1, 2, 3] };
        var storage = MakeFeature(1, "stored") with { Geometry = [9, 9] };
        var resolved = MakeFeature(1, "resolved");

        var selected = OgcFeatureEntityTag.SelectEntitySnapshot(3857, 4326, response, storage, resolved);

        OgcFeatureEntityTag.Compute(selected, ETagService)
            .Should().Be(OgcFeatureEntityTag.Compute(storage, ETagService));
        OgcFeatureEntityTag.Compute(response, ETagService)
            .Should().NotBe(OgcFeatureEntityTag.Compute(storage, ETagService));
    }

    [UnitTest]
    public void SelectEntitySnapshot_DifferentCrsWithoutStorageRead_UsesResolvedFeature()
    {
        var response = MakeFeature(1, "projected") with { Geometry = [1] };
        var resolved = MakeFeature(1, "resolved") with { Geometry = [4, 5] };

        var selected = OgcFeatureEntityTag.SelectEntitySnapshot(3857, 4326, response, null, resolved);

        selected.Attributes["name"].Should().Be("resolved");
    }

    [UnitTest]
    public void Compute_NestedJsonNullAndAbsentProperty_ProduceDifferentEntityETags()
    {
        var original = MakeFeature(1, "original");
        var absent = original with
        {
            Attributes = original.Attributes.Add("metadata", System.Text.Json.JsonSerializer.SerializeToElement(new { }))
        };
        var explicitNull = original with
        {
            Attributes = original.Attributes.Add("metadata",
                System.Text.Json.JsonSerializer.SerializeToElement(new { value = (string?)null }))
        };

        OgcFeatureEntityTag.Compute(absent, ETagService)
            .Should().NotBe(OgcFeatureEntityTag.Compute(explicitNull, ETagService));
    }

    [UnitTest]
    public void Compute_DifferentFeatureVersions_ProduceDifferentEntityETags()
    {
        var v1 = MakeFeature(1, "original");
        var v2 = MakeFeature(1, "updated");

        var etagV1 = OgcFeatureEntityTag.Compute(v1, ETagService);
        var etagV2 = OgcFeatureEntityTag.Compute(v2, ETagService);

        etagV1.Should().NotBe(etagV2, "changing an attribute must change the entity ETag");
    }

    [UnitTest]
    public void MatchesEntityOrRepresentation_MixedStateRepresentationETag_ReturnsFalse()
    {
        var v1 = MakeFeature(1, "original");
        var v2 = MakeFeature(1, "updated");

        var entityETagV1 = OgcFeatureEntityTag.Compute(v1, ETagService);
        var entityETagV2 = OgcFeatureEntityTag.Compute(v2, ETagService);

        // Payload bytes come from V2 (the response body), but entity hash is from V1 (the bug).
        var payloadV2 = System.Text.Encoding.UTF8.GetBytes("{\"id\":1,\"properties\":{\"name\":\"updated\"}}");
        var mixedStateTag = OgcFeatureEntityTag.ComputeRepresentation(payloadV2, entityETagV1, ETagService);

        // A client with the current V2 entity ETag tries If-Match with the mixed-state tag.
        // It should match (client holds the current data) but the mixed-state hash fails it.
        OgcFeatureEntityTag.MatchesEntityOrRepresentation(mixedStateTag, entityETagV2, ETagService)
            .Should().BeFalse(
                "a representation ETag built from a stale V1 entity hash cannot match a V2 If-Match check");
    }

    [UnitTest]
    public void Compute_DelegatesToCoreFeatureVersionToken()
    {
        var feature = Feature.Create(
            42,
            [0x01, 0x01, 0x00, 0x00, 0x03],
            ImmutableDictionary<string, object?>.Empty.Add("name", "shared-token"));

        OgcFeatureEntityTag.Compute(feature, ETagService)
            .Should().Be(FeatureVersionToken.Compute(feature));
    }

    [UnitTest]
    public void MatchesEntityOrRepresentation_ConsistentRepresentationETag_ReturnsTrue()
    {
        var v2 = MakeFeature(1, "updated");
        var entityETagV2 = OgcFeatureEntityTag.Compute(v2, ETagService);

        var payloadV2 = System.Text.Encoding.UTF8.GetBytes("{\"id\":1,\"properties\":{\"name\":\"updated\"}}");

        // Both entity hash and payload bytes must come from V2.
        var consistentTag = OgcFeatureEntityTag.ComputeRepresentation(payloadV2, entityETagV2, ETagService);

        OgcFeatureEntityTag.MatchesEntityOrRepresentation(consistentTag, entityETagV2, ETagService)
            .Should().BeTrue(
                "a representation ETag built from the same V2 entity must match V2's If-Match check");
    }

    [UnitTest]
    public void MatchesEntityOrRepresentation_WeakOrMalformedIfMatchTokens_ReturnFalse()
    {
        var feature = MakeFeature(1, "current");
        var entityETag = OgcFeatureEntityTag.Compute(feature, ETagService);
        var entityToken = entityETag.Trim('"');
        var payload = System.Text.Encoding.UTF8.GetBytes("{\"id\":1}");
        var representation = OgcFeatureEntityTag.ComputeRepresentation(payload, entityETag, ETagService);
        var representationToken = representation.Trim('"');

        OgcFeatureEntityTag.MatchesEntityOrRepresentation($"W/{entityETag}", entityETag, ETagService).Should().BeFalse();
        OgcFeatureEntityTag.MatchesEntityOrRepresentation($"w/{entityETag}", entityETag, ETagService).Should().BeFalse();
        OgcFeatureEntityTag.MatchesEntityOrRepresentation($"W/{representation}", entityETag, ETagService).Should().BeFalse();
        OgcFeatureEntityTag.MatchesEntityOrRepresentation($"w/{representation}", entityETag, ETagService).Should().BeFalse();
        OgcFeatureEntityTag.MatchesEntityOrRepresentation($"W/\"{entityToken}-g1\"", entityETag, ETagService).Should().BeFalse();
        OgcFeatureEntityTag.MatchesEntityOrRepresentation(representationToken, entityETag, ETagService).Should().BeFalse();
        OgcFeatureEntityTag.MatchesEntityOrRepresentation($"\"of-{entityToken}-\"", entityETag, ETagService).Should().BeFalse();
        OgcFeatureEntityTag.MatchesEntityOrRepresentation(entityETag, $"W/{entityETag}", ETagService).Should().BeFalse();
        OgcFeatureEntityTag.MatchesEntityOrRepresentation("*", $"W/{entityETag}", ETagService).Should().BeTrue();
        OgcFeatureEntityTag.MatchesEntityOrRepresentation($"W/\"stale\", {representation}", entityETag, ETagService).Should().BeTrue();
    }

    [UnitTest]
    public void MatchesEntityOrRepresentation_WeakTokensWhenWeakAllowed_ReturnTrue()
    {
        var feature = MakeFeature(1, "current");
        var entityETag = OgcFeatureEntityTag.Compute(feature, ETagService);
        var entityToken = entityETag.Trim('"');
        var payload = System.Text.Encoding.UTF8.GetBytes("{\"id\":1}");
        var representation = OgcFeatureEntityTag.ComputeRepresentation(payload, entityETag, ETagService);

        OgcFeatureEntityTag.MatchesEntityOrRepresentation($"W/{entityETag}", entityETag, ETagService, allowWeak: true).Should().BeTrue();
        OgcFeatureEntityTag.MatchesEntityOrRepresentation($"W/{representation}", entityETag, ETagService, allowWeak: true).Should().BeTrue();
        OgcFeatureEntityTag.MatchesEntityOrRepresentation($"W/\"{entityToken}-g1\"", entityETag, ETagService, allowWeak: true).Should().BeTrue();
    }

    [UnitTest]
    public async Task ReadUntilStorageStable_SkipsADivergentProjection()
    {
        var storage = new Queue<Feature?>(
        [
            MakeFeature(1, "v1"),
            MakeFeature(1, "v2"),
            MakeFeature(1, "v2"),
            MakeFeature(1, "v2"),
        ]);
        var projected = new Queue<Feature?>(
        [
            MakeFeature(1, "projected-v1"),
            MakeFeature(1, "projected-v2"),
        ]);

        var result = await OgcFeaturesResponseHelpers.ReadUntilStorageStableAsync(
            _ => Task.FromResult(storage.Dequeue()),
            _ => Task.FromResult(projected.Dequeue()),
            CancellationToken.None);

        result.Status.Should().Be(ConsistentFeatureReadStatus.Found);
        result.Storage.HasValue.Should().BeTrue();
        result.Response.HasValue.Should().BeTrue();
        result.Storage.GetValueOrDefault().Attributes["name"].Should().Be("v2");
        result.Response.GetValueOrDefault().Attributes["name"].Should().Be("projected-v2");
    }

    [UnitTest]
    public async Task ReadUntilStorageStable_UnstableWhenEveryReadDiverges()
    {
        var version = 0;
        var result = await OgcFeaturesResponseHelpers.ReadUntilStorageStableAsync(
            _ => Task.FromResult<Feature?>(MakeFeature(1, "v" + version++)),
            _ => Task.FromResult<Feature?>(MakeFeature(1, "projected")),
            CancellationToken.None,
            attempts: 2);

        result.Status.Should().Be(ConsistentFeatureReadStatus.Unstable);
        result.Storage.HasValue.Should().BeFalse();
        result.Response.HasValue.Should().BeFalse();
    }

    [UnitTest]
    public void Compute_LongDecimalJsonElement_PreservesAllDigits()
    {
        using var docA = System.Text.Json.JsonDocument.Parse("{\"v\":123456789012345678901234567890.1}");
        using var docB = System.Text.Json.JsonDocument.Parse("{\"v\":123456789012345678901234567890.2}");
        var featureA = MakeFeature(1, "dec") with { Attributes = ImmutableDictionary<string, object?>.Empty.Add("v", docA.RootElement.GetProperty("v").Clone()) };
        var featureB = MakeFeature(1, "dec") with { Attributes = ImmutableDictionary<string, object?>.Empty.Add("v", docB.RootElement.GetProperty("v").Clone()) };

        OgcFeatureEntityTag.Compute(featureA, ETagService)
            .Should().NotBe(OgcFeatureEntityTag.Compute(featureB, ETagService));
    }

    [UnitTest]
    public async Task ReadGeoJsonFeatureAsync_NonStringType_ReturnsBadRequestError()
    {
        using var services = new ServiceCollection()
            .AddOptions<LimitsOptions>()
            .Services
            .BuildServiceProvider();
        var context = new Microsoft.AspNetCore.Http.DefaultHttpContext { RequestServices = services };
        var bytes = System.Text.Encoding.UTF8.GetBytes("{\"type\":123,\"geometry\":null,\"properties\":{}}");
        context.Request.Body = new MemoryStream(bytes);
        context.Request.ContentLength = bytes.Length;

        var (feature, errorResult, error) = await OgcFeaturePayloadReader.ReadGeoJsonFeatureAsync(context, CancellationToken.None);

        feature.Should().BeNull();
        errorResult.Should().BeNull();
        error.Should().Be("GeoJSON 'type' must be 'Feature'.");
    }
}
