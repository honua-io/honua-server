// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.AgentNotes;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using NSubstitute;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Capabilities;

[Collection("Database")]
[Protocol(TestProtocols.OgcApiFeatures)]
public sealed class AgentNoteHttpEndpointsTests
{
    private const string AdminPassword = "agent-note-http-test-admin-key";

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/agents")]
    public async Task CollectionAgentNote_PublicCollection_ReturnsValidNoteExcludingMaskedFields()
    {
        var maskSource = Substitute.For<IFieldMaskSource>();
        maskSource.ResolveAsync(Arg.Any<MetadataV2Object>(), Arg.Any<CancellationToken>())
            .Returns(ImmutableArray.Create("owner_ssn"));

        await using var fixture = CreateHost(new AccessPolicy { AllowAnonymous = true }, maskSource);
        await fixture.InitializeAsync();

        using var response = await fixture.Client.GetAsync("/ogc/features/collections/pub-parcels/agents");
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        response.Headers.CacheControl?.NoStore.Should().BeTrue("caller-scoped agent notes must not be cached across callers");

        var note = JsonSerializer.Deserialize(body, AgentNoteJsonContext.Default.AgentNoteDocument);
        note.Should().NotBeNull();
        AgentNoteValidator.Validate(note!).Should().BeEmpty();
        note!.Kind.Should().Be(AgentNoteConstants.LayerKind);
        note.LayerDetails!.Fields.Select(static f => f.Name).Should().Equal("objectid", "parcel_name");
        note.LayerDetails.Fields.Select(static f => f.Name).Should().NotContain(["owner_ssn", "hidden_internal"]);
        note.Caveats.Should().Contain(c => c.Contains("Field-level masking"));
        note.DeclaredCapabilities.Should().Contain("protocol:OgcFeatures");
        note.DeclaredCapabilities.Should().NotContain("protocol:Wfs20");
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/features/collections/{collectionId}/agents")]
    [SecurityTest]
    public async Task CollectionAgentNote_PrivateAndDisabledProtocolCollections_EnforceAccessBoundaries()
    {
        await using var fixture = CreateHost(new AccessPolicy { AllowAnonymous = false }, maskSource: null);
        await fixture.InitializeAsync();

        using var anonymousPrivate = await fixture.Client.GetAsync("/ogc/features/collections/pub-parcels/agents");
        anonymousPrivate.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        using var admin = fixture.CreateClient(c => c.DefaultRequestHeaders.Add("X-API-Key", AdminPassword));
        using var adminPrivate = await admin.GetAsync("/ogc/features/collections/pub-parcels/agents");
        adminPrivate.StatusCode.Should().Be(HttpStatusCode.OK);

        using var disabledProtocol = await admin.GetAsync("/ogc/features/collections/pub-disabled-ogc/agents");
        disabledProtocol.StatusCode.Should().Be(HttpStatusCode.NotFound);

        using var missing = await admin.GetAsync("/ogc/features/collections/does-not-exist/agents");
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Endpoint("GET /ogc/processes/processes/{processId}")]
    [Endpoint("GET /ogc/processes/processes/{processId}/agents")]
    public async Task ProcessAgentNote_PublishedProcess_IsLinkedFromDescriptionAndReturnsValidNote()
    {
        await using var fixture = CreateHost(new AccessPolicy { AllowAnonymous = true }, maskSource: null);
        await fixture.InitializeAsync();

        using var descResponse = await fixture.Client.GetAsync("/ogc/processes/processes/geometry.buffer");
        var descBody = await descResponse.Content.ReadAsStringAsync();
        descResponse.StatusCode.Should().Be(HttpStatusCode.OK, descBody);
        using var descDoc = JsonDocument.Parse(descBody);
        var links = descDoc.RootElement.GetProperty("links").EnumerateArray().ToArray();
        links.Should().Contain(link =>
            link.GetProperty("rel").GetString() == "describedby"
            && link.GetProperty("href").GetString()!.EndsWith("/ogc/processes/processes/geometry.buffer/agents", StringComparison.Ordinal));

        using var noteResponse = await fixture.Client.GetAsync("/ogc/processes/processes/geometry.buffer/agents");
        var noteBody = await noteResponse.Content.ReadAsStringAsync();
        noteResponse.StatusCode.Should().Be(HttpStatusCode.OK, noteBody);

        var note = JsonSerializer.Deserialize(noteBody, AgentNoteJsonContext.Default.AgentNoteDocument);
        note.Should().NotBeNull();
        AgentNoteValidator.Validate(note!).Should().BeEmpty();
        note!.Kind.Should().Be(AgentNoteConstants.OperationKind);
        note.Id.Should().Be("geometry.buffer");
        note.StableUrls.Metadata.Should().Be("/ogc/processes/processes/geometry.buffer/agents");
        note.StableUrls.McpResource.Should().Be("honua://operations/geometry/buffer/agents");

        using var unknown = await fixture.Client.GetAsync("/ogc/processes/processes/does.not.exist/agents");
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    private static WebAppFixture CreateHost(AccessPolicy policy, IFieldMaskSource? maskSource)
    {
        var graph = BuildTestGraph(policy);
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(new ValueTask<MetadataV2GraphSnapshot>(new MetadataV2GraphSnapshot(graph, "etag-1", DateTimeOffset.UtcNow)));

        var fixture = new WebAppFixture()
            .ConfigureWebHost(builder =>
            {
                builder.UseEnvironment("Test");
                builder.UseSetting("HONUA_DEV_AUTH", "false");
                builder.UseSetting("HONUA_ADMIN_PASSWORD", AdminPassword);
            })
            .ReplaceService<IMetadataV2GraphProvider>(graphProvider);

        if (maskSource is not null)
        {
            fixture.ReplaceService<IFieldMaskSource>(maskSource);
        }

        return fixture;
    }

    private static MetadataV2Graph BuildTestGraph(AccessPolicy policy)
    {
        var graph = new TestMetadataV2GraphBuilder()
            .AddService("svc-parcels", "parcels_svc",
                protocols: [MetadataV2ServiceProtocols.OgcFeatures, MetadataV2ServiceProtocols.FeatureServer, MetadataV2ServiceProtocols.Wfs20],
                accessPolicy: policy)
            .AddResource("res-parcels", "parcels",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                    new MetadataV2Field { Name = "parcel_name", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field { Name = "owner_ssn", Type = MetadataV2FieldType.String, Nullable = true },
                    new MetadataV2Field { Name = "hidden_internal", Type = MetadataV2FieldType.String, Nullable = true, Hidden = true },
                ],
                accessPolicy: policy)
            .AddStorageBinding("bind-parcels", "res-parcels", "parcels", storageLayerId: 1)
            .AddPublication("pub-parcels", "svc-parcels", "res-parcels", layerIndex: 0, storageBindingId: "bind-parcels")
            .AddPublication("pub-disabled-ogc", "svc-parcels", "res-parcels", layerIndex: 1, storageBindingId: "bind-parcels")
            .Build();
        return graph with
        {
            Publications = graph.Publications.Select(static pub => pub.Metadata.Id switch
            {
                "pub-parcels" => pub with { DisabledProtocols = [MetadataV2ServiceProtocols.Wfs20] },
                "pub-disabled-ogc" => pub with { DisabledProtocols = [MetadataV2ServiceProtocols.OgcFeatures] },
                _ => pub,
            }).ToArray(),
        };
    }
}
