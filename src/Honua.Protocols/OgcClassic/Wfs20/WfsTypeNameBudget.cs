// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Protocols.Ogc.Classic.Wfs20;

// Bounds the type names one request may carry. Binding can replace a one-letter prefix with a long service
// name, so the limits apply to the bound names of every TypeName and Query element together.
internal sealed class WfsTypeNameBudget
{
    internal const int MaxNames = 256;
    internal const int MaxBoundLength = 16_384;

    private int _names;
    private int _boundLength;

    public void ChargeName()
    {
        if (++_names > MaxNames)
        {
            throw new ArgumentException(
                $"WFS typeNames list exceeds the maximum allowed count of {MaxNames} entries.");
        }
    }

    public void ChargeLength(int length)
    {
        _boundLength += length;
        if (_boundLength > MaxBoundLength)
        {
            throw new ArgumentException(
                $"Bound WFS typeNames list exceeds the maximum allowed length of {MaxBoundLength} characters.");
        }
    }
}
