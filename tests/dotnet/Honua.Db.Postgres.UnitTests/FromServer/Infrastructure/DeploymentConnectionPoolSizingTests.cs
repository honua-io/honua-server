// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;

namespace Honua.Server.Tests.Infrastructure;

[Protocol(TestProtocols.TestQuality)]
public sealed class DeploymentConnectionPoolSizingTests
{
    [UnitTest]
    public void ResolveConnectionLimits_NothingStated_KeepsServingDefaults()
    {
        var limits = PostgresDataSourceFactory.ResolveConnectionLimits(Configuration());

        var defaults = new ConnectionLimits();
        limits.MaxConnectionPoolSize.Should().Be(defaults.MaxConnectionPoolSize);
        limits.MinConnectionPoolSize.Should().Be(defaults.MinConnectionPoolSize);
        limits.MaxConcurrentQueries.Should().Be(defaults.MaxConcurrentQueries);
    }

    [UnitTheory]
    [InlineData("db.t4g.small", 1, 35)]
    [InlineData("db.t4g.small", 2, 17)]
    [InlineData("db.t4g.small", 10, 3)]
    [InlineData("db.t4g.medium", 2, 35)]
    [InlineData("db.m7g.large", 10, 13)]
    [InlineData(null, 2, 9)]
    public void ResolveConnectionLimits_TasksAndInstanceClass_SizesEachPoolFromTheDatabaseLimit(
        string? instanceClass, int tasks, int expectedMaxPool)
    {
        var limits = PostgresDataSourceFactory.ResolveConnectionLimits(Configuration(
            (DeploymentTaskCount.MaxTasksKey, tasks.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            (DeploymentConnectionPoolSizing.DatabaseInstanceClassKey, instanceClass)));

        limits.MaxConnectionPoolSize.Should().Be(expectedMaxPool);
        limits.MinConnectionPoolSize.Should().Be(DeploymentConnectionPoolSizing.IdleConnectionsPerPool);
        limits.MaxConcurrentQueries.Should().Be(expectedMaxPool);
    }

    [UnitTheory]
    [InlineData(1, 100, 19)]
    [InlineData(2, 100, 9)]
    [InlineData(12, 100, 1)]
    [InlineData(13, 100, 1)]
    [InlineData(1, 8, 1)]
    public void ResolveConnectionLimits_AutoSizedPoolsAndListeners_PreserveMaintenanceHeadroom(
        int tasks, int databaseMax, int expectedPoolMax)
    {
        var configuration = Configuration(
            (DeploymentTaskCount.MaxTasksKey, tasks.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            (DeploymentConnectionPoolSizing.DatabaseMaxConnectionsKey, databaseMax.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        var limits = PostgresDataSourceFactory.ResolveConnectionLimits(configuration);

        limits.MaxConnectionPoolSize.Should().Be(expectedPoolMax);
        limits.MinConnectionPoolSize.Should().BeLessThanOrEqualTo(expectedPoolMax);
        var configuredPeak = (long)tasks * DeploymentConnectionPoolSizing.RolloutSurgeFactor *
            ((DeploymentConnectionPoolSizing.PoolsPerTask * limits.MaxConnectionPoolSize) +
             DeploymentConnectionPoolSizing.ListenerConnectionsPerTask);
        configuredPeak.Should().BeLessThanOrEqualTo(databaseMax * 4L / 5);
    }

    [UnitTheory]
    [InlineData(14, 100)]
    [InlineData(1, 7)]
    [InlineData(int.MaxValue, int.MaxValue)]
    public void ResolveConnectionLimits_InsufficientAutomaticBudget_RefusesBeforeOpeningPools(int tasks, int databaseMax)
    {
        var configuration = Configuration(
            (DeploymentTaskCount.MaxTasksKey, tasks.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            (DeploymentConnectionPoolSizing.DatabaseMaxConnectionsKey, databaseMax.ToString(System.Globalization.CultureInfo.InvariantCulture)));

        var resolve = () => PostgresDataSourceFactory.ResolveConnectionLimits(configuration);

        resolve.Should().Throw<InvalidOperationException>()
            .WithMessage("*database connection budget cannot support*Reduce Deployment:MaxTasks*");
    }

    [UnitTest]
    public void ResolveConnectionLimits_OperatorValues_AreLeftAlone()
    {
        var limits = PostgresDataSourceFactory.ResolveConnectionLimits(Configuration(
            (DeploymentTaskCount.MaxTasksKey, "10"),
            (DeploymentConnectionPoolSizing.DatabaseInstanceClassKey, "db.t4g.small"),
            ("Limits:Connections:MaxConnectionPoolSize", "50"),
            ("Limits:Connections:MinConnectionPoolSize", "5"),
            ("Limits:Connections:MaxConcurrentQueries", "120")));

        limits.MaxConnectionPoolSize.Should().Be(50);
        limits.MinConnectionPoolSize.Should().Be(5);
        limits.MaxConcurrentQueries.Should().Be(120);
    }

    [UnitTest]
    public void ResolveConnectionLimits_StatedMaxConnections_WinsOverInstanceClass()
    {
        var limits = PostgresDataSourceFactory.ResolveConnectionLimits(Configuration(
            (DeploymentTaskCount.MaxTasksKey, "2"),
            (DeploymentConnectionPoolSizing.DatabaseInstanceClassKey, "db.t4g.small"),
            (DeploymentConnectionPoolSizing.DatabaseMaxConnectionsKey, "1000")));

        limits.MaxConnectionPoolSize.Should().Be(99);
    }

    [UnitTest]
    public void ResolveConnectionLimits_ExecutionWorker_KeepsItsOwnSmallPool()
    {
        var limits = PostgresDataSourceFactory.ResolveConnectionLimits(Configuration(
            (DeploymentTaskCount.MaxTasksKey, "2"),
            (DeploymentConnectionPoolSizing.DatabaseInstanceClassKey, "db.m7g.large"),
            (PostgresDataSourceFactory.ExecutionWorkerOperationIdVariable, "job-1")));

        limits.MaxConnectionPoolSize.Should().Be(PostgresDataSourceFactory.ExecutionWorkerUnsetMaxConnectionPoolSize);
    }

    [UnitTheory]
    [InlineData("db.t4g.micro", 1)]
    [InlineData("db.t4g.small", 2)]
    [InlineData("DB.T3.MEDIUM", 4)]
    [InlineData("db.m7g.large", 8)]
    [InlineData("db.m6i.xlarge", 16)]
    [InlineData("db.r6g.2xlarge", 64)]
    [InlineData("db.x2g.large", null)]
    [InlineData("t4g.small", null)]
    [InlineData("db.m7g.hugexlarge", null)]
    [InlineData("", null)]
    public void MemoryGibibytes_InstanceClass_ReadsSize(string instanceClass, int? expected)
        => DeploymentConnectionPoolSizing.MemoryGibibytes(instanceClass).Should().Be(expected);

    [UnitTheory]
    [InlineData("db.t4g.small", 2, 180)]
    [InlineData("db.t4g.medium", 2, 360)]
    [InlineData("db.m7g.large", 4, 720)]
    public void ResolveConnectionLimits_RollingDeployDoubleTasks_StaysWithinApplicationBudget(
        string instanceClass, int tasks, int expectedMaxConnections)
    {
        var limits = PostgresDataSourceFactory.ResolveConnectionLimits(Configuration(
            (DeploymentTaskCount.MaxTasksKey, tasks.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            (DeploymentConnectionPoolSizing.DatabaseInstanceClassKey, instanceClass)));

        var rolloutPeak = (long)2 * tasks *
            ((DeploymentConnectionPoolSizing.PoolsPerTask * limits.MaxConnectionPoolSize) +
             DeploymentConnectionPoolSizing.ListenerConnectionsPerTask);
        rolloutPeak.Should().BeLessThanOrEqualTo((long)(expectedMaxConnections * DeploymentConnectionPoolSizing.ApplicationShare));
    }

    private static IConfiguration Configuration(params (string Key, string? Value)[] settings)
        => new ConfigurationBuilder()
            .AddInMemoryCollection(settings.Select(setting => new KeyValuePair<string, string?>(setting.Key, setting.Value)))
            .Build();
}
