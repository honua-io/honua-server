// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Admin.Domain;
using Honua.Core.Features.Security.Domain;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class SingleTransactionLayerPublishingTests
{
    [IntegrationTest]
    public async Task FindLayerAccessAsync_PublishedLayer_ReadsItsPolicyAndEnabledStatePerService()
    {
        var policy = new AccessPolicy { AllowedRoles = ["readers"], AllowedWriteRoles = ["editors"] };
        var (publisher, _) = CreatePublisher();
        var layerId = (await publisher.PublishLayerAsync(
            ConnectionString(), ParcelsRequest(policy: policy))).StorageLayerId;
        await publisher.LinkExistingLayerToServiceAsync(ConnectionString(), layerId, _otherServiceName, enabled: false);

        var published = await publisher.FindLayerAccessAsync(ConnectionString(), new(layerId, _serviceName));
        var disabled = await publisher.FindLayerAccessAsync(ConnectionString(), new(layerId, _otherServiceName));
        var notLinked = await publisher.FindLayerAccessAsync(ConnectionString(), new(layerId, $"{_serviceName}_new"));
        var missing = await publisher.FindLayerAccessAsync(ConnectionString(), new(int.MaxValue, _serviceName));

        published.Should().BeEquivalentTo(new PublishedLayerAccess { Enabled = true, AccessPolicy = policy });
        disabled.Should().BeEquivalentTo(new PublishedLayerAccess { Enabled = false, AccessPolicy = policy });
        notLinked.Should().BeEquivalentTo(
            new PublishedLayerAccess { Enabled = true, AccessPolicy = policy, IsPublishedOnlyByOtherServices = true });
        missing.Should().BeNull();
    }
}
