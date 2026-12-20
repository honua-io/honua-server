// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Import.FileImport.Durable;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Import;

public sealed class FileImportJobParametersLoadModeTests
{
    [UnitTheory]
    [InlineData("Replace", null, ImportLoadMode.Replace)]
    [InlineData("Replace", "true", ImportLoadMode.Replace)]
    [InlineData("Replace", "false", ImportLoadMode.CreateOnly)]
    [InlineData("Append", "false", ImportLoadMode.Append)]
    public void QueuedJob_WithTheEarlierOverwriteFlag_NeverReplacesATableItWasNotAskedToReplace(
        string loadMode, string? overwriteExisting, ImportLoadMode expected)
    {
        var parameters = FileImportJobParameters.Build(
            new ImportRequest { FileName = "stores.csv", TableName = "stores", CloudFileId = "uploads/stores.csv" }, 42);
        parameters[FileImportJobParameters.LoadMode] = loadMode;
        if (overwriteExisting is not null)
        {
            parameters["import.overwrite_existing"] = overwriteExisting;
        }

        FileImportJobParameters.TryParse(parameters, out var parsed, out _, out var error).Should().BeTrue(error);
        parsed!.LoadMode.Should().Be(expected);
    }

    [UnitTheory]
    [InlineData("999")]
    [InlineData("-1")]
    public void QueuedJob_WithAnUndefinedLoadModeNumber_IsRejected(string loadMode)
    {
        var parameters = FileImportJobParameters.Build(
            new ImportRequest { FileName = "stores.csv", TableName = "stores", CloudFileId = "uploads/stores.csv" }, 42);
        parameters[FileImportJobParameters.LoadMode] = loadMode;

        FileImportJobParameters.TryParse(parameters, out _, out _, out var error).Should().BeFalse();
        error.Should().Contain("is not a known load mode");
    }
}
