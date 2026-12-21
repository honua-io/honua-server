// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Text.Json;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.Infrastructure.Authentication;
using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Spec;
using Honua.Core.Features.Spec.Abstractions;
using Honua.Core.Features.Spec.Domain;
using Honua.Ai.Grounding.Spec;
using Honua.TestKit.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Honua.Server.Tests.Features.Grounding.Spec;

internal static class SpecGroundingTestSupport
{
    public static MetadataV2Object CreateLayer(
        int id,
        string name,
        string? description = null,
        params MetadataV2Field[] fields)
    {
        var layerFields = fields.Length > 0
            ? fields
            : DefaultFields;

        var bindingId = $"binding-{id}";
        return new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata
            {
                Id = $"layer-{id}",
                Name = name,
                Description = description
            },
            Type = MetadataV2ObjectType.FeatureDataset,
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
            AccessPolicy = new AccessPolicy { AllowAnonymous = true },
            StorageBindingIds = [bindingId],
            SchemaFields = layerFields,
            Spatial = new MetadataV2ObjectSpatial
            {
                SpatialReference = MetadataV2SpatialReference.Wgs84,
                GeometryType = MetadataV2GeometryType.Point
            }
        };
    }

    public static MetadataV2Field Field(
        string name,
        MetadataV2FieldType type,
        int? length = null,
        bool nullable = true)
        => new()
        {
            Name = name,
            Type = type,
            Length = length,
            Nullable = nullable
        };

    public static IMetadataV2GraphProvider CreateGraphProvider(params MetadataV2Object[] layers)
        => new TestMetadataV2GraphProvider(CreateGraph(layers));

    public static JsonElement ParseJsonElement(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    public static SpecDocument CreateEmptySpecDocument()
        => new(
            SourceSpan.Synthetic,
            SpecGrammarVersion.Current,
            SourceSpan.Synthetic,
            "analysis",
            null,
            ImmutableArray<Honua.Core.Features.Spec.Domain.SourceBinding>.Empty,
            ImmutableArray<ScopeClause>.Empty,
            ImmutableArray<ComputeStep>.Empty,
            null,
            ImmutableArray<OutputBinding>.Empty,
            ImmutableDictionary<string, string>.Empty);

    public static string BuildRoundTripTurn(SpecSummary summary)
        => string.Join(" ", summary.Sections.Select(section => section.Text));

    private static readonly MetadataV2Field[] DefaultFields =
    [
        Field("objectid", MetadataV2FieldType.Integer, nullable: false),
        Field("name", MetadataV2FieldType.String, length: 128),
        Field("category", MetadataV2FieldType.String, length: 64)
    ];

    private static MetadataV2Graph CreateGraph(IReadOnlyList<MetadataV2Object> layers)
    {
        var bindings = layers.Select(layer =>
        {
            var layerId = ParseLayerId(layer);
            var bindingId = layer.StorageBindingIds[0];
            return new MetadataV2StorageBinding
            {
                Metadata = new MetadataV2ObjectMetadata
                {
                    Id = bindingId,
                    Name = bindingId
                },
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                ResourceId = layer.Metadata.Id,
                StorageType = MetadataV2StorageType.RelationalTable,
                Locator = layer.Metadata.Name,
                StorageLayerId = layerId
            };
        }).ToArray();

        return new MetadataV2Graph
        {
            Revision = 1,
            Environment = "test",
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources = layers.ToArray(),
            StorageBindings = bindings,
            Publications = layers.Select(layer => new MetadataV2Layer
            {
                Metadata = new MetadataV2ObjectMetadata { Id = $"publication-{ParseLayerId(layer)}", Name = layer.Metadata.Name },
                Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                ServiceId = "grounding-service",
                ResourceId = layer.Metadata.Id,
                StorageBindingId = layer.StorageBindingIds[0]
            }).ToArray(),
            Services =
            [
                new MetadataV2Service
                {
                    Metadata = new MetadataV2ObjectMetadata
                    {
                        Id = "grounding-service",
                        Name = "grounding",
                        Description = "Grounding test service"
                    },
                    Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active },
                    AccessPolicy = new AccessPolicy { AllowAnonymous = true }
                }
            ]
        };
    }

    private static int ParseLayerId(MetadataV2Object layer)
    {
        const string prefix = "layer-";
        if (layer.Metadata.Id.StartsWith(prefix, StringComparison.Ordinal) &&
            int.TryParse(layer.Metadata.Id[prefix.Length..], out var id))
        {
            return id;
        }

        throw new InvalidOperationException($"Test layer '{layer.Metadata.Id}' does not use the expected layer id prefix.");
    }
}

internal sealed class SpecGroundingHarness : IDisposable
{
    private readonly ServiceProvider _services;

    public SpecGroundingHarness(params MetadataV2Object[] layers)
    {
        var serviceCollection = new ServiceCollection();
        serviceCollection.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Debug));
        serviceCollection.AddSpecGrounding();
        serviceCollection.AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>();
        serviceCollection.AddSingleton<IMetadataV2GraphProvider>(SpecGroundingTestSupport.CreateGraphProvider(layers));
        _services = serviceCollection.BuildServiceProvider();
    }

    public SpecGroundingService Service => _services.GetRequiredService<SpecGroundingService>();

    public ISpecParser Parser => _services.GetRequiredService<ISpecParser>();

    public ISpecCanonicalizer Canonicalizer => _services.GetRequiredService<ISpecCanonicalizer>();

    public SpecDocument Parse(string source)
    {
        var result = Parser.Parse(source);
        result.Diagnostics.Should().BeEmpty(
            "grounding test fixtures should parse without spec grammar diagnostics");
        result.Document.Should().NotBeNull();
        return result.Document!;
    }

    public string ToCanonicalJson(SpecDocument document) => Canonicalizer.ToJson(document);

    public Task<SpecGroundingResult> MutateAsync(SpecDocument spec, string turn)
        => Service.MutateAsync(spec, turn, context: null, clarificationAnswer: null, principal: null, CancellationToken.None);

    public void Dispose() => _services.Dispose();
}
