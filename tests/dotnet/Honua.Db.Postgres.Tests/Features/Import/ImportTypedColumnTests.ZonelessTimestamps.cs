// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTest]
    [Operation(Operations.Import)]
    public async Task TypedTimestamp_WithoutOffsetInANonUtcSession_IsReadAsUtc()
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SET TIME ZONE 'Pacific/Honolulu';
            SELECT honua.import_typed_timestamptz('{"t":"2024-03-15 08:30:00"}', 't') = timestamptz '2024-03-15 08:30:00+00'
               AND honua.import_typed_timestamptz('{"t":"2024-03-15T08:30:00-10:00"}', 't') = timestamptz '2024-03-15 18:30:00+00';
            """;

        (await command.ExecuteScalarAsync()).Should().Be(true);
    }
}
