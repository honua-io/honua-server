// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Ai.Protocols.Mcp.Tools;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.DependencyInjection;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class PublishResultMaterializerTests
{
    private static readonly PublishResultSource InlineResult = new()
    {
        JobId = "job-1",
        ResultPackageId = "package-1",
        Artifact = new ArtifactRef
        {
            ArtifactId = "artifact-1",
            Kind = ArtifactKind.FeatureLayer,
            Label = "Result",
            Uri = "inline:job-1/artifact-1",
        },
    };

    [UnitTest]
    [Operation(Operations.StudioLifecycle)]
    public void ImportCommand_DifferentApprovers_ShareOneLedgerScopeAndTable()
    {
        var first = PublishResultMaterializer.ImportCommand(ApproverContext("alice"), InlineResult, targetSrid: 4326);
        var second = PublishResultMaterializer.ImportCommand(ApproverContext("bob"), InlineResult, targetSrid: 4326);

        second.ActorId.Should().Be(first.ActorId, "the import receipt guarding the shared table must be found by every approver");
        second.TenantId.Should().Be(first.TenantId);
        second.IntentId.Should().Be(first.IntentId);
        second.Table.Should().Be(first.Table);
    }

    private static Microsoft.AspNetCore.Http.DefaultHttpContext ApproverContext(string approver)
        => McpTestFactory.AuthenticatedHttpContextWithServices(
            services => services.AddSingleton<ITenantContext>(new FixedTenantContext("tenant-a")),
            user: approver);

    private sealed class FixedTenantContext(string tenantId) : ITenantContext
    {
        public string? TenantId { get; } = tenantId;

        public TenantContextSource Source => TenantContextSource.Claim;

        public bool RequireTenantId(out string outTenantId, out string? reason)
        {
            outTenantId = TenantId!;
            reason = null;
            return true;
        }
    }
}
