// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.Mobile.FieldCollection;

namespace Honua.Postgres.UnitTests.Features.Mobile.FieldCollection;

[Trait("Tier", "Fast")]
public sealed class PostgresFieldCollectionSyncStoreRollbackTests
{
    [Fact]
    public async Task RollbackWithoutMaskingAsync_WhenRollbackThrows_DoesNotThrowAndPassesNoneToken()
    {
        CancellationToken? observedToken = null;

        var act = () => PostgresFieldCollectionSyncStore.RollbackWithoutMaskingAsync(token =>
        {
            observedToken = token;
            return Task.FromException(new InvalidOperationException("connection dropped during rollback"));
        });

        await act.Should().NotThrowAsync();
        observedToken.Should().Be(CancellationToken.None);
    }

    [Fact]
    public async Task RollbackWithoutMaskingAsync_InsideCatch_PreservesOriginalException()
    {
        var original = new TimeoutException("query timed out");

        var thrown = await Assert.ThrowsAsync<TimeoutException>(async () =>
        {
            try
            {
                throw original;
            }
            catch
            {
                await PostgresFieldCollectionSyncStore.RollbackWithoutMaskingAsync(
                    _ => Task.FromException(new InvalidOperationException("rollback failed")));
                throw;
            }
        });

        thrown.Should().BeSameAs(original);
    }
}
