// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Db.Postgres.Features.FieldWorkflows;
using Honua.TestKit.Attributes;

namespace Honua.Db.Postgres.Tests.Features.FieldWorkflows;

public sealed class FieldSubmissionRecordReaderTests
{
    [UnitTheory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    public void HasValidationIssuesIn_EmptyOrNullPayload_ReturnsFalse(string? json)
    {
        var parsed = FieldSubmissionRecordReader.ParseJson(json);

        Assert.False(FieldSubmissionRecordReader.HasValidationIssuesIn(parsed));
    }

    [UnitTheory]
    [InlineData("""[{"code":"required"}]""")]
    [InlineData("""{"field":"invalid"}""")]
    public void HasValidationIssuesIn_NonEmptyPayload_ReturnsTrue(string json)
    {
        var parsed = FieldSubmissionRecordReader.ParseJson(json);

        Assert.True(FieldSubmissionRecordReader.HasValidationIssuesIn(parsed));
    }
}
