// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Db.Postgres.Features.FileImport;
using Npgsql;

namespace Honua.Db.Postgres.Tests.Features.Import;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class StreamingImportFailureCodeTests
{
    [Theory]
    [InlineData(PostgresErrorCodes.DependentObjectsStillExist, ImportFailureCodes.TargetHasDependencies, ImportFailureKind.Conflict)]
    [InlineData("HN409", ImportTableOwnershipException.Code, ImportFailureKind.Conflict)]
    [InlineData("2200H", ImportFailureCodes.TargetIdsExhausted, ImportFailureKind.Conflict)]
    [InlineData(PostgresErrorCodes.UniqueViolation, ImportValidationErrorCodes.DuplicateKey, ImportFailureKind.Unimportable)]
    [InlineData(PostgresErrorCodes.NotNullViolation, null, ImportFailureKind.Unimportable)]
    [InlineData(PostgresErrorCodes.UndefinedTable, ImportFailureCodes.ServerFault, ImportFailureKind.ServerFault)]
    public void DatabaseFailure_MapsToOneCodeAndAnswer(string sqlState, string? expectedCode, ImportFailureKind expectedKind)
    {
        var code = StreamingFileImportService.PostgresFailureCode(new PostgresException("detail", "ERROR", "ERROR", sqlState));

        code.Should().Be(expectedCode);
        ImportFailureCodes.KindOf(ImportResult.CreateFailure("parcels", SupportedFileFormat.GeoJson, "Import failed.", errorCode: code))
            .Should().Be(expectedKind);
    }
}
