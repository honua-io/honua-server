// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.SensorThings;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.SensorThings;

public sealed class SensorThingsUpdateSqlTests
{
    [UnitTest]
    public void BuildUpdateEntitySql_MultipleAssignments_WithoutObservationTime_MatchesParameterizedUpdateShape()
    {
        var sql = PostgresObservationStore.BuildUpdateEntitySql(
            "\"honua\".sta_thing",
            [("name", "v0"), ("description", "v1")],
            observationPhenomenonTime: null);

        sql.Should().Be("UPDATE \"honua\".sta_thing SET name=@v0,description=@v1 WHERE id=@id");
    }

    [UnitTest]
    public void BuildUpdateEntitySql_WithObservationTime_AppendsPartitionKeyPredicate()
    {
        var sql = PostgresObservationStore.BuildUpdateEntitySql(
            "\"honua\".sta_observation",
            [("result_json", "v0"), ("phenomenon_time_end", "end"), ("result", "numericResult")],
            observationPhenomenonTime: new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));

        sql.Should().Be(
            "UPDATE \"honua\".sta_observation SET result_json=@v0,phenomenon_time_end=@end,result=@numericResult WHERE id=@id AND phenomenon_time=@observationPhenomenonTime");
    }

    [UnitTheory]
    [InlineData("name=1; DROP TABLE sta_thing --")]
    [InlineData("name\"bad")]
    [InlineData("")]
    public void BuildUpdateEntitySql_InvalidColumnIdentifier_ThrowsInvalidOperationException(string column)
    {
        var act = () => PostgresObservationStore.BuildUpdateEntitySql(
            "\"honua\".sta_thing",
            [(column, "v0")],
            observationPhenomenonTime: null);

        act.Should().Throw<InvalidOperationException>();
    }

    [UnitTheory]
    [InlineData("v0; DROP TABLE sta_thing --")]
    [InlineData("@v0")]
    [InlineData("")]
    public void BuildUpdateEntitySql_InvalidParameterIdentifier_ThrowsInvalidOperationException(string parameter)
    {
        var act = () => PostgresObservationStore.BuildUpdateEntitySql(
            "\"honua\".sta_thing",
            [("name", parameter)],
            observationPhenomenonTime: null);

        act.Should().Throw<InvalidOperationException>();
    }
}
