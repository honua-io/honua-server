// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Microsoft.Extensions.Options;

namespace Honua.Server.Features.Admin.LayerUsage;

internal static class LayerUsageOptionsReader
{
    // Null when a value cannot be read, so a mistyped setting stops usage recording and nothing else.
    public static LayerUsageOptions? ReadOrNull(this IOptionsMonitor<LayerUsageOptions> options)
    {
        try
        {
            return options.CurrentValue;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}
