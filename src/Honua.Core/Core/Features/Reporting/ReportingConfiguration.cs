// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Infrastructure.ServiceRegistration;

namespace Honua.Core.Features.Reporting;

public sealed class ReportingConfiguration
{
    public const string SectionName = "Reporting";

    public bool Enabled { get; set; } = true;

    public int MaxTableRows { get; set; } = 500;

    public ReportingCacheConfiguration Cache { get; set; } = new();
}

public sealed class ReportingCacheConfiguration
{
    // The rendered-body cache TTL is capped by result-package retention so a cached report cannot outlive its source.
    public int TtlMinutes { get; set; } = 60;

    public int MaxEntries { get; set; } = 1024;
}

public sealed class ReportingConfigurationValidator : ConfigurationValidator<ReportingConfiguration>
{
    protected override void PerformFeatureSpecificValidation(ReportingConfiguration options, List<string> errors)
    {
        ValidateRange(options.MaxTableRows, 1, 100_000, "Reporting:MaxTableRows", errors);
        ValidateRange(options.Cache.TtlMinutes, 1, 24 * 60, "Reporting:Cache:TtlMinutes", errors);
        ValidateRange(options.Cache.MaxEntries, 1, 100_000, "Reporting:Cache:MaxEntries", errors);
    }
}
