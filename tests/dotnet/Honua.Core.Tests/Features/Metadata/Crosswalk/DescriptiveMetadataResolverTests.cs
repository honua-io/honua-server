// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Crosswalk;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Core.Tests.Features.Metadata.Crosswalk;

[Protocol(ProtocolNames.TestQuality)]
public sealed class DescriptiveMetadataResolverTests
{
    private static readonly MetadataV2ObjectMetadata Folder = new()
    {
        Id = "folder.parks",
        Name = "parks",
        Title = "Parks folder",
        License = "ODbL-1.0",
        Attribution = "Parks department",
        ContactPoint = new MetadataV2ContactPoint { Name = "Parks desk", Email = "parks@example.org" },
    };

    [UnitTheory]
    [InlineData("  Rivers 🌊\t\r\n")]
    [InlineData("\r\nMultiline\r\ntext  ")]
    [Operation(Operations.Metadata)]
    public void Resolve_DescriptionWithSurroundingWhitespace_PreservesText(string description)
    {
        var metadata = new MetadataV2ObjectMetadata { Id = "item", Name = "item", Description = description };
        var graph = CrosswalkFixtures.Graph(resource: metadata, service: metadata) with { Metadata = metadata };

        DescriptiveMetadataResolver.ForDataset(graph, new(graph.Resources[0], graph.Services[0]))
            .Description.Should().Be(description);
        DescriptiveMetadataResolver.ForService(graph, graph.Services[0]).Description.Should().Be(description);
        DescriptiveMetadataResolver.ForCapabilities(graph, graph.Services[0]).Description.Should().Be(description);
        DescriptiveMetadataResolver.ForCatalog(graph).Description.Should().Be(description);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t\r\n")]
    [Operation(Operations.Metadata)]
    public void ForDataset_BlankLayerDescription_FallsBackToVerbatimDatasetText(string? description)
    {
        const string datasetDescription = "  Dataset description\t\r\n";
        var graph = CrosswalkFixtures.Graph(resource: new MetadataV2ObjectMetadata
        {
            Id = "dataset",
            Name = "dataset",
            Description = datasetDescription,
        });
        var layer = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "layer", Name = "layer", Description = description },
        };

        DescriptiveMetadataResolver.ForDataset(graph, new(graph.Resources[0], graph.Services[0], layer))
            .Description.Should().Be(datasetDescription);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForDataset_LayerDescription_OverridesDatasetVerbatim()
    {
        var graph = CrosswalkFixtures.Graph(resource: CrosswalkFixtures.FullDataset);
        const string description = "  Layer description\t\r\n";
        var layer = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "layer", Name = "layer", Description = description },
        };

        DescriptiveMetadataResolver.ForDataset(graph, new(graph.Resources[0], graph.Services[0], layer))
            .Description.Should().Be(description);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForDataset_GovernanceUnsetOnDatasetAndService_FallsBackToFolder()
    {
        var graph = CrosswalkFixtures.Graph(folder: Folder);

        var record = DescriptiveMetadataResolver.ForDataset(graph, new(graph.Resources[0], graph.Services[0]));

        record.License.Should().Be("ODbL-1.0");
        record.Attribution.Should().Be("Parks department");
        record.Contacts.Should().ContainSingle().Which.Email.Should().Be("parks@example.org");
        record.AccessConstraints.Should().StartWith("License: ODbL-1.0");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForDataset_ServiceSetsLicense_ServiceWinsOverFolder()
    {
        var graph = CrosswalkFixtures.Graph(
            service: new MetadataV2ObjectMetadata { Id = "service.parks", Name = "parks-service", License = "CC0-1.0" },
            folder: Folder);

        var record = DescriptiveMetadataResolver.ForDataset(graph, new(graph.Resources[0], graph.Services[0]));

        record.License.Should().Be("CC0-1.0");
        record.Attribution.Should().Be("Parks department");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForDataset_LicenseLinkOnDataset_BlocksLicenseInheritance()
    {
        var graph = CrosswalkFixtures.Graph(
            resource: new MetadataV2ObjectMetadata
            {
                Id = "dataset.trails",
                Name = "trails",
                Links = [new MetadataV2Link { Rel = "license", Href = "https://example.org/terms" }],
            },
            folder: Folder);

        var record = DescriptiveMetadataResolver.ForDataset(graph, new(graph.Resources[0], graph.Services[0]));

        record.License.Should().BeNull();
        record.MetadataLink("license").Should().Be("https://example.org/terms");
        record.Attribution.Should().Be("Parks department");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForDataset_PublisherOnServiceOnly_IsNotInherited()
    {
        var graph = CrosswalkFixtures.Graph(
            service: new MetadataV2ObjectMetadata { Id = "service.parks", Name = "parks-service", Publisher = "Hosting team" });

        DescriptiveMetadataResolver.ForDataset(graph, new(graph.Resources[0], graph.Services[0])).Publisher.Should().BeNull();
        DescriptiveMetadataResolver.ForService(graph, graph.Services[0]).Publisher.Should().Be("Hosting team");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForDataset_Keywords_AreTrimmedAndDeduplicated()
    {
        var graph = CrosswalkFixtures.Graph(
            resource: new MetadataV2ObjectMetadata { Id = "dataset.trails", Name = "trails", Keywords = [" coastal ", "", "COASTAL", "survey"] });

        DescriptiveMetadataResolver.ForDataset(graph, new(graph.Resources[0], graph.Services[0])).Keywords
            .Should().Equal("coastal", "survey");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForDataset_DescriptiveFields_AreNotInherited()
    {
        var graph = CrosswalkFixtures.Graph(folder: Folder with { Description = "Folder text", Keywords = ["folder"] });

        var record = DescriptiveMetadataResolver.ForDataset(graph, new(graph.Resources[0], graph.Services[0]));

        record.Title.Should().Be("trails");
        record.Description.Should().BeNull();
        record.Keywords.Should().BeEmpty();
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForDataset_LayerOverridesTitle_KeepsDatasetKeywords()
    {
        var graph = CrosswalkFixtures.Graph(resource: CrosswalkFixtures.FullDataset);
        var layer = new MetadataV2Layer { Metadata = new MetadataV2ObjectMetadata { Id = "layer.trails", Name = "trails", Title = "Trails (public)" } };

        var record = DescriptiveMetadataResolver.ForDataset(graph, new(graph.Resources[0], graph.Services[0], layer));

        record.Title.Should().Be("Trails (public)");
        record.Keywords.Should().Equal("trails", "recreation");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForDataset_PublicationTitleOverride_NamesTheLayer()
    {
        var graph = CrosswalkFixtures.Graph(resource: CrosswalkFixtures.FullDataset);
        var layer = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "layer.trails", Name = "trails", Title = "Trails (public)" },
            TitleOverride = " Trail network ",
        };

        var record = DescriptiveMetadataResolver.ForDataset(graph, new(graph.Resources[0], graph.Services[0], layer));

        record.Title.Should().Be("Trail network");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForDataset_GeographicLayer_CarriesExtentAndSupportedCrs()
    {
        var graph = CrosswalkFixtures.Graph();

        var record = DescriptiveMetadataResolver.ForDataset(graph, new(graph.Resources[0], graph.Services[0]));

        record.Extent!.West.Should().Be(-123.5);
        record.Crs.Should().Equal("EPSG:4326", "EPSG:26910");
        record.TemporalExtent!.Start.Should().NotBeNull();
        record.MetadataDate.Should().Be(CrosswalkFixtures.Updated);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForDataset_DatasetEditedAfterPublication_MetadataDateIsTheEdit()
    {
        var published = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var edited = published.AddDays(30);
        var graph = CrosswalkFixtures.Graph(resource: CrosswalkFixtures.FullDataset with { UpdatedAt = edited });
        var layer = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "layer.trails", Name = "0", CreatedAt = published, UpdatedAt = published },
        };

        var record = DescriptiveMetadataResolver.ForDataset(graph, new(graph.Resources[0], graph.Services[0], layer));

        record.MetadataDate.Should().Be(edited);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForDataset_GovernanceParentEditedLater_MetadataDateIsTheParentEdit()
    {
        var published = new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var folderEdited = published.AddDays(10);
        var environmentEdited = published.AddDays(20);
        var graph = CrosswalkFixtures.Graph(
            resource: CrosswalkFixtures.FullDataset with { UpdatedAt = published },
            service: new MetadataV2ObjectMetadata { Id = "service.parks", Name = "parks", CreatedAt = published },
            folder: Folder with { UpdatedAt = folderEdited });

        DescriptiveMetadataResolver.ForDataset(graph, new(graph.Resources[0], graph.Services[0])).MetadataDate
            .Should().Be(folderEdited);
        DescriptiveMetadataResolver.ForService(graph, graph.Services[0]).MetadataDate.Should().Be(folderEdited);

        var environmentEdit = graph with { Metadata = graph.Metadata with { UpdatedAt = environmentEdited } };
        DescriptiveMetadataResolver.ForDataset(environmentEdit, new(environmentEdit.Resources[0], environmentEdit.Services[0])).MetadataDate
            .Should().Be(environmentEdited);
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForDataset_TimeFieldHidden_DoesNotDescribeItsSpan()
    {
        var graph = CrosswalkFixtures.Graph();
        var resource = graph.Resources[0] with
        {
            SchemaFields = [new MetadataV2Field { Name = "observed_at", Type = MetadataV2FieldType.DateTime, Hidden = true }],
            Temporal = new MetadataV2ObjectTemporal
            {
                StartTimeField = "observed_at",
                Extent = new MetadataV2TimeRange { Start = CrosswalkFixtures.Updated, End = CrosswalkFixtures.Updated },
            },
        };

        DescriptiveMetadataResolver.ForDataset(graph, new(resource, graph.Services[0])).TemporalExtent.Should().BeNull();
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForService_NoTitle_KeepsPublicNameAndInheritsGovernance()
    {
        var graph = CrosswalkFixtures.Graph(folder: Folder);

        var record = DescriptiveMetadataResolver.ForService(graph, graph.Services[0]);

        record.Kind.Should().Be(DescribedItemKind.Service);
        record.Title.Should().Be("parks-service");
        record.License.Should().Be("ODbL-1.0");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForCapabilities_NoTitle_UsesFolderTitle()
    {
        var graph = CrosswalkFixtures.Graph(folder: Folder);

        DescriptiveMetadataResolver.ForCapabilities(graph, graph.Services[0]).Title.Should().Be("Parks folder");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForService_NothingTitled_UsesPublicName()
    {
        var graph = CrosswalkFixtures.Graph();

        DescriptiveMetadataResolver.ForService(graph, graph.Services[0]).Title.Should().Be("parks-service");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void ForCatalog_UsesEnvironmentMetadata()
    {
        var graph = CrosswalkFixtures.Graph() with { Metadata = new MetadataV2ObjectMetadata { Id = "graph", Name = "graph", Fees = "Free of charge" } };

        var record = DescriptiveMetadataResolver.ForCatalog(graph);

        record.Title.Should().Be("county");
        record.Fees.Should().Be("Free of charge");
        record.AccessConstraints.Should().BeEmpty();
    }
}
