// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using FluentAssertions;
using Honua.TestKit.Attributes;
using static Honua.Server.Tests.Security.AdversarialProbeRunner;

namespace Honua.Server.Tests.Security;

[SecurityTest]
public sealed class AdversarialProbeRunnerTests
{
    private static readonly TimeSpan OverBudget = MaxSingleCallCpuTime * 2;
    private static readonly TimeSpan WithinBudget = MaxSingleCallCpuTime / 10;
    private const int RoundsPerStep = 1_000_000;
    private static uint _burned;

    [UnitTest]
    public void RunProbe_InputThatBurnsCpu_IsReportedAsSlow()
        => Probe(static () => BurnCpu(OverBudget)).Should().ContainSingle().Which.Should().Contain("Slow");

    [UnitTest]
    public void RunProbe_InputThatBurnsLittleCpu_IsNotReportedAsSlow()
        => Probe(static () => BurnCpu(WithinBudget)).Should().BeEmpty();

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

    [UnitTest]
    public async Task RunAsyncProbe_WorkThatContinuesOnAnotherThread_IsReported()
    {
        var findings = new List<string>();
        var calls = 0;
        await RunAsyncProbe(new AsyncProbeCase
        {
            Label = "Probe",
            Input = "input",
            Act = () => ++calls == 1
                ? Task.CompletedTask
                : Task.Run(() => SpinWait.SpinUntil(() => findings.Count > 0, TimeSpan.FromSeconds(10))),
            IsExpected = static _ => false
        }, findings);

        findings.Should().ContainSingle().Which.Should().Contain("left the calling thread");
    }

    [UnitTest]
    public void RunProbe_ExceptionOnTheSecondCallOnly_IsReported()
    {
        var calls = 0;
        Probe(() => ThrowFrom(ref calls, firstThrowingCall: 2)).Should().ContainSingle().Which.Should().Contain("second call only");
    }

    [UnitTest]
    public async Task RunAsyncProbe_ExceptionOnTheSecondCallOnly_IsReported()
    {
        var findings = new List<string>();
        var calls = 0;
        await RunAsyncProbe(new AsyncProbeCase
        {
            Label = "Probe",
            Input = "input",
            Act = () =>
            {
                ThrowFrom(ref calls, firstThrowingCall: 2);
                return Task.CompletedTask;
            },
            IsExpected = static ex => ex is FormatException
        }, findings);

        findings.Should().ContainSingle().Which.Should().Contain("second call only");
    }

    [UnitTest]
    public void RunProbe_SameExceptionOnBothCalls_IsReportedOnce()
    {
        var calls = 0;
        Probe(() => ThrowFrom(ref calls, firstThrowingCall: 1)).Should().ContainSingle().Which.Should().Contain("Unexpected FormatException");
    }

    private static void ThrowFrom(ref int calls, int firstThrowingCall)
    {
        if (++calls >= firstThrowingCall)
        {
            throw new FormatException("refused");
        }
    }

    private static List<string> Probe(Action act)
    {
        var findings = new List<string>();
        RunProbe(new ProbeCase { Label = "Probe", Input = "input", Act = act, IsExpected = static _ => false }, findings);
        return findings;
    }

    private static void BurnCpu(TimeSpan amount)
    {
        for (var steps = (int)Math.Ceiling(amount / StepTime.Value); steps > 0; steps--)
        {
            Multiply(RoundsPerStep);
        }
    }

    // The shortest of many steps is one that the machine did not interrupt, so its clock time is its CPU time.
    private static readonly Lazy<TimeSpan> StepTime = new(static () => Enumerable.Range(0, 50).Min(static _ =>
    {
        var start = Stopwatch.GetTimestamp();
        Multiply(RoundsPerStep);
        return Stopwatch.GetElapsedTime(start);
    }));

    // Compiled once at full optimization, so a step costs the same when it is measured and when it is used.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void Multiply(int rounds)
    {
        var value = _burned;
        for (var round = 0; round < rounds; round++)
        {
            value = value * 1664525 + 1013904223;
        }

        _burned = value;
    }
}
