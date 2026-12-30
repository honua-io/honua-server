// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.TestKit.Attributes;
using static Honua.Server.Tests.Security.AdversarialProbeRunner;

namespace Honua.Server.Tests.Security;

[SecurityTest]
public sealed class AdversarialProbeRunnerTests
{
    private static readonly TimeSpan OverBudget = MaxSingleCallCpuTime + TimeSpan.FromMilliseconds(100);

    [UnitTest]
    public void RunProbe_InputThatBurnsCpu_IsReportedAsSlow()
        => Probe(static () => BurnCpu(OverBudget)).Should().ContainSingle().Which.Should().Contain("Slow");

    [UnitTest]
    public void RunProbe_CallThatOnlyWaits_IsNotReportedAsSlow()
    {
        using var neverSet = new ManualResetEventSlim();
        Probe(() => neverSet.Wait(OverBudget)).Should().BeEmpty();
    }

    [UnitTest]
    public async Task RunAsyncProbe_InputThatBurnsCpu_IsReportedAsSlow()
    {
        var findings = new List<string>();
        await RunAsyncProbe(new AsyncProbeCase
        {
            Label = "Probe",
            Input = "input",
            Act = static () =>
            {
                BurnCpu(OverBudget);
                return Task.CompletedTask;
            },
            IsExpected = static _ => false
        }, findings);

        findings.Should().ContainSingle().Which.Should().Contain("Slow");
    }

    private static List<string> Probe(Action act)
    {
        var findings = new List<string>();
        RunProbe(new ProbeCase { Label = "Probe", Input = "input", Act = act, IsExpected = static _ => false }, findings);
        return findings;
    }

    private static void BurnCpu(TimeSpan amount)
    {
        var start = ThreadCpuTime();
        while (ThreadCpuTime() - start < amount)
        {
            Thread.SpinWait(1000);
        }
    }
}
