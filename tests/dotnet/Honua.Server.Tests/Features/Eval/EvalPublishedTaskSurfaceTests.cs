// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Honua.TestKit.Eval;
using Honua.TestKit.Extensions;

namespace Honua.Server.Tests.Features.Eval;

[Collection(WebAppFixtureJobSubstrateExtensions.JobSubstrateCollection)]
[Protocol(TestProtocols.OperatorEval, TestProtocols.GPServer)]
public sealed class EvalPublishedTaskSurfaceTests
{
    [IntegrationTest]
    [Operation(Operations.ContractTesting)]
    public async Task AnalysisBufferPlaces_RecordsGpServerProbeAgainstPublishedTaskSurface()
    {
        var scenario = EvalScenarioLoader.LoadById("analysis-buffer-places");
        var fixtureSource = new LocalSeedFixtureSource();
        var fixture = PostgresJobHost.Create().UseSeed(fixtureSource.SeedPath, scenario.FixtureProfile);

        try
        {
            await PostgresJobHost.StartAsync(fixture);
            var runner = new EvalRunner(fixture, fixtureSource);

            var result = await runner.RunAsync(scenario, CancellationToken.None);

            var gpServerProbe = result.ProtocolParity.Probes
                .Single(probe => probe.Protocol == TestProtocols.GPServer);
            gpServerProbe.Assertion.Should().Be("submit-job-surface");
            gpServerProbe.Outcome.Should().Be("matched-acceptance");
            gpServerProbe.Status.Should().Be(EvalStageStatus.Passed);
        }
        finally
        {
            await fixture.DisposeAsync();
        }
    }
}
