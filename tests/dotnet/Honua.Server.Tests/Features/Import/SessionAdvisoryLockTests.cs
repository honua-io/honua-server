// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Server.Tests.Features.Import;

public sealed class SessionAdvisoryLockTests
{
    [UnitTest]
    public async Task DisposeAsync_ConnectionClosedByAnEarlierFailure_LeavesTheOriginalErrorStanding()
    {
        await using var connection = new NpgsqlConnection("Host=localhost;Database=unused");
        await using var sessionLock = new ImportedDatasetSpatialMetadata.SessionLock(connection, "public.table");

        var dispose = async () => await sessionLock.DisposeAsync();

        await dispose.Should().NotThrowAsync();
    }
}
