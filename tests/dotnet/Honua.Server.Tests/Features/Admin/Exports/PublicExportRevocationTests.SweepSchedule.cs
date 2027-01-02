// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Server.Features.Admin.Exports;
using Honua.Server.Tests.Features.Alerts;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Admin.Exports;

public sealed partial class PublicExportRevocationTests
{
    [UnitTest]
    public async Task OnAdministrativeAccessChange_WhenOnePolicyCannotBeRead_RevokesRestrictedSiblingAndThrows()
    {
        using var setup = CreatePolicyFailureSetup(new PolicyFailureOptions { RoadsAllowAnonymous = false });

        var change = () => setup.Service.OnAdministrativeAccessChangeAsync(serviceId: null, layerIds: null, CancellationToken.None);

        await change.Should().ThrowAsync<InvalidOperationException>().WithMessage("Transient policy database outage");
        setup.StateStore.Promoted.Keys.Should().Equal("parcels");
        setup.StateStore.Revocations.Values.Should().ContainSingle(revocation =>
            revocation.PublicationId == "roads" && revocation.State == PublicExportRevocationState.Completed);
    }

    [UnitTest]
    public async Task HostedService_WhenAccessChangeHitAFailedRead_SweepsOnTheNextTick()
    {
        var policiesUnreadable = false;
        var parcelsAllowAnonymous = true;
        using var setup = CreatePolicyFailureSetup(new PolicyFailureOptions
        {
            RoadsAllowAnonymous = true,
            ShouldThrow = resourceId => policiesUnreadable && resourceId == "res-parcels",
            ParcelsAllowAnonymous = () => parcelsAllowAnonymous
        });
        using var hosted = setup.CreateHostedService(new AdjustableAlertClock());
        await hosted.RunCycleAsync(CancellationToken.None);

        policiesUnreadable = true;
        var change = () => setup.Service.OnAdministrativeAccessChangeAsync(serviceId: null, layerIds: null, CancellationToken.None);
        await change.Should().ThrowAsync<InvalidOperationException>();
        policiesUnreadable = false;
        parcelsAllowAnonymous = false;
        await hosted.RunCycleAsync(CancellationToken.None);

        setup.StateStore.Promoted.Keys.Should().Equal("roads");
    }

    [UnitTest]
    public async Task HostedService_WhenAccessChangeSweepWasClean_WaitsForTheScheduledSweep()
    {
        using var setup = CreatePolicyFailureSetup(new PolicyFailureOptions { RoadsAllowAnonymous = true, ShouldThrow = _ => false });
        using var hosted = setup.CreateHostedService(new AdjustableAlertClock());
        await hosted.RunCycleAsync(CancellationToken.None);
        await setup.Service.OnAdministrativeAccessChangeAsync(serviceId: null, layerIds: null, CancellationToken.None);
        var readsBeforeTick = setup.RlsSource.Calls;

        await hosted.RunCycleAsync(CancellationToken.None);

        setup.RlsSource.Calls.Should().Be(readsBeforeTick);
    }

    [UnitTest]
    public async Task SweepEligibility_WhenSeveralPoliciesCannotBeRead_LogsOneSummaryNamingEachExport()
    {
        using var setup = CreatePolicyFailureSetup(new PolicyFailureOptions { RoadsAllowAnonymous = true, ShouldThrow = _ => true });

        var sweep = await setup.Service.SweepEligibilityAsync(CancellationToken.None);

        sweep.UnverifiedExportCount.Should().Be(2);
        var log = setup.ServiceLogs.Diagnostics;
        CountOf(log, "Warning PublicExportRevocationService:").Should().Be(1);
        log.Should().Contain("parcels (layer pub-parcels)").And.Contain("roads (layer pub-roads)");
    }

    [UnitTest]
    public async Task HostedService_WhilePoliciesStayUnreadable_BacksOffToTheNormalIntervalAndRarelyRepeatsTheError()
    {
        using var setup = CreatePolicyFailureSetup(new PolicyFailureOptions { RoadsAllowAnonymous = true });
        var clock = new AdjustableAlertClock();
        using var hosted = setup.CreateHostedService(clock);
        var tick = TimeSpan.FromSeconds(15);

        for (var elapsed = TimeSpan.Zero; elapsed < TimeSpan.FromMinutes(30); elapsed += tick)
        {
            await hosted.RunCycleAsync(CancellationToken.None);
            clock.Advance(tick);
        }

        setup.RlsSource.Calls.Should().BeInRange(6, 10);
        CountOf(setup.HostedLogs.Diagnostics, "Error PublicExportRevocationHostedService:").Should().Be(1);
        setup.StateStore.Promoted.Keys.Should().BeEquivalentTo(["parcels", "roads"]);
    }

    [UnitTheory]
    [InlineData(0, 300)]
    [InlineData(1, 0)]
    [InlineData(2, 30)]
    [InlineData(3, 60)]
    [InlineData(4, 300)]
    [InlineData(500, 300)]
    public void DelayUntilNextSweep_AfterConsecutiveFailures_NeverExceedsTheNormalInterval(int failures, int expectedSeconds)
        => PublicExportRevocationHostedService.DelayUntilNextSweep(failures).Should().Be(TimeSpan.FromSeconds(expectedSeconds));

    private static int CountOf(string text, string fragment) => text.Split(fragment).Length - 1;
}
