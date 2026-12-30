// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Infrastructure.Services;
using Honua.Server.Features.HealthCheck;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Server.Tests.Features.HealthCheck;

[Protocol(TestProtocols.TestQuality)]
public sealed class TemporaryStorageHealthCheckTests
{
    [UnitTest]
    public async Task CheckHealthAsync_DirectoryCannotBeCreated_DegradesAndNamesTheSettingButNotThePath()
    {
        var file = Path.GetTempFileName();
        try
        {
            var result = await CheckAsync(Path.Join(file, "storage"));

            result.Status.Should().Be(HealthStatus.Degraded);
            result.Description.Should().Contain("TemporaryFiles:StorageDirectory").And.NotContain(file);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [UnitTest]
    public async Task CheckHealthAsync_DirectoryIsMissing_CreatesItAndIsHealthy()
    {
        var directory = Path.Join(Path.GetTempPath(), $"honua-temp-health-{Guid.NewGuid():N}");
        try
        {
            (await CheckAsync(directory)).Status.Should().Be(HealthStatus.Healthy);
            Directory.Exists(directory).Should().BeTrue();
        }
        finally
        {
            Directory.Delete(directory);
        }
    }

    private static Task<HealthCheckResult> CheckAsync(string storageDirectory)
        => new TemporaryStorageHealthCheck(Options.Create(new TemporaryFileOptions { StorageDirectory = storageDirectory }))
            .CheckHealthAsync(new HealthCheckContext
            {
                Registration = new HealthCheckRegistration(
                    TemporaryStorageHealthCheck.CheckName, Substitute.For<IHealthCheck>(), HealthStatus.Degraded, tags: null),
            });
}
