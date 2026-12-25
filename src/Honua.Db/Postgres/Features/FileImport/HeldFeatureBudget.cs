// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.InteropServices;
using System.Text.Json;
using NetTopologySuite.Features;

namespace Honua.Db.Postgres.Features.FileImport;

// Estimates the memory of features waiting to be handled together, so that a group ends at a size as well as at a row count.
internal sealed class HeldFeatureBudget(long maxBytes)
{
    private const int CoordinateBytes = 40;
    private long _bytes;

    public bool IsSpent => maxBytes > 0 && _bytes >= maxBytes;

    public void Add(IFeature feature)
    {
        _bytes += (long)(feature.Geometry?.NumPoints ?? 0) * CoordinateBytes;
        foreach (var value in feature.Attributes?.GetValues() ?? [])
        {
            _bytes += value switch
            {
                string text => text.Length * sizeof(char),
                byte[] binary => binary.Length,
                JsonElement { ValueKind: not JsonValueKind.Undefined } json => JsonMarshal.GetRawUtf8Value(json).Length,
                _ => 0
            };
        }
    }

    public void Reset() => _bytes = 0;
}
