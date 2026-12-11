// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Admin.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Honua.Core.Configuration;

public sealed class EffectiveLimits
{
    private readonly LimitsOptions _configured;
    private readonly IRuntimeServerSettingsStore? _runtimeSettings;
    private LimitsOptions? _runtimeLimits;

    public EffectiveLimits(IOptions<LimitsOptions> limitsOptions, IRuntimeServerSettingsStore? runtimeSettings = null)
    {
        _configured = limitsOptions?.Value ?? throw new ArgumentNullException(nameof(limitsOptions));
        _runtimeSettings = runtimeSettings;
    }

    public LimitsOptions Current
    {
        get
        {
            if (_runtimeSettings?.Current?.DefaultMaxRecordCount is not { } runtimeMaximum)
            {
                return _configured;
            }

            var maximum = Math.Clamp(runtimeMaximum, 1, _configured.Query.MaxRecordCount);
            var cached = Volatile.Read(ref _runtimeLimits);
            if (cached?.Query.MaxRecordCount == maximum)
            {
                return cached;
            }

            var limits = _configured.WithQuery(_configured.Query.WithMaxRecordCount(maximum));
            Volatile.Write(ref _runtimeLimits, limits);
            return limits;
        }
    }

    public static LimitsOptions For(IServiceProvider? services)
        => services?.GetService<EffectiveLimits>()?.Current
            ?? services?.GetService<IOptions<LimitsOptions>>()?.Value
            ?? new LimitsOptions();
}
