// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using FluentAssertions;
using Honua.Core.Features.Exports;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin;

public sealed partial class ExportEndpointTests
{
    private const string ArchiveScopeFilter = "name <> 'archive-read-scope-test'";

    [IntegrationTest]
    [Endpoint("GET /api/v1/exports/{exportId}/current.json")]
    [Endpoint("GET /api/v1/exports/{exportId}/{version}/{fileName}")]
    public async Task PublicationRead_LayerWithHiddenField_ServesVersionCapturedWithoutIt()
    {
        HideField(HiddenField);
        var published = await PublishAsync(IdentityField);

        foreach (var suffix in VersionReads(published.Version))
        {
            using var response = await _client.GetAsync($"{ExportRoute}/{suffix}");
            response.StatusCode.Should().Be(HttpStatusCode.OK, "the client follows the current.json redirect");
        }
    }

    [IntegrationTest]
    [Endpoint("GET /api/v1/exports/{exportId}/current.json")]
    [Endpoint("GET /api/v1/exports/{exportId}/{version}/{fileName}")]
    public async Task PublicationRead_PermanentFilterChangedAfterCapture_RefusesUntilRecaptured()
    {
        var before = await PublishAsync(IdentityField);
        _fixture.UpdateV2ResourceMetadata(
            WebAppFixture.TestLayerId, permanentFilter: new MetadataV2PermanentFilter { Expression = ArchiveScopeFilter });

        foreach (var suffix in VersionReads(before.Version))
        {
            using var refused = await _client.GetAsync($"{ExportRoute}/{suffix}");
            refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        var after = await PublishAsync(IdentityField);
        foreach (var suffix in VersionReads(after.Version))
        {
            using var served = await _client.GetAsync($"{ExportRoute}/{suffix}");
            served.StatusCode.Should().Be(HttpStatusCode.OK, "the client follows the current.json redirect");
        }

        using var earlier = await _client.GetAsync($"{ExportRoute}/{before.Version}/{_exportId}.pmtiles");
        earlier.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the earlier version was captured without the new filter");
    }

    private string[] VersionReads(string version)
        => ["current.json", $"{version}/{ExportCollectionDocument.FileName}", $"{version}/{_exportId}.pmtiles", $"{version}/{_exportId}.parquet"];
}
