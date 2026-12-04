// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Authorization;
using Honua.Core.Features.Authorization.Abstractions;
using Honua.Core.Features.Authorization.Domain;
using Honua.TestKit.Attributes;
using Moq;

namespace Honua.Core.Tests.Features.Authorization;

public sealed class QueryGrantImpliedOperationsTests
{
    [UnitTheory]
    [InlineData("query")]
    [InlineData("read")]
    [InlineData("QUERY")]
    public void QueryGrant_SatisfiesMetadataOfTheSameLayer(string grant)
    {
        AuthorizationOperationExtensions.Satisfies(grant, AuthorizationOperation.Metadata).Should().BeTrue();
    }

    [UnitTheory]
    [InlineData(AuthorizationOperation.Insert)]
    [InlineData(AuthorizationOperation.Update)]
    [InlineData(AuthorizationOperation.Delete)]
    [InlineData(AuthorizationOperation.Export)]
    [InlineData(AuthorizationOperation.Admin)]
    [InlineData(AuthorizationOperation.Approve)]
    public void QueryGrant_ImpliesNoEditExportOrAdminOperation(AuthorizationOperation requested)
    {
        AuthorizationOperationExtensions.Satisfies("query", requested).Should().BeFalse();
        AuthorizationOperationExtensions.Satisfies("read", requested).Should().BeFalse();
    }

    [UnitTest]
    public void MetadataGrant_DoesNotImplyQuery()
    {
        AuthorizationOperationExtensions.Satisfies("metadata", AuthorizationOperation.Query).Should().BeFalse();
    }

    [UnitTest]
    public void LayerQueryGrant_ImpliesMetadataOfThatLayerOnly()
    {
        var resolver = new PermissionResolver(Mock.Of<IRoleStore>());
        var effective = new EffectivePermissions
        {
            UserId = "clerk",
            Roles = ["parcel-clerk"],
            Permissions = [new PermissionGrant { Service = "county", Layer = "parcels", Operation = "query" }],
        };

        resolver.Authorize(effective, "county", "parcels", AuthorizationOperation.Metadata)
            .IsAllowed.Should().BeTrue();
        resolver.Authorize(effective, "county", "roads", AuthorizationOperation.Metadata)
            .HasNoMatchingGrant.Should().BeTrue();
        resolver.Authorize(effective, "other", "parcels", AuthorizationOperation.Metadata)
            .HasNoMatchingGrant.Should().BeTrue();
    }
}
