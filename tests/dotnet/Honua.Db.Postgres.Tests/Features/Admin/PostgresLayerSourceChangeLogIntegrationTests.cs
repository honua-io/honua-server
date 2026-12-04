// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.Admin.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Db.Postgres.Features.Admin;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Admin;

[Collection("Database")]
public sealed class PostgresLayerSourceChangeLogIntegrationTests(PostgresFixture fixture)
{
    private readonly IAdoNetDatabaseConnectionProvider _provider = Substitute.For<IAdoNetDatabaseConnectionProvider>();

    [IntegrationTest]
    public async Task Record_RepeatedForARecordedLayer_WritesOnceUntilCleared()
    {
        _provider.OpenConnectionAsync(Arg.Any<CancellationToken>()).Returns(call => OpenAsync(call.Arg<CancellationToken>()));
        _provider.GetConnectionString().Returns(fixture.ConnectionString);
        var log = new PostgresLayerSourceChangeLog(_provider, "honua");
        var change = new LayerSourceChange(Random.Shared.Next(1_000_000, int.MaxValue), ["population"]);

        await log.RecordAsync(change, CancellationToken.None);
        await log.RecordAsync(change, CancellationToken.None);
        _provider.Received(1).GetConnectionString();
        await log.ClearAsync(change.StorageLayerId, CancellationToken.None);
        await log.RecordAsync(change with { Columns = ["name"] }, CancellationToken.None);

        (await log.FindAsync(change.StorageLayerId, CancellationToken.None))!.Columns.Should().Equal("name");
        await log.ClearAsync(change.StorageLayerId, CancellationToken.None);
    }

    private async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
        => await fixture.DataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
}
