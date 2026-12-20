// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Infrastructure.Admission;
using Honua.Core.Features.Raster.Admission;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.TestKit.Attributes;
using Xunit;

namespace Honua.Core.Tests.Raster.Admission;

public sealed class RasterAdmissionPolicyTests
{
    [UnitTest]
    public void Admit_AnonymousCallersAtTheirShare_SignedInCallerIsStillAdmitted()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions { MaxConcurrentPerTenant = 4 });
        var estimate = new RasterWorkEstimate { Surface = RasterSurface.ImageServer, Operation = "tile" };
        for (var source = 1; source <= 8; source++)
        {
            using var anonymous = WorkCaller.Begin(new WorkCaller($"203.0.113.{source}", IsSignedIn: false));
            policy.Admit(estimate);
        }

        using var signedIn = WorkCaller.Begin(new WorkCaller("reader", IsSignedIn: true));
        using var decision = policy.Admit(estimate);

        decision.IsAdmitted.Should().BeTrue();
    }

    [UnitTest]
    public void Admit_WithinBudgets_ReturnsAdmittedWithLease()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxOutputCells = 1024,
            MaxSources = 4,
            MaxBands = 4,
            MaxDecodedBytes = 16_384,
            MaxDbReadBytes = 32_768,
            MaxObjectRangeBytes = 16_384,
            MaxRanges = 4,
            MaxConcurrentGlobal = 4,
            MaxConcurrentPerTenant = 2
        });

        using var decision = policy.Admit(new RasterWorkEstimate
        {
            Surface = RasterSurface.OgcCoverages,
            Operation = "get-coverage",
            OutputCells = 256,
            Sources = 1,
            Bands = 3,
            DecodedBytes = 1024,
            DbReadBytes = 2048,
            ObjectRangeBytes = 1024,
            RangeCount = 1,
            TenantId = "tenant-a"
        });

        decision.IsAdmitted.Should().BeTrue();
        decision.Outcome.Should().Be(RasterAdmissionOutcome.Admitted);
        decision.StatusCode.Should().Be(200);
        decision.Lease.Should().NotBeNull();
    }

    [UnitTheory]
    [InlineData("maxOutputCells")]
    [InlineData("maxSources")]
    [InlineData("maxBands")]
    [InlineData("maxDecodedBytes")]
    [InlineData("maxDbReadBytes")]
    [InlineData("maxObjectRangeBytes")]
    [InlineData("maxRanges")]
    public void Admit_StaticBudgetBreach_RejectsWith413AndActionableBreach(string expectedDimension)
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxOutputCells = 100,
            MaxSources = 2,
            MaxBands = 3,
            MaxDecodedBytes = 1024,
            MaxDbReadBytes = 2048,
            MaxObjectRangeBytes = 1024,
            MaxRanges = 2
        });

        var estimate = new RasterWorkEstimate
        {
            Surface = RasterSurface.OgcCoverages,
            Operation = "get-coverage",
            OutputCells = expectedDimension == "maxOutputCells" ? 101 : 10,
            Sources = expectedDimension == "maxSources" ? 3 : 1,
            Bands = expectedDimension == "maxBands" ? 4 : 1,
            DecodedBytes = expectedDimension == "maxDecodedBytes" ? 1025 : 100,
            DbReadBytes = expectedDimension == "maxDbReadBytes" ? 2049 : 100,
            ObjectRangeBytes = expectedDimension == "maxObjectRangeBytes" ? 1025 : 100,
            RangeCount = expectedDimension == "maxRanges" ? 3 : 1
        };

        using var decision = policy.Admit(estimate);

        decision.IsAdmitted.Should().BeFalse();
        decision.Outcome.Should().Be(RasterAdmissionOutcome.Reject);
        decision.StatusCode.Should().Be(413);
        decision.Breach.Should().NotBeNull();
        decision.Breach!.Dimension.Should().Be(expectedDimension);
        decision.Breach.Requested.Should().BeGreaterThan(decision.Breach.Limit);
        decision.Lease.Should().BeNull();
    }

    [UnitTest]
    public void Admit_AsyncOptInWithDurableProcess_ReturnsPromoteDecision()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxOutputCells = 100,
            PromotionEnabled = true
        });

        using var decision = policy.Admit(new RasterWorkEstimate
        {
            Surface = RasterSurface.Cog,
            Operation = "tile",
            OutputCells = 500,
            AsyncRequested = true,
            PromotionProcessId = "raster.resample"
        });

        decision.Outcome.Should().Be(RasterAdmissionOutcome.Promote);
        decision.StatusCode.Should().Be(413);
        decision.Promotion.Should().NotBeNull();
        decision.Promotion!.ProcessId.Should().Be("raster.resample");
        decision.Promotion.SubmitUrl.Should().Be("/ogc/processes/processes/raster.resample/execution");
    }

    [UnitTest]
    public void Admit_AsyncOptInWithoutDurableProcess_RejectsWithoutManufacturingJob()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxOutputCells = 100,
            PromotionEnabled = true
        });

        using var decision = policy.Admit(new RasterWorkEstimate
        {
            Surface = RasterSurface.Zarr,
            Operation = "datacube-tile",
            OutputCells = 500,
            AsyncRequested = true,
            PromotionProcessId = null
        });

        decision.Outcome.Should().Be(RasterAdmissionOutcome.Reject);
        decision.Promotion.Should().BeNull();
    }

    [UnitTest]
    public void Admit_PerTenantAndGlobalConcurrency_EnforcesFairnessAndReleasesOnDispose()
    {
        var policy = new InMemoryRasterAdmissionPolicy(new RasterAdmissionOptions
        {
            MaxConcurrentGlobal = 3,
            MaxConcurrentPerTenant = 2,
            ConcurrencyRetryAfterSeconds = 5
        });

        var tenantA1 = policy.Admit(CreateSmallEstimate("tenant-a"));
        var tenantA2 = policy.Admit(CreateSmallEstimate("tenant-a"));
        var tenantA3 = policy.Admit(CreateSmallEstimate("tenant-a"));

        tenantA1.IsAdmitted.Should().BeTrue();
        tenantA2.IsAdmitted.Should().BeTrue();
        tenantA3.Outcome.Should().Be(RasterAdmissionOutcome.ConcurrencyLimited);
        tenantA3.StatusCode.Should().Be(429);
        tenantA3.RetryAfterSeconds.Should().Be(5);
        tenantA3.Breach!.Dimension.Should().Be("maxConcurrentPerTenant");

        // Another tenant is still admitted while tenant-a is saturated.
        var tenantB1 = policy.Admit(CreateSmallEstimate("tenant-b"));
        tenantB1.IsAdmitted.Should().BeTrue();

        // Global limit (3) is now saturated, so an anonymous caller hits maxConcurrentGlobal.
        var anon1 = policy.Admit(CreateSmallEstimate(null));
        anon1.Outcome.Should().Be(RasterAdmissionOutcome.ConcurrencyLimited);
        anon1.Breach!.Dimension.Should().Be("maxConcurrentGlobal");

        // Disposing leases frees both tenant and global slots.
        tenantA1.Dispose();
        tenantA2.Dispose();
        tenantB1.Dispose();

        using var afterRelease = policy.Admit(CreateSmallEstimate("tenant-a"));
        afterRelease.IsAdmitted.Should().BeTrue();
    }

    [UnitTest]
    public void EstimateZarrSubset_CompressedMultiChunk_IncludesCompressionOverhead()
    {
        var array = new ZarrArrayMetadata(
            Name: "temperature",
            ZarrFormat: ZarrFormatVersion.V2,
            RelativePath: "temperature",
            Shape: [100, 100],
            Chunks: [50, 50],
            DataType: "<f4",
            Order: "C",
            Compressor: "gzip",
            FillValue: null,
            DimensionNames: ["y", "x"]);
        var plan = new ZarrCoverageSubsetPlan(array, new ZarrSubsetRequest
        {
            Variable = "temperature",
            Start = [0, 0],
            Stop = [100, 100]
        });

        var estimate = RasterWorkEstimators.ForZarrSubset(plan, RasterSurface.OgcCoverages, "get-coverage");

        estimate.OutputCells.Should().Be(10_000);
        estimate.DecodedBytes.Should().Be(40_000);
        estimate.RangeCount.Should().Be(4);
        estimate.ObjectRangeBytes.Should().Be(4L * (50L * 50L * 4L + 64L * 1024L));
    }

    [UnitTest]
    public void OptionsValidate_PerTenantExceedsGlobal_ReportsFailure()
    {
        var options = new RasterAdmissionOptions
        {
            MaxConcurrentGlobal = 2,
            MaxConcurrentPerTenant = 4
        };
        var failures = new List<string>();

        options.Validate(failures);

        failures.Should().ContainSingle(f => f.Contains("MaxConcurrentPerTenant", StringComparison.Ordinal));
    }

    private static RasterWorkEstimate CreateSmallEstimate(string? tenantId) => new()
    {
        Surface = RasterSurface.Cog,
        Operation = "tile",
        OutputCells = 65_536,
        DecodedBytes = 65_536,
        ObjectRangeBytes = 8_192,
        RangeCount = 1,
        TenantId = tenantId
    };
}
