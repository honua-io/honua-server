// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Deployment.Abstractions;
using Honua.Core.Features.Deployment.Domain;
using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Publishing.Abstractions;
using Honua.Core.Features.Publishing.Domain;
using Honua.Geoprocessing;
using Honua.Ai.Protocols.Mcp;
using Honua.Ai.Protocols.Mcp.Resources;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Mcp;

[Protocol(TestProtocols.Mcp)]
public sealed class McpPromotionResourceTests
{
    private static readonly DateTimeOffset PublishedAt =
        DateTimeOffset.Parse("2026-04-18T10:00:00Z", CultureInfo.InvariantCulture);
    private static readonly DateTimeOffset UpdatedAt =
        DateTimeOffset.Parse("2026-04-18T12:00:00Z", CultureInfo.InvariantCulture);

    private readonly IGeoprocessingJobService _jobService = Substitute.For<IGeoprocessingJobService>();
    private readonly IPublishedServiceStore _services = Substitute.For<IPublishedServiceStore>();
    private readonly IDeploymentStore _deployments = Substitute.For<IDeploymentStore>();

    // ------------------------------------------------------------------
    // PublishedServiceResource
    // ------------------------------------------------------------------

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://published-services/{serviceId}")]
    public async Task PublishedServiceResource_Read_SerializesRecordAndProvenance()
    {
        var service = BuildPublishedService("svc-1", intentId: "intent-1", sourceId: "pkg-7");
        _services.FindByPublicIdAsync("svc-1", Arg.Any<CancellationToken>()).Returns(service);
        _deployments.ListBySourceAsync(DeploymentSourceKind.PublishedService, "svc-1", Arg.Any<CancellationToken>())
            .Returns([BuildDeployment("dep-1", DeploymentSource.FromPublishedService("svc-1"))]);

        var resource = BuildPublishedServiceResource();
        var result = await resource.ReadAsync(
            McpTestFactory.AuthenticatedHttpContext(),
            "honua://published-services/svc-1",
            CancellationToken.None);

        var body = McpTestFactory.ParseJson(result.Contents[0].Text);
        result.Contents[0].Uri.Should().Be("honua://published-services/svc-1");
        body.GetProperty("serviceId").GetString().Should().Be("svc-1");
        body.GetProperty("resourceUri").GetString().Should().Be("honua://published-services/svc-1");
        body.GetProperty("status").GetString().Should().Be("Active");
        body.GetProperty("targetKind").GetString().Should().Be("FeatureService");
        body.GetProperty("etag").GetString().Should().StartWith("W/\"");
        body.GetProperty("deploymentCount").GetInt32().Should().Be(1);
        body.GetProperty("deploymentResourceUris")[0].GetString()
            .Should().Be("honua://deployments/dep-1");
        var provenance = body.GetProperty("provenance");
        provenance.GetProperty("originatingIntentId").GetString().Should().Be("intent-1");
        provenance.GetProperty("resultPackageId").GetString().Should().Be("pkg-7");
        provenance.TryGetProperty("parentDeploymentResourceUri", out _).Should().BeFalse();
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://published-services/{serviceId}")]
    public async Task PublishedServiceResource_Read_ProvenanceUsesRecordSourceNotIntentLookup()
    {
        // Intent rows are planning artifacts and can be cleaned up independently
        // of the published service; `SourceKind`/`SourceId` are persisted on the
        // canonical service record itself, so the result-package edge must come
        // from there rather than a best-effort intent lookup.
        var service = BuildPublishedService(
            "svc-from-record",
            intentId: "intent-missing",
            sourceId: "pkg-from-record");
        _services.FindByPublicIdAsync("svc-from-record", Arg.Any<CancellationToken>()).Returns(service);
        _deployments.ListBySourceAsync(DeploymentSourceKind.PublishedService, "svc-from-record", Arg.Any<CancellationToken>())
            .Returns([]);

        var resource = BuildPublishedServiceResource();
        var result = await resource.ReadAsync(
            McpTestFactory.AuthenticatedHttpContext(),
            "honua://published-services/svc-from-record",
            CancellationToken.None);

        var body = McpTestFactory.ParseJson(result.Contents[0].Text);
        var provenance = body.GetProperty("provenance");
        provenance.GetProperty("originatingIntentId").GetString().Should().Be("intent-missing");
        provenance.GetProperty("resultPackageId").GetString().Should().Be("pkg-from-record");
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://published-services/{serviceId}")]
    public async Task PublishedServiceResource_Read_NonResultPackageSourceOmitsResultPackageEdge()
    {
        // Services published from a workspace/layer/dataset source do not have a
        // result-package edge; the provenance should surface the originating
        // intent but leave `resultPackageId` null.
        var service = BuildPublishedService(
            "svc-workspace",
            sourceKind: PublishSourceKind.WorkspaceArtifact,
            sourceId: "ws-42");
        _services.FindByPublicIdAsync("svc-workspace", Arg.Any<CancellationToken>()).Returns(service);
        _deployments.ListBySourceAsync(DeploymentSourceKind.PublishedService, "svc-workspace", Arg.Any<CancellationToken>())
            .Returns([]);

        var resource = BuildPublishedServiceResource();
        var result = await resource.ReadAsync(
            McpTestFactory.AuthenticatedHttpContext(),
            "honua://published-services/svc-workspace",
            CancellationToken.None);

        var body = McpTestFactory.ParseJson(result.Contents[0].Text);
        var provenance = body.GetProperty("provenance");
        provenance.TryGetProperty("resultPackageId", out _).Should().BeFalse(
            "non-result-package sources have no result-package edge to expose.");
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://published-services/{serviceId}")]
    public async Task PublishedServiceResource_Read_ExposesAllActiveDeploymentsSortedStably()
    {
        var service = BuildPublishedService("svc-multi");
        _services.FindByPublicIdAsync("svc-multi", Arg.Any<CancellationToken>()).Returns(service);
        // Return in reverse alphabetical order to verify sort is applied.
        _deployments.ListBySourceAsync(DeploymentSourceKind.PublishedService, "svc-multi", Arg.Any<CancellationToken>())
            .Returns(
            [
                BuildDeployment("dep-z", DeploymentSource.FromPublishedService("svc-multi")),
                BuildDeployment("dep-a", DeploymentSource.FromPublishedService("svc-multi"))
            ]);

        var resource = BuildPublishedServiceResource();
        var result = await resource.ReadAsync(
            McpTestFactory.AuthenticatedHttpContext(),
            "honua://published-services/svc-multi",
            CancellationToken.None);

        var body = McpTestFactory.ParseJson(result.Contents[0].Text);
        body.GetProperty("deploymentCount").GetInt32().Should().Be(2);
        var uris = body.GetProperty("deploymentResourceUris").EnumerateArray()
            .Select(e => e.GetString())
            .ToArray();
        uris.Should().Equal("honua://deployments/dep-a", "honua://deployments/dep-z");
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://published-services/{serviceId}")]
    public async Task PublishedServiceResource_Read_ExcludesNonPublishedDeployments()
    {
        var service = BuildPublishedService("svc-mix");
        _services.FindByPublicIdAsync("svc-mix", Arg.Any<CancellationToken>()).Returns(service);
        _deployments.ListBySourceAsync(DeploymentSourceKind.PublishedService, "svc-mix", Arg.Any<CancellationToken>())
            .Returns(
            [
                BuildDeployment("dep-retired", DeploymentSource.FromPublishedService("svc-mix"), status: DeploymentStatus.Retired),
                BuildDeployment("dep-active", DeploymentSource.FromPublishedService("svc-mix")),
                BuildDeployment("dep-superseded", DeploymentSource.FromPublishedService("svc-mix"), status: DeploymentStatus.Superseded),
                BuildDeployment("dep-failed", DeploymentSource.FromPublishedService("svc-mix"), status: DeploymentStatus.Failed),
                BuildDeployment("dep-cancelled", DeploymentSource.FromPublishedService("svc-mix"), status: DeploymentStatus.Cancelled),
                BuildDeployment("dep-draft", DeploymentSource.FromPublishedService("svc-mix"), status: DeploymentStatus.Draft)
            ]);

        var resource = BuildPublishedServiceResource();
        var result = await resource.ReadAsync(
            McpTestFactory.AuthenticatedHttpContext(),
            "honua://published-services/svc-mix",
            CancellationToken.None);

        var body = McpTestFactory.ParseJson(result.Contents[0].Text);
        body.GetProperty("deploymentCount").GetInt32().Should().Be(1);
        body.GetProperty("deploymentResourceUris")[0].GetString()
            .Should().Be("honua://deployments/dep-active");
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://published-services/{serviceId}")]
    public async Task PublishedServiceResource_MissingRecord_ThrowsNotFound()
    {
        _services.FindByPublicIdAsync("missing", Arg.Any<CancellationToken>()).Returns((PublishedServiceRecord?)null);

        var resource = BuildPublishedServiceResource();
        var act = async () => await resource.ReadAsync(
            McpTestFactory.AuthenticatedHttpContext(),
            "honua://published-services/missing",
            CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://published-services/{serviceId}")]
    public async Task PublishedServiceResource_AuthenticatedButUnauthorized_ThrowsPermissionDenied()
    {
        _jobService
            .When(s => s.EnsureCallerAuthorizedAsync(
                Arg.Any<ClaimsPrincipal>(),
                OperatorResourceType.PublishedService,
                OperatorOperation.Read,
                Arg.Any<CancellationToken>()))
            .Do(_ => throw new GeoprocessingAuthorizationException(requiresAuthentication: false));

        var resource = BuildPublishedServiceResource();
        var act = async () => await resource.ReadAsync(
            McpTestFactory.AuthenticatedHttpContext(),
            "honua://published-services/svc-1",
            CancellationToken.None);

        (await act.Should().ThrowAsync<GeoprocessingAuthorizationException>())
            .Which.RequiresAuthentication.Should().BeFalse();
        await _services.DidNotReceiveWithAnyArgs().FindByPublicIdAsync(default!, default);
    }

    [UnitTest]
    public void PublishedServiceResource_CanHandle_MatchesOnlyBareServiceUris()
    {
        var resource = BuildPublishedServiceResource();

        resource.CanHandle("honua://published-services/svc-1").Should().BeTrue();
        resource.CanHandle("honua://published-services/").Should().BeFalse();
        resource.CanHandle("honua://published-services/svc-1/sub").Should().BeFalse();
        resource.CanHandle("honua://published-services").Should().BeFalse();
    }

    // ------------------------------------------------------------------
    // DeploymentResource
    // ------------------------------------------------------------------

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://deployments/{deploymentId}")]
    public async Task DeploymentResource_Read_SerializesRecordAndTransitionAudit()
    {
        var deployment = BuildDeployment(
            "dep-1",
            DeploymentSource.FromPublishedService("svc-1"),
            transitions:
            [
                new DeploymentTransition
                {
                    From = DeploymentStatus.Draft,
                    To = DeploymentStatus.Provisioning,
                    At = PublishedAt
                },
                new DeploymentTransition
                {
                    From = DeploymentStatus.Provisioning,
                    To = DeploymentStatus.Active,
                    At = UpdatedAt,
                    RolloutState = RolloutState.Promoted
                }
            ]);
        _deployments.GetAsync("dep-1", Arg.Any<CancellationToken>()).Returns(deployment);

        var resource = BuildDeploymentResource();
        var result = await resource.ReadAsync(
            AdminAuthorizedHttpContext(),
            "honua://deployments/dep-1",
            CancellationToken.None);

        var body = McpTestFactory.ParseJson(result.Contents[0].Text);
        body.GetProperty("deploymentId").GetString().Should().Be("dep-1");
        body.GetProperty("sourceKind").GetString().Should().Be("PublishedService");
        body.GetProperty("sourceResourceUri").GetString().Should().Be("honua://published-services/svc-1");
        body.GetProperty("transitions").GetArrayLength().Should().Be(2);
        body.GetProperty("transitions")[1].GetProperty("to").GetString().Should().Be("Active");
        body.GetProperty("transitions")[1].GetProperty("rolloutState").GetString().Should().Be("Promoted");
        body.GetProperty("provenance").GetProperty("publishedServiceResourceUri").GetString()
            .Should().Be("honua://published-services/svc-1");
        body.GetProperty("etag").GetString().Should().StartWith("W/\"");
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://deployments/{deploymentId}")]
    public async Task DeploymentResource_MissingRecord_ThrowsNotFound()
    {
        _deployments.GetAsync("missing", Arg.Any<CancellationToken>()).Returns((Deployment?)null);

        var resource = BuildDeploymentResource();
        var act = async () => await resource.ReadAsync(
            AdminAuthorizedHttpContext(),
            "honua://deployments/missing",
            CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingNotFoundException>();
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://deployments/{deploymentId}")]
    public async Task DeploymentResource_NonAdminCaller_ThrowsForbiddenWithoutReadingStore()
    {
        var resource = BuildDeploymentResource();
        var act = async () => await resource.ReadAsync(
            McpTestFactory.AuthenticatedHttpContext(),
            "honua://deployments/dep-1",
            CancellationToken.None);

        var exception = await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        exception.Which.RequiresAuthentication.Should().BeFalse();
        await _deployments.DidNotReceiveWithAnyArgs().GetAsync(default!, default);
    }

    [UnitTest]
    public void DeploymentResource_CanHandle_MatchesOnlyBareDeploymentUris()
    {
        var resource = BuildDeploymentResource();

        resource.CanHandle("honua://deployments/dep-1").Should().BeTrue();
        resource.CanHandle("honua://deployments/").Should().BeFalse();
        resource.CanHandle("honua://deployments/dep-1/transitions").Should().BeFalse();
        resource.CanHandle("honua://deployments").Should().BeFalse();
    }

    // ------------------------------------------------------------------
    // PromotionSurfaceIndexResource
    // ------------------------------------------------------------------

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://published-services")]
    public async Task PromotionIndex_PublishedServices_EmitsCappedListWithTruncatedFlag()
    {
        var records = Enumerable.Range(0, 3)
            .Select(i => BuildPublishedService($"svc-{i}", intentId: $"intent-{i}"))
            .ToList();
        _services.ListActiveAsync(Arg.Any<CancellationToken>()).Returns(records);

        var resource = new PromotionSurfaceIndexResource(
            _services, _deployments, _jobService,
            NullLogger<PromotionSurfaceIndexResource>.Instance, pageSize: 2);

        var result = await resource.ReadAsync(
            McpTestFactory.AuthenticatedHttpContext(),
            "honua://published-services",
            CancellationToken.None);

        var body = McpTestFactory.ParseJson(result.Contents[0].Text);
        body.GetProperty("count").GetInt32().Should().Be(2);
        body.GetProperty("totalCount").GetInt32().Should().Be(3);
        body.GetProperty("omittedCount").GetInt32().Should().Be(1);
        body.GetProperty("note").GetString().Should().Contain("2 of 3");
        body.GetProperty("truncated").GetBoolean().Should().BeTrue();
        body.GetProperty("items").GetArrayLength().Should().Be(2);
        body.GetProperty("items")[0].GetProperty("resourceUri").GetString()
            .Should().Be("honua://published-services/svc-0");
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://published-services")]
    public async Task PromotionIndex_PublishedServices_TruncatesAfterStableOrder()
    {
        // Return records in reverse id order; the truncated prefix must be the
        // alphabetic prefix so cursorless responses are stable regardless of
        // backing-store iteration order.
        _services.ListActiveAsync(Arg.Any<CancellationToken>()).Returns(
        [
            BuildPublishedService("svc-d"),
            BuildPublishedService("svc-c"),
            BuildPublishedService("svc-b"),
            BuildPublishedService("svc-a")
        ]);

        var resource = new PromotionSurfaceIndexResource(
            _services, _deployments, _jobService,
            NullLogger<PromotionSurfaceIndexResource>.Instance, pageSize: 2);

        var result = await resource.ReadAsync(
            McpTestFactory.AuthenticatedHttpContext(),
            "honua://published-services",
            CancellationToken.None);

        var body = McpTestFactory.ParseJson(result.Contents[0].Text);
        body.GetProperty("truncated").GetBoolean().Should().BeTrue();
        var ids = body.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("serviceId").GetString()!)
            .ToArray();
        ids.Should().Equal("svc-a", "svc-b");
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://deployments")]
    public async Task PromotionIndex_Deployments_TruncatesAfterStableOrder()
    {
        _deployments.ListActiveAsync(Arg.Any<CancellationToken>()).Returns(
        [
            BuildDeployment("dep-d", DeploymentSource.FromPublishedService("svc-1")),
            BuildDeployment("dep-c", DeploymentSource.FromPublishedService("svc-1")),
            BuildDeployment("dep-b", DeploymentSource.FromPublishedService("svc-1")),
            BuildDeployment("dep-a", DeploymentSource.FromPublishedService("svc-1"))
        ]);

        var resource = new PromotionSurfaceIndexResource(
            _services, _deployments, _jobService,
            NullLogger<PromotionSurfaceIndexResource>.Instance, pageSize: 2);

        var result = await resource.ReadAsync(
            AdminAuthorizedHttpContext(),
            "honua://deployments",
            CancellationToken.None);

        var body = McpTestFactory.ParseJson(result.Contents[0].Text);
        body.GetProperty("truncated").GetBoolean().Should().BeTrue();
        var ids = body.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("deploymentId").GetString()!)
            .ToArray();
        ids.Should().Equal("dep-a", "dep-b");
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://deployments")]
    public async Task PromotionIndex_Deployments_SurfacesSummaryFields()
    {
        var deployment = BuildDeployment("dep-x", DeploymentSource.FromPublishedService("svc-x"));
        _deployments.ListActiveAsync(Arg.Any<CancellationToken>()).Returns([deployment]);

        var resource = new PromotionSurfaceIndexResource(
            _services, _deployments, _jobService,
            NullLogger<PromotionSurfaceIndexResource>.Instance);

        var result = await resource.ReadAsync(
            AdminAuthorizedHttpContext(),
            "honua://deployments",
            CancellationToken.None);

        var body = McpTestFactory.ParseJson(result.Contents[0].Text);
        body.GetProperty("count").GetInt32().Should().Be(1);
        body.GetProperty("truncated").GetBoolean().Should().BeFalse();
        var item = body.GetProperty("items")[0];
        item.GetProperty("deploymentId").GetString().Should().Be("dep-x");
        item.GetProperty("publicationState").GetString().Should().Be("Published");
        item.GetProperty("sourceKind").GetString().Should().Be("PublishedService");
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://published-services")]
    public async Task PromotionIndex_PublishedServices_ExcludesNonActiveStatuses()
    {
        // ListActiveAsync only excludes Decommissioned services, but the list-root
        // descriptor advertises Active-only services. Non-Active lifecycle states
        // (Provisioning/Suspended/RefreshFailed) must be filtered here so agents
        // polling the root see only the currently-serving catalog.
        _services.ListActiveAsync(Arg.Any<CancellationToken>()).Returns(
        [
            BuildPublishedService("svc-active"),
            BuildPublishedService("svc-provisioning", status: PublishedServiceStatus.Provisioning),
            BuildPublishedService("svc-suspended", status: PublishedServiceStatus.Suspended),
            BuildPublishedService("svc-refresh-failed", status: PublishedServiceStatus.RefreshFailed)
        ]);

        var resource = new PromotionSurfaceIndexResource(
            _services, _deployments, _jobService,
            NullLogger<PromotionSurfaceIndexResource>.Instance);

        var result = await resource.ReadAsync(
            McpTestFactory.AuthenticatedHttpContext(),
            "honua://published-services",
            CancellationToken.None);

        var body = McpTestFactory.ParseJson(result.Contents[0].Text);
        body.GetProperty("count").GetInt32().Should().Be(1);
        body.GetProperty("items")[0].GetProperty("serviceId").GetString().Should().Be("svc-active");
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://deployments")]
    public async Task PromotionIndex_Deployments_ExcludesNonPublishedStates()
    {
        // ListActiveAsync excludes only Retired and Superseded, so Failed,
        // Cancelled, Draft, Scheduled, Provisioning, and RollingOut deployments
        // still reach the MCP layer. The list-root tightens to
        // PublicationState == Published to match the wire contract.
        _deployments.ListActiveAsync(Arg.Any<CancellationToken>()).Returns(
        [
            BuildDeployment("dep-active", DeploymentSource.FromPublishedService("svc-1")),
            BuildDeployment("dep-failed", DeploymentSource.FromPublishedService("svc-1"), status: DeploymentStatus.Failed),
            BuildDeployment("dep-cancelled", DeploymentSource.FromPublishedService("svc-1"), status: DeploymentStatus.Cancelled),
            BuildDeployment("dep-draft", DeploymentSource.FromPublishedService("svc-1"), status: DeploymentStatus.Draft),
            BuildDeployment("dep-scheduled", DeploymentSource.FromPublishedService("svc-1"), status: DeploymentStatus.Scheduled),
            BuildDeployment("dep-provisioning", DeploymentSource.FromPublishedService("svc-1"), status: DeploymentStatus.Provisioning),
            BuildDeployment("dep-rolling-out", DeploymentSource.FromPublishedService("svc-1"), status: DeploymentStatus.RollingOut)
        ]);

        var resource = new PromotionSurfaceIndexResource(
            _services, _deployments, _jobService,
            NullLogger<PromotionSurfaceIndexResource>.Instance);

        var result = await resource.ReadAsync(
            AdminAuthorizedHttpContext(),
            "honua://deployments",
            CancellationToken.None);

        var body = McpTestFactory.ParseJson(result.Contents[0].Text);
        body.GetProperty("count").GetInt32().Should().Be(1);
        body.GetProperty("items")[0].GetProperty("deploymentId").GetString().Should().Be("dep-active");
    }

    [UnitTest]
    public void PromotionIndex_CanHandle_MatchesPromotionRoots()
    {
        var resource = new PromotionSurfaceIndexResource(
            _services, _deployments, _jobService,
            NullLogger<PromotionSurfaceIndexResource>.Instance);

        resource.CanHandle("honua://published-services").Should().BeTrue();
        resource.CanHandle("honua://deployments").Should().BeTrue();
        resource.CanHandle("honua://maps").Should().BeFalse();
        resource.CanHandle("honua://apps").Should().BeFalse();
        resource.CanHandle("honua://published-services/svc-1").Should().BeFalse();
        resource.CanHandle("honua://jobs").Should().BeFalse();
    }

    // ------------------------------------------------------------------
    // ETag observability
    // ------------------------------------------------------------------

    [UnitTest]
    public void PromotionEtag_PublishedService_IncludesStatusSoStateChangeInvalidates()
    {
        var record = BuildPublishedService("svc-1");
        var suspended = record with { Status = PublishedServiceStatus.Suspended };

        PromotionSurfaceEtag.ForPublishedService(record)
            .Should().NotBe(PromotionSurfaceEtag.ForPublishedService(suspended));
    }

    [UnitTest]
    public void PromotionEtag_Deployment_AdvancesWithNewTransition()
    {
        var before = BuildDeployment("dep-1", DeploymentSource.FromPublishedService("svc-1"));
        var after = before with
        {
            UpdatedAt = before.UpdatedAt.AddMinutes(1),
            Transitions =
            [
                .. before.Transitions,
                new DeploymentTransition
                {
                    From = DeploymentStatus.Active,
                    To = DeploymentStatus.Retired,
                    At = before.UpdatedAt.AddMinutes(1)
                }
            ],
            Status = DeploymentStatus.Retired
        };

        var beforeTag = PromotionSurfaceEtag.ForDeployment(before);
        var afterTag = PromotionSurfaceEtag.ForDeployment(after);
        afterTag.Should().NotBe(beforeTag);
        string.Compare(afterTag, beforeTag, StringComparison.Ordinal).Should().BePositive();
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://published-services")]
    public async Task PromotionIndex_PublishedServices_EmitsPerItemEtagButNoEnvelopeEtag()
    {
        _services.ListActiveAsync(Arg.Any<CancellationToken>())
            .Returns([BuildPublishedService("svc-1")]);

        var resource = new PromotionSurfaceIndexResource(
            _services, _deployments, _jobService,
            NullLogger<PromotionSurfaceIndexResource>.Instance);

        var result = await resource.ReadAsync(
            McpTestFactory.AuthenticatedHttpContext(),
            "honua://published-services",
            CancellationToken.None);

        var body = McpTestFactory.ParseJson(result.Contents[0].Text);
        body.TryGetProperty("etag", out _).Should().BeFalse(
            "list envelopes do not expose a rolled-up ETag; agents poll per-item.");
        body.GetProperty("items")[0].GetProperty("etag").GetString().Should().StartWith("W/\"");
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://deployments")]
    public async Task PromotionIndex_Deployments_EmitsPerItemEtagButNoEnvelopeEtag()
    {
        _deployments.ListActiveAsync(Arg.Any<CancellationToken>())
            .Returns([BuildDeployment("dep-1", DeploymentSource.FromPublishedService("svc-1"))]);

        var resource = new PromotionSurfaceIndexResource(
            _services, _deployments, _jobService,
            NullLogger<PromotionSurfaceIndexResource>.Instance);

        var result = await resource.ReadAsync(
            AdminAuthorizedHttpContext(),
            "honua://deployments",
            CancellationToken.None);

        var body = McpTestFactory.ParseJson(result.Contents[0].Text);
        body.TryGetProperty("etag", out _).Should().BeFalse(
            "list envelopes do not expose a rolled-up ETag; agents poll per-item.");
        body.GetProperty("items")[0].GetProperty("etag").GetString().Should().StartWith("W/\"");
    }

    // ------------------------------------------------------------------
    // Authentication gate
    // ------------------------------------------------------------------

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://published-services/{serviceId}")]
    public async Task PublishedServiceResource_Anonymous_ThrowsAuthenticationRequired()
    {
        var resource = BuildPublishedServiceResource();
        var act = async () => await resource.ReadAsync(
            McpTestFactory.AnonymousHttpContext(),
            "honua://published-services/svc-1",
            CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
        await _services.DidNotReceiveWithAnyArgs().FindByPublicIdAsync(default!, default);
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://deployments/{deploymentId}")]
    public async Task DeploymentResource_Anonymous_ThrowsAuthenticationRequired()
    {
        var resource = BuildDeploymentResource();
        var act = async () => await resource.ReadAsync(
            McpTestFactory.AnonymousHttpContext(),
            "honua://deployments/dep-1",
            CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
    }

    [UnitTest]
    [Endpoint("POST /mcp resources/read honua://published-services")]
    public async Task PromotionIndex_Anonymous_ThrowsAuthenticationRequired()
    {
        var resource = new PromotionSurfaceIndexResource(
            _services, _deployments, _jobService,
            NullLogger<PromotionSurfaceIndexResource>.Instance);

        var act = async () => await resource.ReadAsync(
            McpTestFactory.AnonymousHttpContext(),
            "honua://published-services",
            CancellationToken.None);

        await act.Should().ThrowAsync<GeoprocessingAuthorizationException>();
    }

    // ------------------------------------------------------------------
    // Factories
    // ------------------------------------------------------------------

    private PublishedServiceResource BuildPublishedServiceResource()
        => new(_services, _deployments, _jobService, NullLogger<PublishedServiceResource>.Instance);

    private DeploymentResource BuildDeploymentResource()
        => new(_deployments, _jobService, NullLogger<DeploymentResource>.Instance);

    private static DefaultHttpContext AdminAuthorizedHttpContext()
        => McpTestFactory.AuthenticatedHttpContextWithServices(services =>
        {
            var authorization = Substitute.For<IAuthorizationService>();
            authorization.AuthorizeAsync(
                    Arg.Any<ClaimsPrincipal>(),
                    Arg.Any<object?>(),
                    Arg.Any<string>())
                .Returns(AuthorizationResult.Success());
            services.AddSingleton(authorization);
        });

    private static PublishedServiceRecord BuildPublishedService(
        string serviceId,
        string intentId = "intent-1",
        PublishedServiceStatus status = PublishedServiceStatus.Active,
        PublishSourceKind sourceKind = PublishSourceKind.ResultPackage,
        string sourceId = "pkg-source")
        => new()
        {
            ServiceId = serviceId,
            IntentId = intentId,
            SourceKind = sourceKind,
            SourceId = sourceId,
            TargetKind = PublishTargetKind.FeatureService,
            Status = status,
            PublishedAt = PublishedAt,
            UpdatedAt = UpdatedAt
        };

    private static Deployment BuildDeployment(
        string deploymentId,
        DeploymentSource source,
        IReadOnlyList<DeploymentTransition>? transitions = null,
        DeploymentStatus status = DeploymentStatus.Active,
        DeploymentPublicationState? publicationState = null)
        => new()
        {
            DeploymentId = deploymentId,
            Source = source,
            Target = new DeploymentTarget
            {
                TargetId = "target-1",
                Kind = DeploymentKind.FeatureService,
                HostingMode = HostingMode.ManagedService
            },
            Status = status,
            // Mirror the Deployment state machine: only Active produces Published,
            // terminal non-active states (Retired/Superseded/Failed/Cancelled)
            // land on Retired/Unpublished, and pre-serving states stay Draft.
            // Tests can override when they need to probe mismatched pairings.
            PublicationState = publicationState ?? status switch
            {
                DeploymentStatus.Active => DeploymentPublicationState.Published,
                DeploymentStatus.Retired => DeploymentPublicationState.Retired,
                DeploymentStatus.Superseded => DeploymentPublicationState.Unpublished,
                DeploymentStatus.Failed => DeploymentPublicationState.Unpublished,
                DeploymentStatus.Cancelled => DeploymentPublicationState.Unpublished,
                DeploymentStatus.Scheduled => DeploymentPublicationState.Scheduled,
                _ => DeploymentPublicationState.Draft
            },
            CreatedAt = PublishedAt,
            UpdatedAt = UpdatedAt,
            Transitions = transitions ?? []
        };
}
