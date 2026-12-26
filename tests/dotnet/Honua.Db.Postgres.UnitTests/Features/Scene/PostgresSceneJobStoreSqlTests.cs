// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Db.Postgres.Features.Scene;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.UnitTests.Features.Scene;

public sealed class PostgresSceneJobStoreSqlTests
{
    [UnitTest]
    public void UpsertSql_EnforcesMonotonicStatusTransitions()
    {
        PostgresSceneJobStore.UpsertSql.Should().Contain(
            "WHERE scene_jobs.status NOT IN ('succeeded', 'failed', 'cancelled')");
        PostgresSceneJobStore.UpsertSql.Should().Contain(
            "AND NOT (scene_jobs.status = 'running' AND EXCLUDED.status = 'queued')");
    }
}
