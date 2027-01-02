// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.FileImport;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

public partial class CrsDetectionServiceTests
{
    [Fact]
    public async Task ValidateSridAsync_WhenDatabaseFails_PropagatesExceptionInsteadOfReturningFalse()
    {
        var dbError = new NpgsqlException("database unavailable");
        var provider = CreateFailingProvider(dbError);
        var service = new CrsDetectionService(provider, NullLogger<CrsDetectionService>.Instance);

        var act = () => service.ValidateSridAsync(4326);

        (await act.Should().ThrowAsync<NpgsqlException>()).Which.Should().BeSameAs(dbError);
    }
}
