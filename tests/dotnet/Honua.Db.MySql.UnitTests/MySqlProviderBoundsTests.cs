// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Data.Common;
using System.Diagnostics;
using Honua.Core.Features.Catalog.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.Core.Features.Security.Abstractions;
using Honua.Db.MySql.Features.FeatureStore;
using Honua.Db.MySql.Features.FeatureStore.Services;
using Honua.Db.MySql.Features.Infrastructure;
using Honua.Db.MySql.Features.Security;
using Honua.TestKit.Attributes;
using Honua.Tests.ProviderUnitSupport;
using Microsoft.Extensions.Logging.Abstractions;
using CoreSslMode = Honua.Core.Features.Security.Domain.SslMode;

namespace Honua.Db.MySql.Tests;

[Trait("Tier", "Fast")]
public sealed class MySqlProviderBoundsTests
{
    private const int TestLayerId = 1;

    private static MySqlLayerMappingRegistry CreateRegistry()
        => new([
            new MySqlLayerMapping
            {
                LayerId = TestLayerId,
                TableName = "parcels",
                GeometryColumn = "geom",
                PrimaryKeyColumn = "id",
                Srid = 4326,
                AttributeColumns = ["name"],
                GeometryType = GeometryType.Point,
            }
        ]);

    [UnitTest]
    public void TryComputeNextOffset_OverflowAndNegative_HandledSafely()
    {
        Assert.Null(MySqlFeatureStore.TryComputeNextOffset(int.MaxValue, emitted: 1));
        Assert.Equal(2, MySqlFeatureStore.TryComputeNextOffset(-5, emitted: 2));
    }

    [UnitTest]
    public async Task GetExtentAsync_NullMinY_ReturnsNullInsteadOfThrowing()
    {
        var provider = new ScriptedConnectionProvider(new ScriptedDbConnection([[1.0, DBNull.Value, 3.0, 4.0]]));
        var dataAccess = new MySqlFeatureDataAccess(provider, CreateRegistry(), null, NullLogger<MySqlFeatureDataAccess>.Instance);

        var extent = await dataAccess.GetExtentAsync(TestLayerId, new ParameterizedQuery("SELECT 1", []), new FeatureQuery(), CancellationToken.None);

        Assert.Null(extent);
    }

    [UnitTest]
    public async Task ExecuteCountQueryAsync_DbException_DoesNotLeakExceptionMessageToActivity()
    {
        Activity? captured = null;
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Honua.MySql.FeatureDataAccess",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => captured = activity,
        };
        ActivitySource.AddActivityListener(listener);

        var provider = new ScriptedConnectionProvider(new ScriptedDbConnection([], new TestDbException("secret-sql-token")));
        var dataAccess = new MySqlFeatureDataAccess(provider, CreateRegistry(), null, NullLogger<MySqlFeatureDataAccess>.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => dataAccess.ExecuteCountQueryAsync(new ParameterizedQuery("SELECT COUNT(*)", []), new FeatureQuery(), TestLayerId, CancellationToken.None));

        Assert.NotNull(captured);
        Assert.Equal(ActivityStatusCode.Error, captured!.Status);
        Assert.True(string.IsNullOrEmpty(captured.StatusDescription));
    }

    [UnitTheory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void BuildConnectionString_InvalidPort_ThrowsArgumentOutOfRangeException(int port)
    {
        var driver = new MySqlConnectionDriver(NullLogger<MySqlConnectionDriver>.Instance);
        var target = new ConnectionTarget("db.example.com", port, "gis", "reader", "pw", CoreSslMode.Require);

        Assert.Throws<ArgumentOutOfRangeException>(() => driver.BuildConnectionString(target));
    }

    private sealed class TestDbException(string message) : DbException(message);
}
