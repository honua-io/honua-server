// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Admin;

// A publish proposal stays approvable while people work elsewhere in the catalog; only a change to
// the service it publishes into (including its access policy), that service's layers or its folder makes it need a fresh proposal.
public sealed class LayerPublicationScopeTests
{
    private static readonly LayerPublicationTarget Target = new("parks", "folder-parks");

    [UnitTest]
    public void Fingerprint_UnrelatedFolderServiceAndLayerAdded_IsUnchanged()
    {
        var before = Catalog();
        var after = before with
        {
            Revision = before.Revision + 3,
            Folders = [.. before.Folders, Folder("folder-other")],
            Services = [.. before.Services, Service("svc-roads", "roads")],
            Layers = [.. before.Layers, Layer("layer-roads", "svc-roads")],
        };

        LayerPublicationScope.Fingerprint(after, Target).Should().Be(LayerPublicationScope.Fingerprint(before, Target));
    }

    [UnitTest]
    public void Fingerprint_LayerAddedToTargetService_Changes()
    {
        var before = Catalog();
        var after = before with { Layers = [.. before.Layers, Layer("layer-parks-2", "svc-parks")] };

        LayerPublicationScope.Fingerprint(after, Target).Should().NotBe(LayerPublicationScope.Fingerprint(before, Target));
    }

    [UnitTest]
    public void Fingerprint_TargetServiceCreatedOrChanged_Changes()
    {
        var empty = Catalog() with { Services = [], Layers = [] };
        var created = Catalog();
        var moved = created with { Services = [Service("svc-parks", "parks") with { FolderId = "folder-other" }] };

        var fingerprints = new[] { empty, created, moved }.Select(graph => LayerPublicationScope.Fingerprint(graph, Target));

        fingerprints.Should().OnlyHaveUniqueItems();
    }

    [UnitTest]
    public void Fingerprint_TargetServiceRetitled_IsUnchanged()
    {
        var before = Catalog();
        var after = before with
        {
            Services = [Service("svc-parks", "parks") with { Metadata = new() { Id = "svc-parks", Name = "parks", Title = "City parks" } }],
        };

        LayerPublicationScope.Fingerprint(after, Target).Should().Be(LayerPublicationScope.Fingerprint(before, Target));
    }

    [UnitTest]
    public void Fingerprint_TargetServiceAccessPolicyChanged_Changes()
    {
        var before = Catalog();
        var after = before with
        {
            Services = [Service("svc-parks", "parks") with { AccessPolicy = new AccessPolicy { AllowAnonymous = true } }],
        };

        LayerPublicationScope.Fingerprint(after, Target).Should().NotBe(LayerPublicationScope.Fingerprint(before, Target));
    }

    [UnitTest]
    public void Fingerprint_TargetFolderDeleted_Changes()
    {
        var before = Catalog();
        var after = before with { Folders = [Folder("folder-parks") with { Deleted = true }] };

        LayerPublicationScope.Fingerprint(after, Target).Should().NotBe(LayerPublicationScope.Fingerprint(before, Target));
    }

    private static MetadataV2Graph Catalog() => new()
    {
        Revision = 7,
        Folders = [Folder("folder-parks")],
        Services = [Service("svc-parks", "parks")],
        Layers = [Layer("layer-parks", "svc-parks")],
    };

    private static MetadataV2Folder Folder(string id) => new() { Metadata = new() { Id = id, Name = id } };

    private static MetadataV2Service Service(string id, string name) => new() { Metadata = new() { Id = id, Name = name } };

    private static MetadataV2Layer Layer(string id, string serviceId)
        => new() { Metadata = new() { Id = id, Name = id }, ServiceId = serviceId };
}
