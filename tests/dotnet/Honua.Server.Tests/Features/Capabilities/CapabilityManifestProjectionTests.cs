// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.ControlPlane;
using Honua.Core.Configuration;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.Capabilities;
using Honua.Core.Features.Console.Abstractions;
using Honua.Core.Features.ControlPlane;
using Honua.Core.Features.Licensing.Abstractions;
using Honua.Core.Features.Licensing.Domain;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.MultiTenancy.Abstractions;
using Honua.Import.FileImport;
using Honua.Infrastructure.Abstractions;
using Honua.Infrastructure.Authentication.ClientCertificates;
using Honua.Infrastructure.MultiTenancy;
using Honua.Infrastructure.Security;
using Honua.Plugins.Abstractions;
using Honua.Server.Features.Capabilities;
using Honua.Server.Features.Capabilities.Models;
using Honua.Server.Features.Protocols.Grpc;
using Honua.Server.Features.Realtime;
using Honua.Server.Features.Streaming;
using Honua.Server.Startup;
using Honua.ServiceDefaults;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.Capabilities;

[Trait("Tier", "Fast")]
public sealed class CapabilityManifestProjectionTests
{
    private static readonly CapabilityProjectionCatalog Projection = new();

    private static readonly string[] DocumentedReleaseMaturities =
        ["ga", "live", "preview", "experimental", "deferred", "planned", "internal"];

    private static readonly string[] RuntimeComposedCapabilityIds =
    [
        CapabilityManifestService.BackgroundImportCapabilityId,
        CapabilityManifestService.ObjectStoreImportCapabilityId,
        CapabilityManifestService.AggregateCapabilityId,
        CapabilityManifestService.TravelTimeAreasCapabilityId,
    ];

    [Fact]
    public void ApplyTo_ProjectsFourAxesFromSharedProjectionWithoutCollapsingAvailability()
    {
        var raw = new CapabilityManifestCapability
        {
            Id = "serve.geoservices-imageserver",
            Category = "raster",
            Lifecycle = "implemented",
            OptInRequired = false,
            Supported = true,
            Available = false,
            ReasonCode = "protocol-profile-excluded"
        };

        var projected = Projection.ApplyTo(raw);

        projected.CapabilityKey.Should().Be("serve.geoservices-imageserver");
        projected.ReleaseMaturity.Should().Be("ga");
        projected.Supported.Should().BeTrue();
        projected.Available.Should().BeFalse();
        projected.ReasonCode.Should().Be("protocol-profile-excluded");
        projected.Certification.Should().NotBeNull();
        projected.Certification!.Required.Should().BeTrue();
        projected.Certification.MinProvingTests.Should().Be(5);
        projected.Certification.MinSecurityTests.Should().Be(1);
        projected.Certification.ExpectedParityServices.Should().Contain("image-server");
    }

    [Fact]
    public void ApplyTo_KeepsPreviewExperimentalAndDeclaredGapDistinctFromVerifiedGa()
    {
        var wmts = Projection.ApplyTo(RawCapability("serve.wmts", "raster", "preview"));
        wmts.CapabilityKey.Should().Be("serve.wmts");
        wmts.ReleaseMaturity.Should().Be("preview");
        wmts.Certification!.Required.Should().BeFalse();
        wmts.Certification.MinProvingTests.Should().Be(0);

        var gap = Projection.ApplyTo(RawCapability("edit.geoservices-version-tokens", "edit", "planned"));
        gap.CapabilityKey.Should().BeNull();
        gap.ReleaseMaturity.Should().Be("planned");
        gap.Certification!.Required.Should().BeFalse();
        gap.Certification.MinProvingTests.Should().Be(0);

        var proposals = Projection.ApplyTo(RawCapability("operations.proposals", "operate", "implemented"));
        proposals.CapabilityKey.Should().Be("operations.proposals");
        proposals.ReleaseMaturity.Should().Be("ga");
        proposals.Certification!.Required.Should().BeFalse();
    }

    [Theory]
    [InlineData("format.read.geoparquet")]
    [InlineData("format.write.geoparquet")]
    public void ApplyTo_FormatDirection_FollowsTheFormatCapability(string directionId)
    {
        var raw = RawCapability(directionId, "format", "implemented") with { EntitlementKey = "import.file" };

        var projected = Projection.ApplyTo(raw);

        projected.CapabilityKey.Should().Be("format.geoparquet");
        projected.ReleaseMaturity.Should().Be(Projection.FindCapability("format.geoparquet")!.ReleaseMaturity);
    }

    [Theory]
    [InlineData("ops.findings")]
    [InlineData("ops.autonomy")]
    [InlineData("deploy.rollback")]
    public void ManifestRoutedCapabilityIndex_OperationCapability_FollowsAdminControlPlaneRoutes(string manifestId)
    {
        var index = new ManifestRoutedCapabilityIndex(new DeploymentCapabilityRouteCatalog(), Projection);

        index.TryGetRoutedCapability(manifestId, out var routedKey).Should().BeTrue();

        routedKey.Should().Be("admin.control-plane");
    }

    [Fact]
    public void ManifestRoutedCapabilityIndex_UsesSharedProjectionAndPreservesMtlsExemption()
    {
        var index = new ManifestRoutedCapabilityIndex(new DeploymentCapabilityRouteCatalog(), Projection);

        index.TryGetRoutedCapability("serve.geoservices-imageserver", out var imageKey).Should().BeTrue();
        imageKey.Should().Be("serve.geoservices-imageserver");

        index.TryGetRoutedCapability("operate.status", out var operateKey).Should().BeTrue();
        operateKey.Should().Be("admin.control-plane");

        index.TryGetRoutedCapability("security.mtls", out _).Should().BeFalse(
            "security.mtls must preserve the entitlement exemption for deployment profile routing");
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public async Task CapabilityManifestService_EmitsSharedProjectionOnBothCompositionPaths(string fromRegistry)
    {
        var featureOptions = new CapabilityManifestFeatureOptions
        {
            FromRegistry = string.Equals(fromRegistry, "true", StringComparison.Ordinal)
        };
        var manifest = await CreateManifestService(featureOptions).GetManifestAsync(AnonymousRequest());

        manifest.Projection.Should().NotBeNull();
        manifest.Projection!.SchemaVersion.Should().Be(Projection.SchemaVersion);
        manifest.Projection.Generator.Should().Be(Projection.Generator);
        manifest.Projection.CapabilityCount.Should().Be(Projection.Capabilities.Count);
        manifest.Projection.ManifestCount.Should().Be(Projection.ManifestEntries.Count);

        var imageServer = manifest.Capabilities.Single(static c => c.Id == "serve.geoservices-imageserver");
        imageServer.CapabilityKey.Should().Be("serve.geoservices-imageserver");
        imageServer.ReleaseMaturity.Should().Be("ga");
        imageServer.Certification!.Required.Should().BeTrue();
        imageServer.Certification.MinProvingTests.Should().Be(5);

        var jobsRunner = manifest.Capabilities.Single(static c => c.Id == "jobs.runner");
        jobsRunner.CapabilityKey.Should().Be("jobs.durable-runtime");
        jobsRunner.Supported.Should().BeFalse();
        jobsRunner.Available.Should().BeFalse();
        jobsRunner.ReasonCode.Should().Be("unsupported");
        jobsRunner.ReleaseMaturity.Should().Be("ga");
        jobsRunner.Certification!.Required.Should().BeFalse();
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public async Task CapabilityManifestService_EmittedCapabilities_AreProjectedWithDocumentedReleaseMaturity(string fromRegistry)
    {
        var featureOptions = new CapabilityManifestFeatureOptions
        {
            FromRegistry = string.Equals(fromRegistry, "true", StringComparison.Ordinal)
        };

        var manifest = await CreateManifestService(featureOptions).GetManifestAsync(AnonymousRequest());

        var emittedIds = manifest.Capabilities.Select(static c => c.Id).ToArray();
        emittedIds.Should().OnlyHaveUniqueItems();
        emittedIds.Should().Contain(Projection.ManifestEntries.Select(static entry => entry.ManifestId));
        emittedIds.Where(static id => Projection.FindManifestEntry(id) is null)
            .Where(static id => !id.StartsWith(CapabilityRegistry.DataFormatIdPrefix, StringComparison.Ordinal))
            .Should().BeEquivalentTo(RuntimeComposedCapabilityIds);
        manifest.Capabilities.Select(static c => c.ReleaseMaturity).Should().BeSubsetOf(DocumentedReleaseMaturities);
    }

    private static CapabilityManifestRequest AnonymousRequest() => new(
        new ClaimsPrincipal(new ClaimsIdentity()),
        TenantId: null,
        TenantContextSource.Anonymous,
        Environment: null,
        WorkspaceId: null,
        Authenticated: false);

    private static CapabilityManifestCapability RawCapability(string id, string category, string lifecycle) => new()
    {
        Id = id,
        Category = category,
        Lifecycle = lifecycle,
        OptInRequired = false,
        Supported = true,
        Available = true
    };

    private static CapabilityManifestService CreateManifestService(CapabilityManifestFeatureOptions featureOptions)
    {
        var configuration = new ConfigurationBuilder().Build();
        var options = CreateOptionsSnapshot(configuration, featureOptions);
        var entitlementService = CreateEntitlementService();
        var consoleEvaluator = Substitute.For<IConsoleActionEvaluator>();
        consoleEvaluator.ResolveCapabilitiesAsync(Arg.Any<ClaimsPrincipal>(), Arg.Any<CancellationToken>())
            .Returns(Array.Empty<string>());

        var hostEnv = Substitute.For<IWebHostEnvironment>();
        hostEnv.EnvironmentName.Returns("Production");
        var outputFormats = Substitute.For<IFeatureOutputFormatRegistry>();
        outputFormats.HasFormats.Returns(false);

        var routed = new ManifestRoutedCapabilityIndex(new DeploymentCapabilityRouteCatalog(), Projection);
        var runtimeInventory = new CapabilityManifestRuntimeInventory(
            [], [], [], [], [], [], [],
            hostEnv,
            Substitute.For<IServiceProviderIsService>(),
            outputFormats,
            routed,
            new CapabilityManifestOptionalServices());

        return new CapabilityManifestService(
            options,
            entitlementService,
            consoleEvaluator,
            Substitute.For<IMetadataV2EnvironmentSnapshotReader>(),
            runtimeInventory,
            new WarehouseProviderDecisions(configuration),
            new CapabilityRegistry(),
            [],
            NullLogger<CapabilityManifestService>.Instance);
    }

    private static CapabilityManifestOptionsSnapshot CreateOptionsSnapshot(
        IConfiguration configuration,
        CapabilityManifestFeatureOptions featureOptions)
        => new(
            Options.Create(new LimitsOptions()),
            Options.Create(new FeatureStreamOptions()),
            new RealtimeCapabilityLimits(Options.Create(new RealtimeOptions())),
            Options.Create(new ClientCertificateAuthenticationOptions()),
            Options.Create(new ControlPlaneOptions()),
            Options.Create(new FileUploadOptions()),
            Options.Create(new FileUploadSecurityOptions()),
            Options.Create(new GrpcOptions()),
            Options.Create(new AlertOptions()),
            Options.Create(new RbacOptions()),
            Options.Create(new CapabilityFlagOptions()),
            Options.Create(featureOptions),
            Options.Create(new TenantSchemaOptions()),
            Options.Create(new TenantContextOptions()),
            new DeploymentCapabilityProfile(configuration),
            new DeploymentIdentity(configuration));

    private static ILicenseEntitlementService CreateEntitlementService()
    {
        var snapshot = new LicenseSnapshot(
            HonuaEdition.Community,
            IsValid: true,
            LicenseValidationState.Valid,
            ExpiresAt: null,
            LicensedTo: null,
            LicenseId: null,
            IssuedAt: null,
            Entitlements: [],
            ActiveEntitlementKeys: new HashSet<string>(StringComparer.Ordinal),
            SnapshotVersion: 1,
            KeyId: null);
        var entitlementService = Substitute.For<ILicenseEntitlementService>();
        entitlementService.GetSnapshot().Returns(snapshot);
        entitlementService.CheckEntitlement(Arg.Any<string>()).Returns(static call =>
            new LicenseEntitlementDecision(
                call.Arg<string>(),
                IsActive: true,
                HonuaEdition.Community,
                LicenseValidationState.Valid,
                HonuaEdition.Community,
                string.Empty));
        return entitlementService;
    }
}
