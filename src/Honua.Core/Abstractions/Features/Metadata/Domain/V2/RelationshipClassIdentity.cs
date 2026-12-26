// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Core.Features.Metadata.Domain.V2;

// Compares the two sides of a relationship class consistently across import id allocation
// and service metadata resolution: key field names and cardinality ignore letter case,
// while preserving the original key field casing for display in service metadata.
public sealed class RelationshipClassIdentity : IEquatable<RelationshipClassIdentity>
{
    public required string OriginResourceId { get; init; }

    public required string DestinationResourceId { get; init; }

    public required string OriginPrimaryKey { get; init; }

    public required string OriginForeignKey { get; init; }

    public required string Cardinality { get; init; }

    public required bool Composite { get; init; }

    public bool Equals(RelationshipClassIdentity? other)
        => other is not null
            && string.Equals(OriginResourceId, other.OriginResourceId, StringComparison.Ordinal)
            && string.Equals(DestinationResourceId, other.DestinationResourceId, StringComparison.Ordinal)
            && string.Equals(OriginPrimaryKey, other.OriginPrimaryKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(OriginForeignKey, other.OriginForeignKey, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Cardinality, other.Cardinality, StringComparison.OrdinalIgnoreCase)
            && Composite == other.Composite;

    public override bool Equals(object? obj)
        => Equals(obj as RelationshipClassIdentity);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(OriginResourceId, StringComparer.Ordinal);
        hash.Add(DestinationResourceId, StringComparer.Ordinal);
        hash.Add(OriginPrimaryKey, StringComparer.OrdinalIgnoreCase);
        hash.Add(OriginForeignKey, StringComparer.OrdinalIgnoreCase);
        hash.Add(Cardinality, StringComparer.OrdinalIgnoreCase);
        hash.Add(Composite);
        return hash.ToHashCode();
    }

    public static bool operator ==(RelationshipClassIdentity? left, RelationshipClassIdentity? right)
        => Equals(left, right);

    public static bool operator !=(RelationshipClassIdentity? left, RelationshipClassIdentity? right)
        => !Equals(left, right);
}
