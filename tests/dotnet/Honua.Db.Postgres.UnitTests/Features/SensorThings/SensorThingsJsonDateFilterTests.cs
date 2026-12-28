// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Queries.Filters;
using Honua.Db.Postgres.Features.Infrastructure.Migrations;
using Honua.Db.Postgres.Features.SensorThings;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.SensorThings;

public sealed class SensorThingsJsonDateFilterTests
{
    [UnitTest]
    public void TranslateFilter_JsonMemberComparedWithDateTimeLiteral_UsesSafeTimestamptzCast()
    {
        var store = CreateStore();
        var instant = new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
        var expression = new BinaryExpression(
            new PropertyReference("properties/installedAt"),
            BinaryOperator.GreaterThan,
            new Literal(instant, LiteralType.DateTime));

        var fragment = store.TranslateFilter("Things", expression);

        fragment.Sql.Should().Contain("jsonb_typeof(");
        fragment.Sql.Should().Contain("pg_input_is_valid(");
        fragment.Sql.Should().Contain("'timestamptz'");
        fragment.Sql.Should().Contain("::timestamptz");
        fragment.Sql.Should().NotContain("::numeric");
        fragment.Parameters.Should().ContainSingle().Which.Should().Be(instant);
    }

    [UnitTest]
    public void TranslateFilter_DateLiteralOnLeftOfJsonMember_UsesSafeDateCast()
    {
        var store = CreateStore();
        var date = new DateOnly(2026, 3, 1);
        var expression = new BinaryExpression(
            new Literal(date, LiteralType.Date),
            BinaryOperator.LessThanOrEqual,
            new PropertyReference("properties/installedDate"));

        var fragment = store.TranslateFilter("Things", expression);

        fragment.Sql.Should().Contain("pg_input_is_valid(");
        fragment.Sql.Should().Contain("'date'");
        fragment.Sql.Should().Contain("::date");
        fragment.Sql.Should().NotContain("::numeric");
        fragment.Sql.Should().StartWith("(@p0 <=");
        fragment.Parameters.Should().ContainSingle().Which.Should().Be(date);
    }

    [UnitTest]
    public void TranslateFilter_ObservationResultComparedWithDateTimeLiteral_UsesSafeTimestamptzCast()
    {
        var store = CreateStore();
        var instant = new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero);
        var expression = new BinaryExpression(
            new PropertyReference("result"),
            BinaryOperator.Equal,
            new Literal(instant, LiteralType.DateTime));

        var fragment = store.TranslateFilter("Observations", expression);

        fragment.Sql.Should().Contain("pg_input_is_valid(");
        fragment.Sql.Should().Contain("::timestamptz");
        fragment.Sql.Should().NotContain("::numeric");
        fragment.Parameters.Should().ContainSingle().Which.Should().Be(instant);
    }

    [UnitTest]
    public void TranslateFilter_JsonMemberComparedWithNumberLiteral_StillUsesNumericCast()
    {
        var store = CreateStore();
        var expression = new BinaryExpression(
            new PropertyReference("properties/count"),
            BinaryOperator.GreaterThan,
            new Literal(5L, LiteralType.Number));

        var fragment = store.TranslateFilter("Things", expression);

        fragment.Sql.Should().Contain("::numeric");
        fragment.Sql.Should().NotContain("pg_input_is_valid(");
        fragment.Parameters.Should().ContainSingle().Which.Should().Be(5L);
    }

    private static PostgresObservationStore CreateStore()
    {
        var connectionProvider = Substitute.For<IAdoNetDatabaseConnectionProvider>();
        var schemaGuard = Substitute.For<IDatabaseSchemaGuard>();
        var manifest = new PostgresCoreSchemaMigrationManifest(
            "Honua.Server",
            "Honua.Server.Migrations.031_CreateMetadataV2Snapshot.sql",
            "Honua.Server.Migrations.034_CreateMetadataV2ReleasePackages.sql",
            "Honua.Server.Migrations.055_SetRasterDataExternalStorage.sql",
            "Honua.Server.Migrations.059_CreateSensorThings.sql",
            "Honua.Server.Migrations.063_CreateRasterOverviews.sql",
            "Honua.Server.Migrations.064_CreateRasterFootprints.sql",
            "Honua.Server.Migrations.109_AdoptConfiguredGuardedSchema.sql",
            "Honua.Server.Migrations.110_PreserveGovernedLineage.sql",
            sensorThingsSensingMigration: "Honua.Server.Migrations.059_CreateSensorThings.sql");
        return new PostgresObservationStore(connectionProvider, schemaGuard, manifest);
    }
}
