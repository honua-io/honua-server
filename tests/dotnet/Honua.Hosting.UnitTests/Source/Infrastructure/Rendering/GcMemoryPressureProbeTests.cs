// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Rendering;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Infrastructure.Rendering;

[Protocol(TestProtocols.TestQuality)]
[Operation(Operations.Query)]
public sealed class GcMemoryPressureProbeTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("honua-cgroup-");

    [UnitTest]
    public void Sample_NestedScope_UsesLiveLimitAndWorkingSet()
    {
        WriteCounters("user.slice/render.scope", "4294967296", "1073741824");
        File.WriteAllText(Path.Join(_root.FullName, "user.slice/render.scope/memory.stat"), "inactive_file 536870912\n");
        var probe = CreateProbe("1:name=systemd:/ignored\n0::/user.slice/render.scope\n");

        var initial = probe.Sample();

        initial.TotalAvailableMemoryBytes.Should().Be(4294967296L);
        initial.MemoryLoadBytes.Should().Be(536870912L);
        initial.LoadRatio.Should().Be(0.125);
        WriteCounters("user.slice/render.scope", "2147483648", "1610612736");
        probe.Sample().LoadRatio.Should().Be(0.5);
    }

    [UnitTheory]
    [InlineData("max", 4096, 3840)]
    [InlineData("8192", 4096, 3840)]
    [InlineData("2048", 2048, 1024)]
    public void Sample_NestedLimits_SizesByTightestLimitAndShedsOnSharedPressure(
        string leafLimit, long expectedLimit, long expectedLoad)
    {
        WriteCounters("", "16384", "4096");
        WriteCounters("user.slice", "4096", "3840");
        WriteCounters("user.slice/render.scope", leafLimit, "1024");
        var probe = CreateProbe("0::/user.slice/render.scope\n");

        var sample = probe.Sample();

        sample.TotalAvailableMemoryBytes.Should().Be(expectedLimit);
        sample.MemoryLoadBytes.Should().Be(expectedLoad);
        sample.LoadRatio.Should().Be(0.9375);
    }

    [UnitTheory]
    [InlineData(null)]
    [InlineData("unreadable")]
    public void Sample_MissingChildUsage_PreservesItsLimitAndChecksParentPressure(string? usage)
    {
        WriteCounters("user.slice", "8589934592", "7516192768");
        var leaf = _root.CreateSubdirectory("user.slice/render.scope");
        File.WriteAllText(Path.Join(leaf.FullName, "memory.max"), "1073741824");
        if (usage is not null)
        {
            File.WriteAllText(Path.Join(leaf.FullName, "memory.current"), usage);
        }

        var sample = CreateProbe("0::/user.slice/render.scope").Sample();

        sample.TotalAvailableMemoryBytes.Should().Be(1073741824L);
        sample.MemoryLoadBytes.Should().BePositive();
        sample.LoadRatio.Should().BeGreaterThanOrEqualTo(0.875);
    }

    [UnitTest]
    public void Sample_EscapedSystemdUnit_ResolvesLiteralLinuxName()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        WriteCounters("", "4096", "1024");
        WriteCounters(@"user.slice/render\x2dworker.scope", "1024", "512");

        var sample = CreateProbe(@"0::/user.slice/render\x2dworker.scope").Sample();

        sample.TotalAvailableMemoryBytes.Should().Be(1024);
        sample.LoadRatio.Should().Be(0.5);
    }

    [UnitTheory]
    [InlineData("0::/")]
    [InlineData("0::/user.slice/../render.scope")]
    [InlineData("0::/./render.scope")]
    [InlineData("0:://render.scope")]
    [InlineData("0::render.scope")]
    [InlineData("0::/render.scope\n0::/user.slice")]
    [InlineData("0::/user.slice/missing")]
    [InlineData("0::/user.slice/render.scope (deleted)")]
    [InlineData("1:memory:/render.scope")]
    public void Sample_UnmappedOrInvalidMembership_PreservesRootLimit(string membership)
    {
        WriteCounters("", "4096", "1024");
        WriteCounters("user.slice", "2048", "768");
        WriteCounters("render.scope", "1024", "512");

        var sample = CreateProbe(membership).Sample();

        sample.TotalAvailableMemoryBytes.Should().Be(4096);
        sample.LoadRatio.Should().Be(0.25);
    }

    [UnitTest]
    public void Sample_WithoutFiniteUnifiedLimit_PreservesV1Accounting()
    {
        WriteCounters("render.scope", "max", "256");
        var memory = _root.CreateSubdirectory("memory");
        File.WriteAllText(Path.Join(memory.FullName, "memory.limit_in_bytes"), "4096");
        File.WriteAllText(Path.Join(memory.FullName, "memory.usage_in_bytes"), "3072");
        File.WriteAllText(Path.Join(memory.FullName, "memory.stat"), "total_inactive_file 1024\n");

        var sample = CreateProbe("0::/render.scope").Sample();

        sample.TotalAvailableMemoryBytes.Should().Be(4096);
        sample.LoadRatio.Should().Be(0.5);
    }

    private GcMemoryPressureProbe CreateProbe(string membership)
    {
        var path = Path.Join(_root.FullName, "membership");
        File.WriteAllText(path, membership);
        return new GcMemoryPressureProbe((_root.FullName, path), TimeSpan.Zero);
    }

    private void WriteCounters(string path, string limit, string current)
    {
        var directory = Directory.CreateDirectory(Path.Join(_root.FullName, path));
        File.WriteAllText(Path.Join(directory.FullName, "memory.max"), limit);
        File.WriteAllText(Path.Join(directory.FullName, "memory.current"), current);
    }

    public void Dispose() => _root.Delete(recursive: true);
}
