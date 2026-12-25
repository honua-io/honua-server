// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;
using Honua.Core.Features.Import.Domain;

namespace Honua.Core.Features.FileImport.Services;

// What one feature of an XML format may hold. The vertices of all its parts count together, and so does the
// text of all its attributes, because each part and each attribute alone can be within its own limit.
internal sealed class XmlFeatureBudget(ImportLimits limits, string formatLabel)
{
    private const int AttributeOverheadCharacters = 64;

    private readonly long _maxCharacters = limits.MaxSingleFeatureBytes / sizeof(char);
    private long _vertices;
    private long _rings;
    private long _characters;

    public void AddVertices(int count)
    {
        EnsureRoomForVertices(count);
        _vertices += count;
    }

    public void EnsureRoomForVertices(int count)
    {
        if (limits.MaxVertices > 0 && _vertices + count > limits.MaxVertices)
        {
            throw new UnreadableGeometryException(string.Create(
                CultureInfo.InvariantCulture,
                $"the geometry has more vertices than the import limit ({limits.MaxVertices:N0})"));
        }
    }

    public void AddRing()
    {
        _rings++;
        if (limits.MaxRings > 0 && _rings > limits.MaxRings)
        {
            throw new UnreadableGeometryException(string.Create(
                CultureInfo.InvariantCulture,
                $"the geometry has more rings than the import limit ({limits.MaxRings:N0})"));
        }
    }

    public void AddAttribute(string? name) => AddText(AttributeOverheadCharacters + (name?.Length ?? 0));

    public void AddText(int characters)
    {
        _characters += characters;
        if (_maxCharacters > 0 && _characters > _maxCharacters)
        {
            throw new InvalidDataException(string.Create(
                CultureInfo.InvariantCulture,
                $"The attributes of a single {formatLabel} feature exceed the maximum in-memory size of {limits.MaxSingleFeatureBytes:N0} bytes."));
        }
    }
}
