// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.StagedUploads;
using Honua.Infrastructure.StagedUploads;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Server.Tests.Features.StagedUploads;

[Collection("Unit")]
public sealed class StagedUploadOptionsValidatorTests
{
    [UnitTest]
    public void Validate_StagedSpaceSmallerThanOneFile_StopsStartup()
    {
        ValidateAtStartup(maxStagedBytes: 8).Should().NotThrow();
        ValidateAtStartup(maxStagedBytes: 7).Should().Throw<OptionsValidationException>().WithMessage("*MaxStagedBytes must be at least MaxFileBytes*");
    }

    [UnitTest]
    public void Validate_NoOpenSessionAllowed_Fails()
        => new StagedUploadOptionsValidator().Validate(null, new StagedUploadOptions { MaxOpenSessions = 0 }).Failed.Should().BeTrue();

    private static Action ValidateAtStartup(int maxStagedBytes)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["StagedUploads:MaxFileBytes"] = "8",
            ["StagedUploads:MaxStagedBytes"] = maxStagedBytes.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }).Build();
        var services = new ServiceCollection().AddStagedUploads(configuration).BuildServiceProvider();
        return () => services.GetRequiredService<IStartupValidator>().Validate();
    }
}
