// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Import.Domain;
using Honua.Core.Features.Migration.Domain;
using Honua.Core.Features.FileImport.Domain;

namespace Honua.Core.Tests.Features.Import;

public sealed class ImportRequestTests
{
    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_WhenCloudFileIdIsWhitespaceAndNoFileStream_Throws()
    {
        var request = new ImportRequest
        {
            FileName = "data.geojson",
            TableName = "table",
            CloudFileId = "   "
        };

        Action act = () => request.Validate();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Either FileStream, CloudFileId, LocalFilePath, or ObjectStoreUri must be provided*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_WhenFileStreamProvidedAndCloudFileIdWhitespace_DoesNotThrow()
    {
        using var stream = new MemoryStream();
        var request = new ImportRequest
        {
            FileName = "data.geojson",
            TableName = "table",
            FileStream = stream,
            CloudFileId = "   "
        };

        Action act = () => request.Validate();

        act.Should().NotThrow();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_WhenFileStreamAndCloudFileIdProvided_Throws()
    {
        using var stream = new MemoryStream();
        var request = new ImportRequest
        {
            FileName = "data.geojson",
            TableName = "table",
            FileStream = stream,
            CloudFileId = "cloud-id"
        };

        Action act = () => request.Validate();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Only one of FileStream, CloudFileId, LocalFilePath, or ObjectStoreUri should be provided*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void UsesCloudStorage_WhenCloudFileIdWhitespace_ReturnsFalse()
    {
        var request = new ImportRequest
        {
            FileName = "data.geojson",
            TableName = "table",
            CloudFileId = "   "
        };

        request.UsesCloudStorage.Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_WhenLocalFilePathProvided_DoesNotThrow()
    {
        var request = new ImportRequest
        {
            FileName = "data.geojson",
            TableName = "table",
            LocalFilePath = "/tmp/honua-import-test.geojson"
        };

        Action act = () => request.Validate();

        act.Should().NotThrow();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void UsesLocalFile_WhenLocalFilePathWhitespace_ReturnsFalse()
    {
        var request = new ImportRequest
        {
            FileName = "data.geojson",
            TableName = "table",
            LocalFilePath = "   "
        };

        request.UsesLocalFile.Should().BeFalse();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void LoadMode_WhenNotStated_CreatesANewTableOnly()
    {
        var request = new ImportRequest
        {
            FileName = "data.geojson",
            TableName = "table"
        };

        request.LoadMode.Should().Be(ImportLoadMode.CreateOnly);
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_WhenMoreThanOneKeyField_DoesNotThrow()
    {
        using var stream = new MemoryStream();
        var request = new ImportRequest
        {
            FileName = "data.geojson",
            TableName = "table",
            FileStream = stream,
            LoadMode = ImportLoadMode.Upsert,
            KeyColumns = ["parcel", "unit"]
        };

        Action act = () => request.Validate();

        act.Should().NotThrow();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_WhenKeyColumnsRepeatAColumn_Throws()
    {
        using var stream = new MemoryStream();
        var request = new ImportRequest
        {
            FileName = "data.geojson",
            TableName = "table",
            FileStream = stream,
            LoadMode = ImportLoadMode.Upsert,
            KeyColumns = ["parcel", "parcel"]
        };

        Action act = () => request.Validate();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*repeat*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_WhenKeyColumnsContainWhitespace_Throws()
    {
        using var stream = new MemoryStream();
        var request = new ImportRequest
        {
            FileName = "data.geojson",
            TableName = "table",
            FileStream = stream,
            LoadMode = ImportLoadMode.Upsert,
            KeyColumns = ["parcel", " "]
        };

        Action act = () => request.Validate();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*empty*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_WhenKeyFieldNameHoldsAComma_Throws()
    {
        using var stream = new MemoryStream();
        var request = new ImportRequest
        {
            FileName = "data.geojson",
            TableName = "table",
            FileStream = stream,
            LoadMode = ImportLoadMode.Replace,
            KeyColumns = ["parcel,unit"]
        };

        Action act = () => request.Validate();

        act.Should().Throw<InvalidOperationException>().WithMessage("*comma*");
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_WhenUpsertNamesNoKeyField_LeavesTheStoredKeyToTheImport()
    {
        using var stream = new MemoryStream();
        var request = new ImportRequest
        {
            FileName = "data.geojson",
            TableName = "table",
            FileStream = stream,
            LoadMode = ImportLoadMode.Upsert
        };

        Action act = () => request.Validate();

        act.Should().NotThrow();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_WhenUpsertWithKeyColumns_DoesNotThrow()
    {
        using var stream = new MemoryStream();
        var request = new ImportRequest
        {
            FileName = "data.geojson",
            TableName = "table",
            FileStream = stream,
            LoadMode = ImportLoadMode.Upsert,
            KeyColumns = ["id"]
        };

        Action act = () => request.Validate();

        act.Should().NotThrow();
    }

    [Trait("Tier", "Fast")]
    [Fact]
    public void Validate_WhenAppendWithoutKeyColumns_DoesNotThrow()
    {
        using var stream = new MemoryStream();
        var request = new ImportRequest
        {
            FileName = "data.geojson",
            TableName = "table",
            FileStream = stream,
            LoadMode = ImportLoadMode.Append
        };

        Action act = () => request.Validate();

        act.Should().NotThrow();
    }
}
