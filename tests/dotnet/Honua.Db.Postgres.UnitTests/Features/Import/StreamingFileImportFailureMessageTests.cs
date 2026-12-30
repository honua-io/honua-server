// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Db.Postgres.Features.FileImport;
using Honua.TestKit.Attributes;
using Npgsql;

namespace Honua.Db.Postgres.UnitTests.Features.Import;

public sealed class StreamingFileImportFailureMessageTests
{
    [UnitTest]
    public void FormatPostgresFailureMessage_LockNotAvailable_ExplainsAnotherImportOrPublish()
    {
        var exception = new PostgresException(
            "could not obtain lock on relation", "ERROR", "ERROR", PostgresErrorCodes.LockNotAvailable);

        var message = StreamingFileImportService.FormatPostgresFailureMessage(exception, "parcels");

        message.Should().Contain("another import or publish is currently using the target table");
        message.Should().Contain("retry after it finishes");
        message.Should().Contain("SQL state 55P03");
    }
}
