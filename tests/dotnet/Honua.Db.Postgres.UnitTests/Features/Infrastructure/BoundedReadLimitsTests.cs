// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Db.Postgres.Features.Alerts;
using Honua.Db.Postgres.Features.Attachments;
using Honua.Db.Postgres.Features.FeatureStore.Services;
using Honua.Db.Postgres.Features.Forms;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Publishing;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Npgsql;

namespace Honua.Db.Postgres.UnitTests.Features.Infrastructure;

[Protocol(TestProtocols.TestQuality)]
public sealed class BoundedReadLimitsTests
{
    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Configure_SetsTimeoutAndMaxPlusOneParameter()
    {
        using var command = new NpgsqlCommand("SELECT 1 LIMIT @max_rows_plus_one");

        BoundedReadLimits.Configure(command, 250);

        command.CommandTimeout.Should().Be(BoundedReadLimits.DefaultListCommandTimeoutSeconds);
        command.Parameters["max_rows_plus_one"].Value.Should().Be(251);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void ConfigurePositional_SetsTimeoutAndMaxPlusOneParameter()
    {
        using var command = new NpgsqlCommand("SELECT 1 LIMIT $1");

        BoundedReadLimits.ConfigurePositional(command, 100);

        command.CommandTimeout.Should().Be(BoundedReadLimits.DefaultListCommandTimeoutSeconds);
        command.Parameters[0].Value.Should().Be(101);
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void EnsureWithinLimit_AllowsAtCapAndThrowsAboveCap()
    {
        var atCap = () => BoundedReadLimits.EnsureWithinLimit(10, 10, "Replica list");
        var overCap = () => BoundedReadLimits.EnsureWithinLimit(11, 10, "Replica list");

        atCap.Should().NotThrow();
        overCap.Should().Throw<InvalidOperationException>()
            .WithMessage("*Replica list*10*");
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void Configure_RejectsNonPositiveAndIntMaxValues()
    {
        using var command = new NpgsqlCommand("SELECT 1");

        var zero = () => BoundedReadLimits.Configure(command, 0);
        var max = () => BoundedReadLimits.Configure(command, int.MaxValue);

        zero.Should().Throw<ArgumentOutOfRangeException>();
        max.Should().Throw<ArgumentOutOfRangeException>();
    }

    [UnitTest]
    [Operation(Operations.TestInfrastructure)]
    public void PostgresStoreListQueries_IncludeDeterministicOrderAndLimitPlusOne()
    {
        PostgresAttachmentStore.BuildListSql("honua.attachments")
            .Should().Contain("ORDER BY created_at DESC")
            .And.Contain("LIMIT $3");
        PostgresReplicaRepository.ListByServiceSql
            .Should().Contain("ORDER BY created_at DESC, replica_id ASC")
            .And.Contain("LIMIT $2");
        PostgresFormPackageStore.BuildListPackagesSql("honua.form_packages")
            .Should().Contain("ORDER BY updated_at DESC, form_id")
            .And.Contain("LIMIT @max_rows_plus_one");
        PostgresFormPackageStore.BuildListVersionsSql("honua.form_package_versions")
            .Should().Contain("ORDER BY version DESC")
            .And.Contain("LIMIT @max_rows_plus_one");
        PostgresAlertRuleRepository.ActiveRulesByServiceSql
            .Should().Contain("ORDER BY layer_id, rule_id")
            .And.Contain("LIMIT @max_rows_plus_one");
        PostgresAlertRuleRepository.ActiveRulesByLayerSql
            .Should().Contain("ORDER BY layer_id, rule_id")
            .And.Contain("LIMIT @max_rows_plus_one");
        PostgresAlertRuleRepository.RulesByIdSql
            .Should().Contain("ORDER BY rule_id")
            .And.Contain("LIMIT @max_rows_plus_one");
        PostgresAlertRuleRepository.ZonesByIdSql
            .Should().Contain("ORDER BY zone_id")
            .And.Contain("LIMIT @max_rows_plus_one");
        PostgresDeploymentStore.BuildListSql("honua.promotion_deployments", "target_id = @target_id")
            .Should().Contain("ORDER BY updated_at DESC, deployment_id")
            .And.Contain("LIMIT @max_rows_plus_one");
        PostgresPublishedServiceStore.BuildListSql("honua.promotion_published_services", "source_id = @source_id")
            .Should().Contain("ORDER BY updated_at DESC, service_id")
            .And.Contain("LIMIT @max_rows_plus_one");
    }
}
