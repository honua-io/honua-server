// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Net;
using System.Xml.Linq;
using FluentAssertions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Helpers;
using MetadataV2ServiceProtocols = Honua.Core.Features.Metadata.Domain.V2.ServiceProtocols;

namespace Honua.Server.Tests.Features.Protocols.Ogc.Classic.Wfs20;

public sealed partial class Wfs20EndpointsTests
{
    [IntegrationTest]
    [Operation(Operations.Metadata)]
    [Operation(Operations.ErrorHandling)]
    [Endpoint("GET /wfs")]
    [InterfaceOperation(TestProtocols.Wfs20, "GetCapabilities")]
    public async Task Wfs_GetCapabilities_UpdateSequenceReflectsCatalogRevisionChanges()
    {
        var provider = new MutableRevisionMetadataProvider(
            BuildUpdateSequenceSnapshot(revision: 1, includeSecondLayer: false));
        await using var fixture = new WebAppFixture()
            .WithTestLicense(HonuaEdition.Pro)
            .ReplaceService<IMetadataV2GraphProvider>(provider)
            .ShareSchemaWith(_fixture);
        await fixture.InitializeAsync();

        var initialXml = await GetCapabilitiesOkAsync(fixture, "/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0");
        var initialSeq = ReadUpdateSequence(initialXml);
        initialSeq.Should().Be("1");
        initialXml.Should().Contain("update_seq_a").And.NotContain("update_seq_b");

        var currentResponse = await fixture.Client.GetAsync(
            $"/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0&UPDATESEQUENCE={initialSeq}");
        var currentBody = await currentResponse.Content.ReadAsStringAsync();
        currentResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest, currentBody);
        currentBody.Should().Contain("exceptionCode=\"CurrentUpdateSequence\"");

        provider.SetSnapshot(BuildUpdateSequenceSnapshot(revision: 2, includeSecondLayer: true));

        var updatedXml = await GetCapabilitiesOkAsync(
            fixture,
            $"/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0&UPDATESEQUENCE={initialSeq}");
        var updatedSeq = ReadUpdateSequence(updatedXml);
        updatedSeq.Should().Be("2");
        updatedXml.Should().Contain("update_seq_a").And.Contain("update_seq_b");

        provider.SetSnapshot(BuildUpdateSequenceSnapshot(revision: 3, includeSecondLayer: false));

        var removedXml = await GetCapabilitiesOkAsync(
            fixture,
            $"/wfs?SERVICE=WFS&REQUEST=GetCapabilities&VERSION=2.0.0&UPDATESEQUENCE={updatedSeq}");
        ReadUpdateSequence(removedXml).Should().Be("3");
        removedXml.Should().Contain("update_seq_a").And.NotContain("update_seq_b");
    }

    private static async Task<string> GetCapabilitiesOkAsync(WebAppFixture fixture, string url)
    {
        var response = await fixture.Client.GetAsync(url);
        var content = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, content);
        return content;
    }

    private static string ReadUpdateSequence(string capabilitiesXml)
    {
        var value = XDocument.Parse(capabilitiesXml).Root?.Attribute("updateSequence")?.Value;
        value.Should().NotBeNullOrWhiteSpace(capabilitiesXml);
        return value!;
    }

    private static MetadataV2GraphSnapshot BuildUpdateSequenceSnapshot(long revision, bool includeSecondLayer)
    {
        var builder = new TestMetadataV2GraphBuilder()
            .AddService("svc-update-seq", "updateseq", protocols: [MetadataV2ServiceProtocols.Wfs20]);
        AddUpdateSequenceLayer(builder, "a", 101);
        if (includeSecondLayer)
        {
            AddUpdateSequenceLayer(builder, "b", 102);
        }

        var graph = builder.Build() with { Revision = revision };
        return new MetadataV2GraphSnapshot(graph, $"\"rev-{revision}\"", DateTimeOffset.UtcNow);
    }

    private static void AddUpdateSequenceLayer(TestMetadataV2GraphBuilder builder, string suffix, int layerId)
    {
        var resourceId = $"res-update-seq-{suffix}";
        var bindingId = $"binding-update-seq-{suffix}";
        builder
            .AddResource(
                resourceId,
                $"update_seq_{suffix}",
                MetadataV2ObjectType.FeatureDataset,
                fields:
                [
                    new MetadataV2Field { Name = "objectid", Type = MetadataV2FieldType.Integer, Nullable = false },
                    new MetadataV2Field { Name = "shape", Type = MetadataV2FieldType.Geometry, Nullable = false }
                ])
            .AddStorageBinding(bindingId, resourceId, $"update_seq_{suffix}", storageLayerId: layerId)
            .AddPublication(
                $"pub-update-seq-{suffix}",
                "svc-update-seq",
                resourceId,
                layerIndex: layerId,
                storageBindingId: bindingId,
                serviceLocalId: $"update_seq_{suffix}",
                publicationType: MetadataV2LayerType.WfsFeatureType);
    }

    private sealed class MutableRevisionMetadataProvider(MetadataV2GraphSnapshot initial) : IMetadataV2GraphProvider
    {
        private MetadataV2GraphSnapshot _current = initial;

        public void SetSnapshot(MetadataV2GraphSnapshot snapshot) => _current = snapshot;

        public ValueTask<MetadataV2GraphSnapshot> GetCurrentAsync(CancellationToken cancellationToken = default)
            => ValueTask.FromResult(_current);

        public ValueTask<MetadataV2GraphSnapshot?> GetByRevisionAsync(long revision, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<MetadataV2GraphSnapshot?>(_current.Revision == revision ? _current : null);
    }
}
