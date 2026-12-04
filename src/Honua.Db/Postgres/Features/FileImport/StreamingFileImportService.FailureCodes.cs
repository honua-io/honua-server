// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.Infrastructure;
using Npgsql;

namespace Honua.Db.Postgres.Features.FileImport;

internal sealed partial class StreamingFileImportService
{
    private const string IntegrityConstraintViolationClass = "23";
    private const string SequenceGeneratorLimitExceeded = "2200H";

    // Rows that break a table constraint are a data problem (no code, so 422); a target whose feature
    // ids ran out conflicts with the append (409); any other database error is the server's.
    private static string? PostgresFailureCode(PostgresException exception)
        => ImportTargetDependencies.IsFailure(exception) ? ImportTargetDependencies.Code
            : exception.SqlState == "HN409" ? ImportTableOwnershipException.Code
            : exception.SqlState == SequenceGeneratorLimitExceeded ? ImportFailureCodes.TargetIdsExhausted
            : exception.SqlState.StartsWith(IntegrityConstraintViolationClass, StringComparison.Ordinal) ? null
            : ImportFailureCodes.ServerFault;
}
