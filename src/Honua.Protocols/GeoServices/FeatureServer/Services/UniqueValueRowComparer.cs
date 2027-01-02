// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;

namespace Honua.Protocols.GeoServices.FeatureServer.Services;

internal sealed class UniqueValueRowComparer : IEqualityComparer<ImmutableArray<string?>>
{
    public static readonly UniqueValueRowComparer Instance = new();

    public bool Equals(ImmutableArray<string?> x, ImmutableArray<string?> y)
    {
        if (x.Length != y.Length)
        {
            return false;
        }

        for (var i = 0; i < x.Length; i++)
        {
            if (!string.Equals(x[i], y[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    public int GetHashCode(ImmutableArray<string?> obj)
    {
        var hash = new HashCode();
        foreach (var value in obj)
        {
            hash.Add(value is not null);
            hash.Add(value, StringComparer.Ordinal);
        }

        return hash.ToHashCode();
    }
}
