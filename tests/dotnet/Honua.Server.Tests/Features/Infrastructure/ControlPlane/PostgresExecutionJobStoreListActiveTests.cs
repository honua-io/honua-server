// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class PostgresExecutionJobStoreListActiveTests
{
    [UnitTheory]
    [InlineData(int.MinValue)]
    [InlineData(-5)]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task ListActiveAsync_NonPositiveLimit_ReturnsEmptyWithoutQueryingDatabase(int limit)
    {
        await using var dataSource = NpgsqlDataSource.Create("Host=127.0.0.1;Port=1;Database=unused;Username=unused");
        var store = new PostgresExecutionJobStore(
            new JobStoreDatabase(dataSource),
            Options.Create(new JobStoreOptions()),
            NullLogger<PostgresExecutionJobStore>.Instance);

        var result = await store.ListActiveAsync(kind: null, limit: limit);

        result.Should().BeEmpty();
    }
}
