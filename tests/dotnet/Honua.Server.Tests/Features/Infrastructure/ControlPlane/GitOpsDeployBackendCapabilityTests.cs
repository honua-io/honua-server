// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class GitOpsDeployBackendCapabilityTests
{
    [UnitTest]
    public async Task GetCapabilitiesAsync_HandOffBackend_DoesNotClaimAutomaticRollback()
    {
        var backend = new AwsEcsGitOpsDeployBackend(
            NullLogger<AwsEcsGitOpsDeployBackend>.Instance);

        var capabilities = await backend.GetCapabilitiesAsync();

        capabilities.SupportsRollback.Should().BeFalse(
            "GitOps hand-off rollback requires out-of-band manual intervention");
    }
}
