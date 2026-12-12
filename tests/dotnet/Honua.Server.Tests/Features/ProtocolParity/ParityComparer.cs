// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Globalization;

namespace Honua.Server.Tests.Features.ProtocolParity;

// Compares one canonical protocol answer with the seed's expected answer and names every difference.
public static class ParityComparer
{
    private const double PlanarTolerance = 1e-5;
    private const double ElevationTolerance = 1e-3;
    private const int MaxReportedBodyLength = 400;
    private const int BadRequest = 400;

    public static IReadOnlyList<string> Differences(ParityLayer layer, ParityQuery query, ParityOutcome outcome)
        => query.ExpectsError() ? RefusalDifferences(outcome) : AnswerDifferences(layer, query, outcome);

    private static List<string> RefusalDifferences(ParityOutcome outcome)
    {
        if (outcome.Refusal is not { } refusal)
        {
            return [$"accepted the malformed limit and returned {outcome.Features!.Count} features instead of refusing it"];
        }

        var differences = new List<string>();
        if (refusal.Status != BadRequest)
        {
            differences.Add($"refused with status {refusal.Status}, not 400 for a malformed parameter");
        }

        if (string.IsNullOrWhiteSpace(refusal.Body))
        {
            differences.Add("refused with an empty body");
        }
        else if (!refusal.IsStructured)
        {
            differences.Add($"refused with an unstructured body: {Truncate(refusal.Body)}");
        }

        if (string.IsNullOrWhiteSpace(refusal.CorrelationId))
        {
            differences.Add("refused without a correlation id");
        }

        return differences;
    }

    private static List<string> AnswerDifferences(ParityLayer layer, ParityQuery query, ParityOutcome outcome)
    {
        if (outcome.Features is not { } features)
        {
            var refusal = outcome.Refusal!;
            return [$"refused a valid query with status {refusal.Status}: {Truncate(refusal.Body)}"];
        }

        var expectedIds = query.ExpectedIds(layer).Order().ToArray();
        var actualIds = features.Select(static feature => feature.Id).Order().ToArray();
        if (!expectedIds.SequenceEqual(actualIds))
        {
            return [$"returned ids [{string.Join(',', actualIds)}], expected [{string.Join(',', expectedIds)}]"];
        }

        var differences = new List<string>();
        foreach (var feature in features)
        {
            var seed = layer.Features.Single(candidate => candidate.Id == feature.Id);
            differences.AddRange(AttributeDifferences(layer, seed, feature));
            differences.AddRange(VertexDifferences(layer, seed, feature));
        }

        return differences;
    }

    private static IEnumerable<string> AttributeDifferences(ParityLayer layer, ParitySeedFeature seed, CanonicalFeature feature)
    {
        foreach (var field in layer.Fields)
        {
            var expected = ParityNormalizer.FromSeed(field, seed.Attributes[field.Name]);
            var actual = feature.Attributes.GetValueOrDefault(field.Name, ParityNormalizer.MissingField);
            if (!string.Equals(expected, actual, StringComparison.Ordinal))
            {
                yield return $"feature {seed.Id} field '{field.Name}' is {Show(actual)}, expected {Show(expected)}";
            }
        }
    }

    private static IEnumerable<string> VertexDifferences(ParityLayer layer, ParitySeedFeature seed, CanonicalFeature feature)
    {
        var expected = Ordered(seed.Vertices);
        var actual = Ordered(feature.Vertices);
        if (expected.Count != actual.Count)
        {
            yield return $"feature {seed.Id} has {actual.Count} vertices {Show(actual)}, expected {expected.Count} {Show(expected)}";
            yield break;
        }

        for (var index = 0; index < expected.Count; index++)
        {
            var (want, got) = (expected[index], actual[index]);
            if (!(Math.Abs(want.X - got.X) <= PlanarTolerance && Math.Abs(want.Y - got.Y) <= PlanarTolerance))
            {
                yield return $"feature {seed.Id} vertex {Show(got)} is not at {Show(want)} (EPSG:4326)";
            }
            else if (layer.HasZ && !(got.Z is { } z && Math.Abs(z - want.Z!.Value) <= ElevationTolerance))
            {
                yield return $"feature {seed.Id} vertex {Show(got)} lost or changed its Z, expected {Show(want)}";
            }
        }
    }

    // Ring orientation and start vertex legitimately differ between wire formats (GeoServices rings run
    // clockwise, RFC 7946 rings counter-clockwise), so vertices are compared as an ordered multiset: a
    // dropped closing vertex or an extra vertex still changes the count.
    private static List<ParityVertex> Ordered(IEnumerable<ParityVertex> vertices) => vertices
        .OrderBy(static vertex => Math.Round(vertex.X, 6))
        .ThenBy(static vertex => Math.Round(vertex.Y, 6))
        .ToList();

    private static string Show(string? value) => value is null ? "null" : $"'{value}'";

    private static string Show(ParityVertex vertex) => string.Create(CultureInfo.InvariantCulture,
        $"({vertex.X:0.######} {vertex.Y:0.######}{(vertex.Z is { } z ? $" {z:0.###}" : string.Empty)})");

    private static string Show(IEnumerable<ParityVertex> vertices) => string.Join(' ', vertices.Select(Show));

    private static string Truncate(string body) => body.Length <= MaxReportedBodyLength ? body : body[..MaxReportedBodyLength] + "…";
}
