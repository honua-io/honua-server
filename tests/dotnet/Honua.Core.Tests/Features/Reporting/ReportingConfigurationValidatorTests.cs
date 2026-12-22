// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Reporting;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;
using Microsoft.Extensions.Configuration;

namespace Honua.Core.Tests.Features.Reporting;

[Protocol(ProtocolNames.TestQuality)]
public sealed class ReportingConfigurationValidatorTests
{
    [UnitTest]
    [Operation(Operations.Metadata)]
    public void Validate_SettingsForAModelWrittenNarrative_DoNotGateStartup()
    {
        var options = Bind(new()
        {
            ["Reporting:Narrative:Enabled"] = "true",
            ["Reporting:Narrative:Provider"] = "unsupported",
            ["Reporting:Narrative:Endpoint"] = "",
        });

        var result = new ReportingConfigurationValidator().Validate(name: null, options);

        result.Succeeded.Should().BeTrue("reports are written without a model, so no provider setting is read");
    }

    [UnitTest]
    [Operation(Operations.Metadata)]
    public void Validate_MaxTableRowsOutOfRange_FailsStartup()
    {
        var options = Bind(new() { ["Reporting:MaxTableRows"] = "0" });

        var result = new ReportingConfigurationValidator().Validate(name: null, options);

        result.Failures.Should().ContainMatch("*Reporting:MaxTableRows*");
    }

    private static ReportingConfiguration Bind(Dictionary<string, string?> settings)
        => new ConfigurationBuilder().AddInMemoryCollection(settings).Build()
            .GetSection(ReportingConfiguration.SectionName).Get<ReportingConfiguration>()!;
}
