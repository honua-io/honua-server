// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Styling.Domain;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Core.Tests.Features.Geoprocessing;

[Protocol(ProtocolNames.TestQuality)]
public sealed class PackageDomainTests
{
    [UnitTest]
    [Operation(Operations.Create)]
    public void MapPackage_CreateDraft_ProducesCorrectInitialState()
    {
        var bindings = new[]
        {
            new SourceBinding
            {
                SourceId = "src-1",
                Protocol = SourceProtocol.OgcFeatures,
                Locator = new SourceLocator { Url = "https://example.com/ogc" }
            }
        };

        var pkg = Map.CreateDraft(
            "map-pkg-1",
            "honua_map.v1",
            bindings,
            [new StyleRef { StyleId = "style-1" }]);

        pkg.MapId.Should().Be("map-pkg-1");
        pkg.Format.Should().Be("honua_map.v1");
        pkg.Status.Should().Be(PackageStatus.Draft);
        pkg.SourceBindings.Should().HaveCount(1);
        pkg.StyleRefs.Should().ContainSingle().Which.StyleId.Should().Be("style-1");
        pkg.TemplateId.Should().BeNull();
        pkg.ThemeId.Should().BeNull();
        pkg.Legend.Should().BeEmpty();
        pkg.PopupBindings.Should().BeEmpty();
        pkg.LabelBindings.Should().BeEmpty();
        pkg.BoundArtifacts.Should().BeEmpty();
        pkg.CreatedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));
        pkg.UpdatedAt.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void MapPackage_CreateDraft_WithOptionalParams_SetsTemplateAndTheme()
    {
        var pkg = Map.CreateDraft(
            "map-pkg-2",
            "honua_map.v1",
            Array.Empty<SourceBinding>(),
            Array.Empty<StyleRef>(),
            templateId: "tmpl-1",
            themeId: "theme-1");

        pkg.TemplateId.Should().Be("tmpl-1");
        pkg.ThemeId.Should().Be("theme-1");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void AppPackage_CreateDraft_ProducesCorrectInitialState()
    {
        var pkg = App.CreateDraft(
            "app-pkg-1",
            "honua-sdk-js",
            "honua_app.v1");

        pkg.AppId.Should().Be("app-pkg-1");
        pkg.TargetSdk.Should().Be("honua-sdk-js");
        pkg.Format.Should().Be("honua_app.v1");
        pkg.Status.Should().Be(PackageStatus.Draft);
        pkg.TemplateId.Should().BeNull();
        pkg.EntryPoint.Should().BeNull();
        pkg.GeneratedFiles.Should().BeEmpty();
        pkg.BundleArtifactId.Should().BeNull();
        pkg.ManifestArtifactId.Should().BeNull();
        pkg.AssetManifest.Should().BeEmpty();
        pkg.MapId.Should().BeNull();
        pkg.RuntimeConfigSchema.Should().BeNull();
        pkg.DeliveryHints.Should().BeNull();
        pkg.BoundArtifacts.Should().BeEmpty();
        pkg.CreatedAt.Should().BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(5));
        pkg.UpdatedAt.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void AppPackage_CreateDraft_WithOptionalParams_SetsTemplateAndMap()
    {
        var pkg = App.CreateDraft(
            "app-pkg-2",
            "honua-sdk-js",
            "honua_app.v1",
            templateId: "tmpl-1",
            mapId: "map-pkg-1");

        pkg.TemplateId.Should().Be("tmpl-1");
        pkg.MapId.Should().Be("map-pkg-1");
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void PackageStatus_AllValuesAreDefined()
    {
        var values = Enum.GetValues<PackageStatus>();
        values.Should().HaveCount(5);
        values.Should().Contain(PackageStatus.Draft);
        values.Should().Contain(PackageStatus.Composing);
        values.Should().Contain(PackageStatus.Ready);
        values.Should().Contain(PackageStatus.Failed);
        values.Should().Contain(PackageStatus.Expired);
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void SourceProtocol_AllValuesAreDefined()
    {
        var values = Enum.GetValues<SourceProtocol>();
        values.Should().HaveCount(12);
        values.Should().Contain(SourceProtocol.GeoservicesFeatureService);
        values.Should().Contain(SourceProtocol.OgcFeatures);
        values.Should().Contain(SourceProtocol.VectorTile);
        values.Should().Contain(SourceProtocol.WorkspaceArtifact);
        values.Should().Contain(SourceProtocol.PMTiles);
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void SourceBinding_RequiredFields_ConstructsCorrectly()
    {
        var binding = new SourceBinding
        {
            SourceId = "src-test",
            Protocol = SourceProtocol.Wms,
            Locator = new SourceLocator { Url = "https://wms.example.com/service" }
        };

        binding.SourceId.Should().Be("src-test");
        binding.Protocol.Should().Be(SourceProtocol.Wms);
        binding.Locator.Url.Should().Be("https://wms.example.com/service");
        binding.Locator.ServiceId.Should().BeNull();
        binding.Locator.LayerId.Should().BeNull();
        binding.Filter.Should().BeNull();
        binding.Metadata.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Query)]
    public void MapInitialView_Bbox_StoresCoordinatesCorrectly()
    {
        var view = new MapInitialView
        {
            Bbox = [-180.0, -90.0, 180.0, 90.0],
            Crs = "EPSG:4326"
        };

        view.Bbox.Should().HaveCount(4);
        view.Bbox[0].Should().Be(-180.0);
        view.Bbox[1].Should().Be(-90.0);
        view.Bbox[2].Should().Be(180.0);
        view.Bbox[3].Should().Be(90.0);
        view.Crs.Should().Be("EPSG:4326");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void AnalysisResultPackage_CreateCompleted_WithPackageRefs_PopulatesIds()
    {
        var provenance = new ProvenanceRecord
        {
            Sources = [new ProvenanceSource { SourceId = "src-1" }],
            ProcessDefinitions = ["buffer"]
        };
        var summary = new ResultSummary { Title = "Buffer analysis" };

        var result = AnalysisResultPackage.CreateCompleted(
            "rp-1",
            summary,
            Array.Empty<ArtifactRef>(),
            Array.Empty<WorkspaceRef>(),
            provenance,
            mapId: "map-pkg-1",
            appId: "app-pkg-1");

        result.Status.Should().Be(GeoprocessingWorkflowStatus.Completed);
        result.MapId.Should().Be("map-pkg-1");
        result.AppId.Should().Be("app-pkg-1");
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void AnalysisResultPackage_CreateCompleted_WithoutPackageRefs_LeavesIdsNull()
    {
        var provenance = new ProvenanceRecord
        {
            Sources = [new ProvenanceSource { SourceId = "src-1" }],
            ProcessDefinitions = ["intersect"]
        };
        var summary = new ResultSummary { Title = "Intersect analysis" };

        var result = AnalysisResultPackage.CreateCompleted(
            "rp-2",
            summary,
            Array.Empty<ArtifactRef>(),
            Array.Empty<WorkspaceRef>(),
            provenance);

        result.Status.Should().Be(GeoprocessingWorkflowStatus.Completed);
        result.MapId.Should().BeNull();
        result.AppId.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Create)]
    public void AnalysisResultPackage_CreateFailed_PackageRefsAreNull()
    {
        var provenance = new ProvenanceRecord
        {
            Sources = [new ProvenanceSource { SourceId = "src-1" }],
            ProcessDefinitions = ["clip"]
        };
        var summary = new ResultSummary { Title = "Clip failed" };
        var errors = new[]
        {
            new GeoprocessingError
            {
                Kind = GeoprocessingErrorKind.ExecutionFailed,
                Message = "Execution failed"
            }
        };

        var result = AnalysisResultPackage.CreateFailed("rp-3", summary, errors, provenance);

        result.Status.Should().Be(GeoprocessingWorkflowStatus.Failed);
        result.MapId.Should().BeNull();
        result.AppId.Should().BeNull();
    }
}
