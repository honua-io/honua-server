// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Scene.Domain;
using Honua.Db.Postgres.Features.Infrastructure.Caching;
using Honua.Db.Postgres.Features.Scene;
using Honua.TestKit;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NSubstitute;

namespace Honua.Db.Postgres.Tests.Features.Scene;

[Collection("Database")]
public sealed class PostgresSceneDatasetRegistryTests(PostgresFixture fixture)
{
    private const string VerticalExtentConstraint = "scene_datasets_vertical_extent";

    [IntegrationTheory]
    [InlineData(5.0, null)]
    [InlineData(null, 5.0)]
    public async Task RegisterAsync_OneSidedHeight_IsRejectedByTheVerticalExtentConstraint(double? zMin, double? zMax)
    {
        await using var database = await fixture.LeaseMigratedDatabaseAsync(nameof(PostgresSceneDatasetRegistryTests));
        using var connections = new CachingDatabaseConnectionProvider(
            database.DataSource, NullLogger<CachingDatabaseConnectionProvider>.Instance);
        var registry = new PostgresSceneDatasetRegistry(
            connections, Substitute.For<IHostEnvironment>(), NullLogger<PostgresSceneDatasetRegistry>.Instance);

        var paired = await registry.RegisterAsync(BuildScene("paired", new SceneExtent(-1, -1, 1, 1, -2.5, 40)));
        var registerOneSided = () => registry.RegisterAsync(BuildScene("one-sided", new SceneExtent(-1, -1, 1, 1, zMin, zMax)));

        var rejection = await registerOneSided.Should().ThrowAsync<PostgresException>();
        rejection.Which.SqlState.Should().Be(PostgresErrorCodes.CheckViolation);
        rejection.Which.ConstraintName.Should().Be(VerticalExtentConstraint);
        (await registry.GetAsync(paired.DatasetId))!.Extent.Should().Be(new SceneExtent(-1, -1, 1, 1, -2.5, 40));
    }

    private static SceneDatasetRecord BuildScene(string id, SceneExtent extent) => new()
    {
        Id = id,
        Name = id,
        AssetRoot = "/scenes/" + id,
        Extent = extent,
        CreatedBy = "test",
    };
}
