// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Authentication;
using Honua.Protocols.Ogc.Api.Features;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Protocols.OgcApi.UnitTests.Source.Features;

public sealed class CollectionsEditabilityTests
{
    [UnitTest]
    public async Task IsCollectionEditableAsync_EditableForEditor_ReturnsTrue()
    {
        var entry = BuildEntry(["Query", "Create"]);
        var context = BuildContext(role: "data-editor");

        var editable = await CollectionEditability.IsEditableAsync(context, entry, CancellationToken.None);

        editable.Should().BeTrue();
    }

    [UnitTest]
    public async Task IsCollectionEditableAsync_QueryOnlyForEditor_ReturnsFalse()
    {
        var entry = BuildEntry(["Query"]);
        var context = BuildContext(role: "data-editor");

        var editable = await CollectionEditability.IsEditableAsync(context, entry, CancellationToken.None);

        editable.Should().BeFalse();
    }

    [UnitTest]
    public async Task IsCollectionEditableAsync_EditableForReadOnlyCaller_ReturnsFalse()
    {
        var entry = BuildEntry(["Query", "Create"]);
        var context = BuildContext(role: "viewer");

        var editable = await CollectionEditability.IsEditableAsync(context, entry, CancellationToken.None);

        editable.Should().BeFalse();
    }

    [UnitTest]
    public void BuildCollectionKey_SeparatesEditableAndReadOnlyEntries()
    {
        var entry = BuildEntry(["Query", "Create"]);
        var snapshot = new MetadataV2GraphSnapshot(new MetadataV2Graph
        {
            Services = [entry.Service!],
            Resources = [entry.Resource],
            Publications = [entry.Publication]
        }, "etag-1", DateTimeOffset.UtcNow);
        var context = BuildContext(role: "viewer");

        var writableKey = CollectionsCacheHelper.BuildCollectionKey(snapshot, context, entry with { Editable = true });
        var readOnlyKey = CollectionsCacheHelper.BuildCollectionKey(snapshot, context, entry with { Editable = false });

        writableKey.Should().NotBe(readOnlyKey);
    }

    private static OgcCollectionCacheEntry BuildEntry(IReadOnlyList<string> capabilities)
    {
        var service = new MetadataV2Service
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "svc-1", Name = "parcels" },
            Protocols = [ServiceProtocols.OgcFeatures],
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
        };
        var resource = new MetadataV2Object
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "res-1", Name = "parcels" },
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
        };
        var publication = new MetadataV2Layer
        {
            Metadata = new MetadataV2ObjectMetadata { Id = "pub-1", Name = "parcels" },
            ServiceId = "svc-1",
            ResourceId = "res-1",
            Capabilities = [.. capabilities],
            Status = new MetadataV2Status { Lifecycle = MetadataV2LifecycleStatus.Active }
        };
        return new OgcCollectionCacheEntry(publication, service, resource);
    }

    private static DefaultHttpContext BuildContext(string role)
    {
        var services = new ServiceCollection()
            .AddSingleton<IConfiguration>(new ConfigurationBuilder().Build())
            .AddSingleton<IAccessPolicyEvaluator, AccessPolicyEvaluator>()
            .Configure<RbacOptions>(options => options.DataEditorRoles = ["data-editor"])
            .BuildServiceProvider();
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, role), new Claim(ClaimTypes.Role, role)], "Test");
        var context = new DefaultHttpContext
        {
            RequestServices = services,
            User = new ClaimsPrincipal(identity)
        };
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("honua.test");
        return context;
    }
}
