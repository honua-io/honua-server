// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data;
using System.Data.Common;
using FluentAssertions;
using Honua.Core.Features.Scene.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Honua.Db.Postgres.Features.Scene;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Honua.Db.Postgres.UnitTests.Features.Scene;

public sealed class PostgresSceneDatasetRegistryProjectionTests
{
    [UnitTest]
    public void ProjectToServing_PreservesEditionGateFromRecord()
    {
        var registry = new PostgresSceneDatasetRegistry(
            new UnusedConnectionProvider(),
            new StubHostEnvironment(),
            NullLogger<PostgresSceneDatasetRegistry>.Instance);

        var gated = registry.ProjectToServing(BuildRecord("gated-scene", "enterprise"));
        var open = registry.ProjectToServing(BuildRecord("open-scene", null));

        gated.EditionGate.Should().Be("enterprise");
        open.EditionGate.Should().BeNull();
    }

    private static SceneDatasetRecord BuildRecord(string id, string? editionGate) => new()
    {
        DatasetId = Guid.NewGuid(),
        Id = id,
        Name = id,
        AssetRoot = "/scenes/" + id,
        EditionGate = editionGate,
        CreatedBy = "test",
    };

    private sealed class UnusedConnectionProvider : IPrimaryDatabaseConnectionProvider
    {
        public string GetConnectionString() => throw new NotSupportedException();

        public Task<T> ExecuteWithDeadlockRetryAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task ExecuteWithDeadlockRetryAsync(Func<Task> operation, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<(DbConnection Connection, DbTransaction Transaction)> OpenTransactionAsync(
            IsolationLevel isolationLevel = IsolationLevel.RepeatableRead,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class StubHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "Honua.Tests";
        public string ContentRootPath { get; set; } = Path.GetTempPath();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
