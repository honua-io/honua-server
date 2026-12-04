// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class ImportTypedColumnTests
{
    [IntegrationTheory]
    [Operation(Operations.Import)]
    [InlineData("parcels.zip")]
    [InlineData("doc.kmz")]
    public async Task ImportFileAsync_NotAZipArchive_SaysSoInPlainWords(string fileName)
    {
        var imported = await TryImportAsync(new ImportSource("not_zip", fileName, Encoding.UTF8.GetBytes("<kml>not a zip</kml>")));

        imported.Result.Success.Should().BeFalse();
        imported.Result.ErrorMessage.Should().Be(
            "The file is not a valid zip archive, or it is incomplete. Create the zip again and upload it again.");
    }

    [IntegrationTheory]
    [Operation(Operations.Import)]
    [InlineData("parcels.zip")]
    [InlineData("layers.gpkg")]
    public async Task ImportFileAsync_EmptyFile_SaysTheFileIsEmpty(string fileName)
    {
        var imported = await TryImportAsync(new ImportSource("empty", fileName, []));

        imported.Result.Success.Should().BeFalse();
        imported.Result.ErrorMessage.Should().Be("The uploaded file is empty.");
    }
}
