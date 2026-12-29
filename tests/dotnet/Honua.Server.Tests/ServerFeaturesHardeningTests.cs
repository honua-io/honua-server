// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Security.Claims;
using FluentAssertions;
using Honua.Core.Features.Authorization.Domain;
using Honua.Core.Features.Console.Abstractions;
using Honua.Core.Features.Console.Domain;
using Honua.Core.Features.Identity.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Infrastructure.Domain;
using Honua.Core.Features.Infrastructure.Health;
using Honua.Core.Features.Infrastructure.Migrations;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Metadata.Services;
using Honua.Core.Features.Observability.Abstractions;
using Honua.Core.Features.Observability.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Infrastructure.Monitoring;
using Honua.Server.Features.Admin;
using Honua.Server.Features.Console;
using Honua.Server.Features.Console.Services;
using Honua.Server.Features.Styling.Sld;
using Honua.Server.Features.WorkflowPackages;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace Honua.Server.Tests;

[Collection("Unit")]
public sealed class ServerFeaturesHardeningTests
{
    [UnitTest]
    public void ConsoleOpenDataMapper_VeryLongDistributionFormat_DoesNotOverflowStack()
    {
        var page = new ConsoleOpenDataPage
        {
            ItemId = "ds-1",
            Title = "Roads",
            Description = "Road network",
            Distributions =
            [
                new ConsoleOpenDataDistribution
                {
                    AccessUrl = "https://example.test/roads.geojson",
                    Format = new string('a', 100_000)
                }
            ]
        };

        var collection = ConsoleOpenDataMapper.BuildStacCollection(
            page, new ConsoleStacPublicationState { ItemId = "ds-1", CollectionId = "ds-1" }, "/api/v1/open-data/stac");

        collection.Assets.Should().NotBeNull();
        collection.Assets!.Keys.Should().ContainSingle().Which.Length.Should().Be(100_000);
    }

    [UnitTest]
    public async Task ConsoleDependencyClosureValidator_HonorsEffectiveTierAndProjectedContentAndDepthCap()
    {
        var (root, dep, validator) = CreateClosureFixture();

        var conflicts = await validator.ValidateAsync(root.Id, ConsoleShareAccessTier.PublicIndexed, maxDepth: 10);
        conflicts.Should().ContainSingle(c => c.ItemId == dep.Id);

        var depthConflicts = await validator.ValidateAsync(root.Id, ConsoleShareAccessTier.PublicIndexed, maxDepth: 1);
        depthConflicts.Should().Contain(c => c.BlockingReason.Contains("maximum depth", StringComparison.OrdinalIgnoreCase));
    }

    [UnitTest]
    public async Task OpsAutonomySettingsWriter_ConfigKillSwitchActive_RefusesResumeAndSuspendsWatchdog()
    {
        var store = Substitute.For<IOpsAutonomyPolicyStore>();
        var watchdog = Substitute.For<IOpsWatchdogKillSwitch>();
        await using var dataSource = NpgsqlDataSource.Create("Host=127.0.0.1;Database=unused;Username=unused;Password=unused");
        var writer = new OpsAutonomySettingsWriter(dataSource, store, watchdog);
        var change = new OpsAutonomySettingsChange(new OpsAutonomySettings { KillSwitchEnabled = false }, "ops", "clear")
        {
            ConfigKillSwitchEnabled = true
        };

        var act = () => writer.SetAsync(change, CancellationToken.None);

        await act.Should().ThrowAsync<OpsAutonomyKillSwitchLockedException>();
        await watchdog.Received(1).SuspendAsync(Arg.Any<CancellationToken>());
        await watchdog.DidNotReceiveWithAnyArgs().ResumeAsync(default);
    }

    [UnitTest]
    public async Task OpsObservabilityEndpoints_WriterMissingWithConfigKillSwitchActive_ReturnsConflict()
    {
        var store = Substitute.For<IOpsAutonomyPolicyStore>();
        var watchdog = Substitute.For<IOpsWatchdogKillSwitch>();
        var options = Substitute.For<IOptionsMonitor<OpsAutonomyOptions>>();
        options.CurrentValue.Returns(new OpsAutonomyOptions { KillSwitchEnabled = true });
        using var services = new ServiceCollection()
            .AddSingleton(watchdog)
            .AddSingleton(options)
            .BuildServiceProvider();
        var context = new DefaultHttpContext { RequestServices = services };
        var request = new OpsAutonomySettingsUpdateRequest { KillSwitchEnabled = false, Reason = "clear" };

        var result = await OpsObservabilityEndpoints.UpdateAutonomySettingsAsync(request, context, store);

        var statusResult = result.Should().BeAssignableTo<IStatusCodeHttpResult>().Subject;
        statusResult.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        await watchdog.Received(1).SuspendAsync(Arg.Any<CancellationToken>());
        await store.DidNotReceiveWithAnyArgs().SetSettingsAsync(default!, default!, default, default);
    }

    [UnitTest]
    public async Task DeployPreflightProbe_UnsuccessfulPlan_HidesRawErrorMessage()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=db;Database=honua;Username=test;Password=secret"
            })
            .Build();
        var runner = Substitute.For<IDatabaseMigrationRunner>();
        runner.PlanMigrationsAsync(Arg.Any<string>(), Arg.Any<System.Reflection.Assembly>(), Arg.Any<CancellationToken>())
            .Returns(DatabaseMigrationPlan.Failed(new InvalidOperationException("secret-db-host password mismatch")));
        var readiness = Substitute.For<IReadinessCheckService>();
        readiness.CheckReadinessAsync(Arg.Any<CancellationToken>())
            .Returns(new ReadinessResult { IsReady = true, StatusCode = 200, Message = "ready" });
        var state = new MigrationState();
        state.MarkSucceeded();
        var probe = new DeployPreflightProbe(
            configuration, readiness, runner, state, new DatabaseCompatibilityState(), NullLogger<DeployPreflightProbe>.Instance);

        var snapshot = await probe.ProbeAsync();

        snapshot.Migration.PlanError.Should().Be("Migration planning is temporarily unavailable.");
        snapshot.Migration.PlanError.Should().NotContain("secret-db-host");
    }

    [UnitTest]
    public async Task AddWorkflowPackages_WiresPrincipalMembershipSourceIntoCapturer()
    {
        var membershipSource = Substitute.For<IPrincipalMembershipSource>();
        membershipSource.ResolveMembershipAsync(Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(new PrincipalMembership(IsActive: true, Roles: ["viewer"]));
        membershipSource.ResolveMembershipAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(new PrincipalMembership(IsActive: true, Roles: ["viewer"]));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<Honua.Geoprocessing.IGeoprocessingJobService>());
        services.AddSingleton(membershipSource);
        services.AddWorkflowPackages();

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var capturer = scope.ServiceProvider.GetRequiredService<WorkflowAuthorSecurityContextCapturer>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "user-1")], "Test"));

        var captured = await capturer.CaptureAsync(principal, CancellationToken.None);

        captured.Claims.Should().Contain(c =>
            c.Type == JobSecurityContextClaimTypes.ManagedMembershipMarker
            && c.Value == JobSecurityContextClaimTypes.ManagedMembershipMarkerValue);
    }

    [UnitTest]
    public void SldLikeFilterConverter_SingleWildcardPatternOverSegmentLimit_ReturnsNullWithWarning()
    {
        var like = new SldFilterLike
        {
            PropertyName = "name",
            Pattern = string.Concat(Enumerable.Repeat("_a", 10)),
            WildCard = '%',
            SingleChar = '_',
            EscapeChar = '\\',
            MatchCase = SldMatchCase.Sensitive
        };
        var diagnostics = new List<SldConversionDiagnostic>();

        var expression = SldLikeFilterConverter.Convert(like, new SldDiagnosticContext(diagnostics, "rule-1"));

        expression.Should().BeNull();
        diagnostics.Should().Contain(d => d.Message.Contains("literal segments", StringComparison.OrdinalIgnoreCase));
    }

    private static (ConsoleContentItem Root, ConsoleContentItem Dep, ConsoleDependencyClosureValidator Validator) CreateClosureFixture()
    {
        var dep = new ConsoleContentItem
        {
            Id = "dep-restricted",
            Name = "Restricted Layer",
            ItemType = ConsoleContentItemType.Layer,
            Visibility = ConsoleVisibility.Public,
            OwnerId = "owner-1",
            Provenance = [new ConsoleProvenanceRef { Kind = "layer", ItemId = "dep-beyond-depth", Rel = "uses" }]
        };
        var root = new ConsoleContentItem
        {
            Id = "map-root",
            Name = "Root Map",
            ItemType = ConsoleContentItemType.Map,
            Visibility = ConsoleVisibility.Public,
            OwnerId = "owner-1",
            Provenance = [new ConsoleProvenanceRef { Kind = "layer", ItemId = dep.Id, Rel = "uses" }]
        };
        var authored = Substitute.For<IAuthoredConsoleContent>();
        authored.GetAsync(root.Id, Arg.Any<CancellationToken>()).Returns(root);
        authored.GetAsync(dep.Id, Arg.Any<CancellationToken>()).Returns(dep);
        var graphProvider = Substitute.For<IMetadataV2GraphProvider>();
        graphProvider.GetCurrentAsync(Arg.Any<CancellationToken>())
            .Returns(new MetadataV2GraphSnapshot(new MetadataV2Graph(), "empty", DateTimeOffset.UtcNow));
        var httpContextAccessor = Substitute.For<IHttpContextAccessor>();
        httpContextAccessor.HttpContext.Returns((HttpContext?)null);
        var projection = new PublishedMetadataProjection(
            Substitute.For<IAccessPolicyEvaluator>(),
            Substitute.For<IPortalResourceReadAuthorizer>());
        var projected = new ProjectedConsoleContentStore(
            authored, new PublishedConsoleContent(graphProvider, projection, httpContextAccessor));
        var shareStore = Substitute.For<IConsoleShareStore>();
        shareStore.GetAsync(dep.Id, Arg.Any<CancellationToken>())
            .Returns(new ConsoleShareState { ItemId = dep.Id, AccessTier = ConsoleShareAccessTier.Private });
        var validator = new ConsoleDependencyClosureValidator(
            projected, shareStore, NullLogger<ConsoleDependencyClosureValidator>.Instance);
        return (root, dep, validator);
    }
}
