// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Xunit.Abstractions;
using Xunit.Sdk;

namespace Honua.TestKit.Attributes;

[TraitDiscoverer("Honua.TestKit.Attributes.SecurityTestDiscoverer", "Honua.TestKit.Abstractions")]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class SecurityTestAttribute : Attribute, ITraitAttribute
{
    public SecurityTestAttribute()
    {
    }

    public SecurityTestAttribute(string description)
    {
        Description = description;
    }

    public string? Description { get; }
}

public sealed class SecurityTestDiscoverer : ITraitDiscoverer
{
    public IEnumerable<KeyValuePair<string, string>> GetTraits(IAttributeInfo traitAttribute)
    {
        return [new KeyValuePair<string, string>("Category", "Security")];
    }
}
