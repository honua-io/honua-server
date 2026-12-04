// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.FileImport.Domain;
using Honua.Core.Features.Import.Domain;
using Honua.Import.FileImport;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Import;

public sealed class ImportFailureProblemTests
{
    [UnitTheory]
    [InlineData(null, 422)]
    [InlineData(ImportValidationErrorCodes.GeometryMissing, 422)]
    [InlineData(ImportValidationErrorCodes.AllRowsFailed, 422)]
    [InlineData(ImportTableOwnershipException.Code, 409)]
    [InlineData(ImportValidationErrorCodes.TargetExists, 409)]
    [InlineData(ImportFailureCodes.TargetHasDependencies, 409)]
    [InlineData(ImportFailureCodes.TargetIdsExhausted, 409)]
    [InlineData(ImportFailureCodes.ServerFault, 500)]
    public void FailedImport_MapsItsErrorCodeToTheProblemStatus(string? errorCode, int expectedStatus)
    {
        var result = ImportResult.CreateFailure("parcels", SupportedFileFormat.GeoJson, "refused", errorCode: errorCode);

        ImportFailureProblem.StatusCodeFor(ImportFailureCodes.KindOf(result)).Should().Be(expectedStatus);
    }
}
