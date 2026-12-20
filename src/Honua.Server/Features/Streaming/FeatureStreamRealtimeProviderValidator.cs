// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Capabilities;
using Honua.Server.Features.Realtime;
using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Streaming;

internal sealed class FeatureStreamRealtimeProviderValidator(IConfiguration configuration)
    : IValidateOptions<FeatureStreamOptions>
{
    internal const string FeatureStreamsCapabilityKey = "realtime.feature-streams";
    private const string DeploymentModeKey = "Deployment:Mode";
    private const string MultiNodeMode = "MultiNode";

    public ValidateOptionsResult Validate(string? name, FeatureStreamOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return ValidateConfiguration(configuration);
    }

    internal static ValidateOptionsResult ValidateConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        if (!CapabilityFlagOptions.IsExperimentalEnabled(configuration, FeatureStreamsCapabilityKey))
        {
            return ValidateOptionsResult.Success;
        }

        var deploymentMode = configuration[DeploymentModeKey];
        if (!string.Equals(deploymentMode, MultiNodeMode, StringComparison.OrdinalIgnoreCase))
        {
            return ValidateOptionsResult.Success;
        }

        if (!RealtimeServiceCollectionExtensions.UsesPostgresProvider(configuration))
        {
            return ValidateOptionsResult.Fail(
                "Multi-node feature streaming requires the cross-node PostgreSQL realtime provider. Set Realtime:Provider to postgres or auto.");
        }

        return ValidateOptionsResult.Success;
    }
}
