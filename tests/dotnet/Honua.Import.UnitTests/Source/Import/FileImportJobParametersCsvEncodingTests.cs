// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.AuditLog.Abstractions;
using Honua.Core.Features.Import.Domain;
using Honua.Import.FileImport.Durable;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Import;

public sealed class FileImportJobParametersCsvEncodingTests
{
    [UnitTest]
    public void JobParameters_CarryTheCsvEncodingToTheWorker()
    {
        var request = CloudRequest(new CsvImportOptions { Encoding = "windows-1252" });

        var parameters = FileImportJobParameters.Build(request, 42);

        FileImportJobParameters.TryParse(parameters, out var parsed, out _, out var error).Should().BeTrue(error);
        parsed!.CsvOptions.Should().Be(new CsvImportOptions { Encoding = "windows-1252" });
    }

    [UnitTest]
    public void JobParameters_CarryTheRequesterCredentialTypeToTheWorker()
    {
        var request = CloudRequest(new CsvImportOptions { Encoding = "utf-8" }) with
        {
            RequestedBy = "api-key:7f3a",
            RequestedByType = AuditActorType.ApiKey,
        };

        var parameters = FileImportJobParameters.Build(request, 42);

        FileImportJobParameters.TryParse(parameters, out var parsed, out _, out var error).Should().BeTrue(error);
        parsed!.RequestedByType.Should().Be(AuditActorType.ApiKey);
    }

    [UnitTest]
    public void JobParameters_RejectCsvOptionsBeyondTheEncodingAndCoordinateColumns()
    {
        var act = () => FileImportJobParameters.Build(
            CloudRequest(new CsvImportOptions { Encoding = "windows-1252", AddressColumn = "address" }), 1);

        act.Should().Throw<NotSupportedException>();
    }

    private static ImportRequest CloudRequest(CsvImportOptions csvOptions) => new()
    {
        FileName = "stores.csv",
        TableName = "stores",
        CloudFileId = "uploads/stores.csv",
        CsvOptions = csvOptions
    };
}
