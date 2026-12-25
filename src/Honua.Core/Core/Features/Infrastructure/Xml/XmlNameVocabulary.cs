// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Frozen;

namespace Honua.Core.Features.Infrastructure.Xml;

// The local names Honua's own code spells out as LINQ to XML names.
internal static class XmlNameVocabulary
{
    private const string ResourceName = "Honua.Core.XmlNameVocabulary.txt";

    private static readonly FrozenSet<string> _localNames = ReadLocalNames();

    public static bool Contains(string localName) => _localNames.Contains(localName);

    private static FrozenSet<string> ReadLocalNames()
    {
        using var stream = typeof(XmlNameVocabulary).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The embedded resource '{ResourceName}' is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToFrozenSet(StringComparer.Ordinal);
    }
}
