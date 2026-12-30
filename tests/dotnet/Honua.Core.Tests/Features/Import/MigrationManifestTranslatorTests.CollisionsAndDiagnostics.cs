// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.Migration.Services;

namespace Honua.Core.Tests.Features.Import;

public sealed partial class MigrationManifestTranslatorTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void Translate_WithSimpleRendererComplexExpressionMetadata_ClassifiesAsAssistedWithExpressionReason()
    {
        var inventory = CreateGeoServicesRendererInventory(
            rendererMetadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["rendererType"] = "simple",
                ["hasComplexExpression"] = "true"
            });

        var diagnostic = MigrationManifestTranslator.Translate(inventory, new MigrationManifestTranslationOptions
        {
            TargetServiceName = "Inspections"
        }).TargetResources.Should().ContainSingle().Subject
            .RendererDiagnostics.Should().ContainSingle().Subject;

        diagnostic.Classification.Should().Be(MigrationManifestRendererClassifications.Assisted);
        diagnostic.SuggestedTargetStyleId.Should().Be("target:style:inspections:inspection-points:simple");
        diagnostic.Reason.Should().Contain("complex expression");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Translate_WithCollidingNormalizedResourceNames_EmitsDistinctTargetNamesAndIds()
    {
        var longPrefix = new string('a', 64);
        var inventory = CreateInventory(
            resources:
            [
                CreateResource("workspace:layer-0", "Roads", "compatible", "First roads layer."),
                CreateResource("workspace:layer-1", "roads!", "compatible", "Second roads layer."),
                CreateResource("workspace:layer-2", $"{longPrefix}-north", "compatible", "First long-named layer."),
                CreateResource("workspace:layer-3", $"{longPrefix}-south", "compatible", "Second long-named layer.")
            ]);

        var firstManifest = MigrationManifestTranslator.Translate(inventory);
        var secondManifest = MigrationManifestTranslator.Translate(inventory);

        firstManifest.TargetResources.Should().HaveCount(4);
        firstManifest.TargetResources.Select(resource => resource.TargetResourceName)
            .Should().OnlyHaveUniqueItems();
        firstManifest.TargetResources.Select(resource => resource.TargetResourceId)
            .Should().OnlyHaveUniqueItems();
        firstManifest.TargetResources.Should().OnlyContain(resource => resource.TargetResourceName.Length <= 64);
        firstManifest.TargetResources.Select(resource => resource.TargetResourceName)
            .Should().Equal(secondManifest.TargetResources.Select(resource => resource.TargetResourceName));
        firstManifest.TargetResources.Single(resource => resource.SourceResourceId == "workspace:layer-0")
            .TargetResourceName.Should().Be("roads");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Translate_WithCollidingNormalizedStyleNames_EmitsDistinctTargetNamesAndIds()
    {
        var longPrefix = new string('s', 64);
        var inventory = CreateInventory(
            resources: [CreateResource("workspace:roads", "Roads", "compatible", "Roads layer.")],
            styles:
            [
                CreateNamedStyle("style:a", "Road Style"),
                CreateNamedStyle("style:b", "road-style!"),
                CreateNamedStyle("style:c", $"{longPrefix}-day"),
                CreateNamedStyle("style:d", $"{longPrefix}-night")
            ]);

        var firstManifest = MigrationManifestTranslator.Translate(inventory);
        var secondManifest = MigrationManifestTranslator.Translate(inventory);

        firstManifest.StyleActions.Should().HaveCount(4);
        firstManifest.StyleActions.Select(action => action.TargetStyleId).Should().OnlyHaveUniqueItems();

        var styleRemaps = firstManifest.IdentityRemaps.Where(remap => remap.TargetKind == "style").ToArray();
        styleRemaps.Should().HaveCount(4);
        styleRemaps.Select(remap => remap.TargetName).Should().OnlyHaveUniqueItems();
        styleRemaps.Should().OnlyContain(remap => remap.TargetName.Length <= 64);
        firstManifest.StyleActions.Select(action => action.TargetStyleId)
            .Should().Equal(secondManifest.StyleActions.Select(action => action.TargetStyleId));
        styleRemaps.Single(remap => remap.SourceId == "style:a").TargetName.Should().Be("road-style");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Translate_WithGeoServicesAttachmentUnsupportedContentType_ClassifiesAsManualReview()
    {
        var inventory = CreateGeoServicesAttachmentInventory(
            attachmentMetadata: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["attachmentId"] = "9002",
                ["name"] = "orthophoto.tiff",
                ["contentType"] = "image/tiff",
                ["size"] = "524288"
            });

        var record = MigrationManifestTranslator.Translate(inventory)
            .TargetResources.Should().ContainSingle().Subject
            .Attachments.Should().ContainSingle().Subject;

        record.Classification.Should().Be(MigrationManifestAttachmentClassifications.ManualReview);
        record.TargetAttachmentRef.Should().BeNull();
        record.Reason.Should().Contain("image/tiff").And.Contain("allowlist");
    }

    private static MigrationInventoryStyle CreateNamedStyle(string id, string name) => new()
    {
        Id = id,
        ContainerId = "workspace",
        Kind = "style",
        Name = name,
        Format = "sld",
        ResourceIds = ["workspace:roads"],
        Compatibility = Compatible("Style can be imported.")
    };

    private static MigrationSourceInventoryArtifact CreateMixedPreservedIdentityInventory()
        => CreateGeoServicesInventory(
            serviceUrl: "https://example.com/geoservices/rest/services/Mixed/FeatureServer",
            containers:
            [
                new MigrationInventoryContainer
                {
                    Id = "service:Mixed", Kind = "feature-service", Name = "Mixed",
                    Compatibility = Compatible("Service can be represented.")
                }
            ],
            resources:
            [
                new MigrationInventoryResource
                {
                    Id = "resource:Mixed:layer:0", ContainerId = "service:Mixed", Kind = "layer",
                    Name = "0", GeometryType = "Point", Capabilities = ["Query"], Fields = [],
                    Compatibility = Compatible("Layer can be represented.")
                },
                new MigrationInventoryResource
                {
                    Id = "resource:Mixed:layer:1", ContainerId = "service:Mixed", Kind = "layer",
                    Name = "Hydrants", GeometryType = "Point", Capabilities = ["Query"], Fields = [],
                    Compatibility = Compatible("Layer can be represented.")
                }
            ],
            styles:
            [
                new MigrationInventoryStyle
                {
                    Id = "target:style:mixed:preserved-style", ContainerId = "service:Mixed", Kind = "style",
                    Name = "preserved-style", Format = "sld", ResourceIds = ["resource:Mixed:layer:0"],
                    Compatibility = Compatible("Style can be represented.")
                }
            ]);
}
