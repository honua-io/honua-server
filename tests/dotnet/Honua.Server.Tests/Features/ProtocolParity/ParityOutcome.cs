// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

namespace Honua.Server.Tests.Features.ProtocolParity;

// A protocol answer reduced to the canonical form every surface is compared in: feature ids, attribute
// values as invariant text and vertices in EPSG:4326, or a refusal.
public sealed record CanonicalFeature(long Id, IReadOnlyDictionary<string, string?> Attributes, IReadOnlyList<ParityVertex> Vertices);

public sealed record ParityRefusal(int Status, string Body, string? CorrelationId)
{
    public required bool IsStructured { get; init; }
}

public sealed record ParityOutcome(string Request, string Excerpt)
{
    public IReadOnlyList<CanonicalFeature>? Features { get; private init; }

    public ParityRefusal? Refusal { get; private init; }

    private const int MaxExcerptLength = 1500;

    public static ParityOutcome Answered(string request, string body, IReadOnlyList<CanonicalFeature> features)
        => new(request, Shorten(body)) { Features = features };

    public static ParityOutcome Refused(string request, ParityRefusal refusal)
        => new(request, Shorten(refusal.Body)) { Refusal = refusal };

    private static string Shorten(string body) => body.Length <= MaxExcerptLength ? body : body[..MaxExcerptLength] + "…";
}
