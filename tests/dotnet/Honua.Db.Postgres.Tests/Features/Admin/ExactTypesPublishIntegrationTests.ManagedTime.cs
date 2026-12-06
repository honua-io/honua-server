// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Admin;

public sealed partial class ExactTypesPublishIntegrationTests
{
    [IntegrationTheory]
    [InlineData("2010-03-01", "2010-03-01T00:00:00Z")]
    [InlineData("2010-03-01T12:00:00", "2010-03-01T12:00:00Z")]
    [InlineData("2010-03-01 12:00:00.250", "2010-03-01T12:00:00.25Z")]
    [InlineData("2010-03-01T12:00:00Z", "2010-03-01T12:00:00Z")]
    [InlineData("2010-03-01T12:00:00-10:00", "2010-03-01T22:00:00Z")]
    [InlineData("2010-03-01T12:00:00+0530", "2010-03-01T06:30:00Z")]
    [InlineData("1267401600000", "2010-03-01T00:00:00Z")]
    public async Task ManagedTimeExpression_NonUtcSession_ReadsZonelessValuesAsUtc(string stored, string expected)
    {
        await using var connection = await fixture.DataSource.OpenConnectionAsync();
        await using (var zone = new NpgsqlCommand("SET TIME ZONE 'Pacific/Honolulu'", connection))
        {
            await zone.ExecuteNonQueryAsync();
        }

        await using var command = new NpgsqlCommand(
            $"SELECT {PostgreSqlLayerPublishingService.ManagedTimeExpression("@stored::text")}", connection);
        command.Parameters.AddWithValue("stored", stored);

        var instant = (DateTime)(await command.ExecuteScalarAsync())!;

        Assert.Equal(DateTimeOffset.Parse(expected, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime, instant);
    }
}
