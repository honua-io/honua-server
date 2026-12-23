// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.CompilerServices;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Scene.Abstractions;
using Honua.Core.Features.Scene.Domain;
using Honua.Infrastructure.Scene;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.Infrastructure.Scene;

// Extrusion survives unusable heights and is refused by its projected output size; symbology rules compare
// by their attribute's type.
public sealed partial class SceneTilesPublishExecutorTests
{
    private static readonly MetadataV2Field[] _extrusionFields =
    [
        new() { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
        new() { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = false },
        new() { Name = "name", Type = MetadataV2FieldType.String, Length = 64 },
        new() { Name = "height", Type = MetadataV2FieldType.Double }
    ];

    [UnitTest]
    public async Task Execute_UnusableExtrusionHeights_FallBackToTheDefaultAndWarn()
    {
        _metadataProvider.SetGraph(BuildSceneGraph(
            new MetadataV2ExtrusionInfo { HeightField = "height", DefaultHeight = 5 },
            fields: _extrusionFields));
        _featureSource.Features =
        [
            FootprintWithHeight(1, double.NaN),
            FootprintWithHeight(2, double.PositiveInfinity),
            FootprintWithHeight(3, "1e39"),
            FootprintWithHeight(4, 30.0)
        ];

        var outcome = await _executor.RunDirectAsync(BuildIntent(sceneId: "unusable-heights"), CancellationToken.None);

        var (minHeight, maxHeight) = await ReadRootRegionHeightsAsync(outcome.Result.AssetRoot);
        minHeight.Should().BeApproximately(0.0, 1e-6);
        maxHeight.Should().BeApproximately(30.0, 1e-6);
        outcome.Result.Warnings.Should().Contain(warning =>
            warning.StartsWith("3 feature(s) have a non-finite extrusion height", StringComparison.Ordinal));
    }

    [UnitTest]
    public async Task Execute_ProjectedExtrudedOutputOverBudget_RefusesBeforeCollectingEveryFeature()
    {
        const int featureCount = 100;
        const int extrudedSquareBytes = 36 * 16;
        _metadataProvider.SetGraph(BuildSceneGraph(
            new MetadataV2ExtrusionInfo { HeightField = "height" },
            fields: _extrusionFields));
        var source = new AttributeSelectingFeatureSource(
            [.. Enumerable.Range(1, featureCount).Select(id => FootprintWithHeight(id, 10.0))]);

        var act = () => ExecutorOver(source, new SceneBudgetOptions { MaxOutputBytes = 10 * extrudedSquareBytes })
            .RunDirectAsync(BuildIntent(sceneId: "too-tall"), CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<SceneLimitExceededException>()).Which.Diagnostic;
        refusal.Limit.Should().Be(SceneLimit.OutputBytes);
        source.Yielded.Should().Be(10, "each feature projects its extruded vertices plus its attribute cells");
        _registration.Records.Should().BeEmpty();
    }

    [UnitTest]
    public async Task Execute_ProjectedAttributeColumnsOverBudget_RefusesBeforeCollectingEveryFeature()
    {
        const int featureCount = 100;
        const int labelBytes = 64 * 1024;
        _metadataProvider.SetGraph(BuildSceneGraph(fields: _extrusionFields));
        var source = new AttributeSelectingFeatureSource(
        [
            .. Enumerable.Range(1, featureCount).Select(id => FootprintWithHeight(id, 10.0) with
            {
                Attributes = new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = new string('x', labelBytes) }
            })
        ]);

        var act = () => ExecutorOver(source, new SceneBudgetOptions { MaxOutputBytes = 10L * labelBytes })
            .RunDirectAsync(BuildIntent(sceneId: "wide-attributes"), CancellationToken.None);

        var refusal = (await act.Should().ThrowAsync<SceneLimitExceededException>()).Which.Diagnostic;
        refusal.Limit.Should().Be(SceneLimit.OutputBytes);
        source.Yielded.Should().Be(10);
        _registration.Records.Should().BeEmpty();
    }

    [UnitTest]
    public async Task Execute_StoredOrderedRuleOnTextField_IsSkippedAndTextEqualityIsQuoted()
    {
        var symbology = new Symbology3D
        {
            Rules =
            [
                new Symbology3DRule { Attribute = "name", Comparison = Symbology3DComparison.GreaterThan, Value = "a", Color = new Symbology3DColor(255, 0, 0) },
                new Symbology3DRule { Attribute = "name", Value = "7", Color = new Symbology3DColor(0, 0, 255) }
            ]
        };
        _metadataProvider.SetGraph(BuildSceneGraph(symbology: symbology, fields: _extrusionFields));
        _featureSource.Features = [FootprintWithHeight(1, 10.0) with { Attributes = new Dictionary<string, object?> { ["name"] = "7.0" } }];

        var outcome = await _executor.RunDirectAsync(BuildIntent(sceneId: "typed-rules"), CancellationToken.None);

        using var style = JsonDocument.Parse(await File.ReadAllBytesAsync(Path.Join(outcome.Result.AssetRoot, "style.json")));
        var conditions = style.RootElement.GetProperty("style").GetProperty("color").GetProperty("conditions");
        conditions[0][0].GetString().Should().Be("${name} === '7'");
        conditions.GetArrayLength().Should().Be(2);
        outcome.Result.Warnings.Should().Contain(warning => warning.StartsWith("1 3D symbology rule(s) were skipped", StringComparison.Ordinal));
    }

    private SceneTilesPublishExecutor ExecutorOver(ISceneFeatureSource source, SceneBudgetOptions budgets)
        => new(
            source,
            _metadataProvider,
            new TestHostEnvironment(),
            Options.Create(new SceneGenerationServerOptions { OutputRoot = _outputRoot, Budgets = budgets }),
            NullLogger<SceneTilesPublishExecutor>.Instance,
            SceneJobTestSupport.CreateBudget(budgets),
            EmptyServices.Instance,
            _registration);

    private static SceneFeature FootprintWithHeight(long id, object height)
        => SquareFootprintAtHeight(0.0, extrusionHeight: 0) with
        {
            Id = id,
            Attributes = new Dictionary<string, object?>(StringComparer.Ordinal) { ["name"] = "block", ["height"] = height }
        };

    // Mirrors the storage contract: hidden fields never leave the store, and an include list narrows the
    // attributes to it.
    private sealed class AttributeSelectingFeatureSource(IReadOnlyList<SceneFeature> features) : ISceneFeatureSource
    {
        public int Yielded { get; private set; }

        public async IAsyncEnumerable<SceneFeature> StreamAsync(
            SceneSourceLayer layer,
            IReadOnlyList<string> includeAttributes,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var readable = layer.Resource.SchemaFields
                .Where(field => !field.Hidden
                    && (includeAttributes.Count == 0
                        || includeAttributes.Contains(field.Name, StringComparer.OrdinalIgnoreCase)))
                .Select(static field => field.Name)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var feature in features)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Yielded++;
                yield return feature with
                {
                    Attributes = feature.Attributes.Where(pair => readable.Contains(pair.Key)).ToDictionary(StringComparer.Ordinal)
                };
                await Task.Yield();
            }
        }
    }
}
