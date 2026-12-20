// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Server.Features.Admin;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using Xunit;

namespace Honua.Server.Tests.Features.Admin;

[Protocol(TestProtocols.Admin)]
[Operation(Operations.Metadata)]
public sealed class CatalogSearchTests
{
    [UnitTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    public void Execute_MixedCatalog_ReturnsAllFourGroupsWithTargetsAndCounts()
    {
        var snapshot = CreateCatalogSnapshot();
        var query = Parse("q=parks");

        var result = CatalogSearchService.Execute(snapshot, query, new CatalogSearchScope { TenantId = "tenant-a" });

        result.TotalCount.Should().Be(4);
        result.Folders.Items.Should().ContainSingle(item =>
            item.Id == "folder-parks" && item.Target == "/admin/folders/folder-parks");
        result.Services.Items.Should().ContainSingle(item =>
            item.Name == "parks_svc" && item.Target == "/admin/services/parks_svc" && item.FolderName == "parks");
        result.Layers.Items.Should().ContainSingle(item =>
            item.Name == "parks_layer" && item.Target == "/admin/services/parks_svc/layers/0");
        result.Styles.Items.Should().ContainSingle(item =>
            item.Id == "style-parks" && item.Target == "/ogc/styles/style-parks"
            && item.Encodings.Contains("gl-style"));
    }

    [UnitTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    public void Execute_NoMatches_ReturnsEmptyGroupsAndZeroTotal()
    {
        var result = CatalogSearchService.Execute(
            CreateCatalogSnapshot(), Parse("q=does-not-exist"), new CatalogSearchScope { TenantId = "tenant-a" });

        result.TotalCount.Should().Be(0);
        result.NextCursor.Should().BeNull();
        result.Folders.Items.Should().BeEmpty();
        result.Services.Items.Should().BeEmpty();
        result.Layers.Items.Should().BeEmpty();
        result.Styles.Items.Should().BeEmpty();
    }

    [UnitTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    public void Execute_OtherTenantAndDeletedFolders_AreExcludedFromItemsAndCounts()
    {
        var result = CatalogSearchService.Execute(
            CreateCatalogSnapshot(), Parse(string.Empty), new CatalogSearchScope { TenantId = "tenant-a" });

        result.Folders.Items.Select(item => item.Id).Should().Equal("folder-parks");
        result.Folders.Total.Should().Be(1);
        result.Services.Items.Select(item => item.Name).Should().Equal("parks_svc", "root_svc");
        result.Services.Total.Should().Be(2);
        result.Layers.Items.Select(item => item.Id).Should().Equal("pub-parks", "pub-root");
        result.Styles.Items.Select(item => item.Id).Should().Equal("style-parks", "style-root");
    }

    [UnitTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    public void Execute_MissingOrForeignFolder_IsDetectedByFolderGuard()
    {
        var snapshot = CreateCatalogSnapshot();

        ServiceCatalogPage.FolderIsMissing(snapshot, "folder-parks", "tenant-a").Should().BeFalse();
        ServiceCatalogPage.FolderIsMissing(snapshot, "folder-other", "tenant-a").Should().BeTrue();
        ServiceCatalogPage.FolderIsMissing(snapshot, "folder-deleted", "tenant-a").Should().BeTrue();
        ServiceCatalogPage.FolderIsMissing(snapshot, "missing", "tenant-a").Should().BeTrue();
    }

    [UnitTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    public void Execute_Pagination_ProducesStableNonOverlappingContinuation()
    {
        var snapshot = CreateCatalogSnapshot();
        var scope = new CatalogSearchScope { TenantId = "tenant-a" };

        var page1 = CatalogSearchService.Execute(snapshot, Parse("types=services&limit=1"), scope);
        page1.Services.Items.Select(item => item.Name).Should().Equal("parks_svc");
        page1.Services.HasMore.Should().BeTrue();
        page1.NextCursor.Should().NotBeNullOrEmpty();

        var page2 = CatalogSearchService.Execute(
            snapshot, Parse($"types=services&limit=1&cursor={page1.NextCursor}"), scope);
        page2.Services.Items.Select(item => item.Name).Should().Equal("root_svc");
        page2.Services.HasMore.Should().BeFalse();
        page2.NextCursor.Should().BeNull();
    }

    [UnitTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    public void Execute_RootFolderScope_IncludesOnlyUnfolderedServicesLayersAndStyles()
    {
        var result = CatalogSearchService.Execute(
            CreateCatalogSnapshot(), Parse("folderId=root"), new CatalogSearchScope { TenantId = "tenant-a" });

        result.Folders.Items.Should().BeEmpty();
        result.Services.Items.Select(item => item.Name).Should().Equal("root_svc");
        result.Layers.Items.Select(item => item.Id).Should().Equal("pub-root");
        result.Styles.Items.Select(item => item.Id).Should().Equal("style-root");
    }

    [UnitTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    public void Execute_EnvironmentAndTypeFilters_LimitGroupsAndScope()
    {
        var result = CatalogSearchService.Execute(
            CreateCatalogSnapshot(),
            Parse("environment=staging&types=folders,styles"),
            new CatalogSearchScope { TenantId = "tenant-a" });

        result.Services.Items.Should().BeEmpty();
        result.Layers.Items.Should().BeEmpty();
        result.Folders.Items.Select(item => item.Id).Should().Equal("folder-parks");
        result.Styles.Items.Select(item => item.Id).Should().Equal("style-parks");
    }

    [UnitTheory]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    [InlineData("types=bogus")]
    [InlineData("limit=0")]
    [InlineData("limit=101")]
    [InlineData("cursor=not-a-valid-cursor")]
    [InlineData("environment=bad%20namespace")]
    public void Parse_InvalidQuery_ReturnsFailure(string queryString)
    {
        var result = CatalogSearchQueryParser.Parse(BuildQuery(queryString));

        result.IsSuccess.Should().BeFalse();
        result.Error.Should().NotBeNullOrWhiteSpace();
    }

    [UnitTest]
    [Endpoint("GET /api/v1/admin/catalog/search")]
    public void Execute_BeyondMaxOffset_MarksTruncatedWithoutUnusableCursor()
    {
        var folders = Enumerable.Range(0, CatalogSearchLimits.MaxOffset + 5)
            .Select(index => new MetadataV2Folder
            {
                Metadata = Meta(new()
                {
                    Id = $"folder-{index:D5}",
                    Name = $"folder-{index:D5}",
                    Tenant = "tenant-a",
                    Namespace = "staging",
                }),
            })
            .ToArray();
        var snapshot = new MetadataV2GraphSnapshot(new MetadataV2Graph { Folders = folders }, "etag-max", DateTimeOffset.UtcNow);
        var cursor = CatalogSearchQueryParser.EncodeCursor(CatalogSearchLimits.MaxOffset);
        var query = Parse($"types=folders&limit=1&cursor={cursor}");

        var result = CatalogSearchService.Execute(snapshot, query, new CatalogSearchScope { TenantId = "tenant-a" });

        result.Folders.Items.Should().HaveCount(1);
        result.Folders.HasMore.Should().BeFalse();
        result.Folders.Truncated.Should().BeTrue();
        result.Folders.NextCursor.Should().BeNull();
        result.NextCursor.Should().BeNull();
    }

    private static CatalogSearchQuery Parse(string queryString)
    {
        var parsed = CatalogSearchQueryParser.Parse(BuildQuery(queryString));
        parsed.IsSuccess.Should().BeTrue(parsed.Error);
        return parsed.Query!;
    }

    private static QueryCollection BuildQuery(string queryString)
    {
        var map = new Dictionary<string, StringValues>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(queryString))
        {
            return new QueryCollection(map);
        }

        foreach (var pair in queryString.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            map[Uri.UnescapeDataString(parts[0])] = parts.Length == 2 ? Uri.UnescapeDataString(parts[1]) : string.Empty;
        }

        return new QueryCollection(map);
    }

    private static MetadataV2GraphSnapshot CreateCatalogSnapshot()
    {
        var graph = new MetadataV2Graph
        {
            Folders = CreateFolders(),
            Resources = CreateResources(),
            Services = CreateServices(),
            Publications = CreatePublications(),
        };
        return new MetadataV2GraphSnapshot(graph, "etag-1", DateTimeOffset.UtcNow);
    }

    private static MetadataV2Folder[] CreateFolders() =>
    [
        new() { Metadata = Meta(new() { Id = "folder-parks", Name = "parks", Tenant = "tenant-a", Namespace = "staging", Title = "Parks Folder" }) },
        new() { Metadata = Meta(new() { Id = "folder-deleted", Name = "old", Tenant = "tenant-a", Namespace = "staging" }), Deleted = true },
        new() { Metadata = Meta(new() { Id = "folder-other", Name = "secret", Tenant = "tenant-b", Namespace = "staging" }) },
    ];

    private static MetadataV2Object[] CreateResources() =>
    [
        new()
        {
            Metadata = Meta(new() { Id = "res-parks", Name = "parks_src", Tenant = "tenant-a", Namespace = "staging" }),
            StyleResourceIds = ["style-parks"],
        },
        new()
        {
            Metadata = Meta(new() { Id = "res-root", Name = "root_src", Tenant = "tenant-a", Namespace = "prod" }),
            StyleResourceIds = ["style-root"],
        },
        new()
        {
            Metadata = Meta(new() { Id = "res-other", Name = "secret_src", Tenant = "tenant-b", Namespace = "staging" }),
            StyleResourceIds = ["style-other"],
        },
        StyleResource(Meta(new() { Id = "style-parks", Name = "parks_style", Tenant = "tenant-a", Namespace = "staging", Title = "parks_style" })),
        StyleResource(Meta(new() { Id = "style-root", Name = "root_style", Tenant = "tenant-a", Namespace = "prod", Title = "root_style" })),
        StyleResource(Meta(new() { Id = "style-other", Name = "secret_style", Tenant = "tenant-b", Namespace = "staging", Title = "secret_style" })),
    ];

    private static MetadataV2Service[] CreateServices() =>
    [
        new()
        {
            Metadata = Meta(new() { Id = "svc-parks", Name = "parks_svc", Tenant = "tenant-a", Namespace = "staging", Title = "Parks Service" }),
            FolderId = "folder-parks",
            Protocols = ["ogc-api-features"],
        },
        new()
        {
            Metadata = Meta(new() { Id = "svc-root", Name = "root_svc", Tenant = "tenant-a", Namespace = "prod", Title = "Root Service" }),
            Protocols = ["featureserver"],
        },
        new()
        {
            Metadata = Meta(new() { Id = "svc-other", Name = "secret_svc", Tenant = "tenant-b", Namespace = "staging" }),
            FolderId = "folder-other",
            Protocols = ["ogc-api-features"],
        },
    ];

    private static MetadataV2Layer[] CreatePublications() =>
    [
        new()
        {
            Metadata = Meta(new() { Id = "pub-parks", Name = "parks_layer", Tenant = "tenant-a", Namespace = "staging", Title = "Parks Layer" }),
            ServiceId = "svc-parks",
            ResourceId = "res-parks",
            LayerIndex = 0,
        },
        new()
        {
            Metadata = Meta(new() { Id = "pub-root", Name = "root_layer", Tenant = "tenant-a", Namespace = "prod", Title = "Root Layer" }),
            ServiceId = "svc-root",
            ResourceId = "res-root",
            LayerIndex = 0,
        },
        new()
        {
            Metadata = Meta(new() { Id = "pub-other", Name = "secret_layer", Tenant = "tenant-b", Namespace = "staging" }),
            ServiceId = "svc-other",
            ResourceId = "res-other",
            LayerIndex = 0,
        },
    ];

    private static MetadataV2Object StyleResource(MetadataV2ObjectMetadata metadata) => new()
    {
        Metadata = metadata,
        Type = MetadataV2ObjectType.Style,
        Style = new MetadataV2ObjectStyle
        {
            Title = metadata.Title,
            Encodings = [new MetadataV2StyleEncoding { Encoding = "gl-style" }],
        },
    };

    private sealed record TestMeta
    {
        public required string Id { get; init; }

        public required string Name { get; init; }

        public required string Tenant { get; init; }

        public required string Namespace { get; init; }

        public string? Title { get; init; }
    }

    private static MetadataV2ObjectMetadata Meta(TestMeta spec) => new()
    {
        Id = spec.Id,
        Name = spec.Name,
        Tenant = spec.Tenant,
        Namespace = spec.Namespace,
        Title = spec.Title,
    };
}
