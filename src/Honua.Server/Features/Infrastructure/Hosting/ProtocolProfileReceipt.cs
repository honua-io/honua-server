// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;

namespace Honua.Infrastructure.Hosting;

internal static class ProtocolProfileReceipt
{
    public static void Check(string expectedProfile, string receiptJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(expectedProfile);
        ArgumentException.ThrowIfNullOrWhiteSpace(receiptJson);

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(receiptJson);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("honua-protocol-profile.json is not valid JSON.", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            ValidateEnvelope(root, expectedProfile);
            ValidateModules(root, expectedProfile);
        }
    }

    private static void ValidateEnvelope(JsonElement root, string expectedProfile)
    {
        if (!root.TryGetProperty("format", out var formatNode)
            || formatNode.GetString() != ProtocolProfile.Format)
        {
            throw new InvalidOperationException(
                $"honua-protocol-profile.json format is not {ProtocolProfile.Format}.");
        }

        var profile = root.TryGetProperty("profile", out var profileNode) ? profileNode.GetString() : null;
        if (!string.Equals(profile, expectedProfile, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"honua-protocol-profile.json profile is '{profile}' but '{expectedProfile}' was required. " +
                "Do not reuse a publish output or intermediate cache from a different protocol profile.");
        }
    }

    private static void ValidateModules(JsonElement root, string expectedProfile)
    {
        if (!root.TryGetProperty("modules", out var modulesNode) || modulesNode.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("honua-protocol-profile.json is missing modules.");
        }

        var modules = modulesNode.EnumerateArray().Select(static item => item.GetString() ?? string.Empty).ToArray();
        var expected = ExpectedModules(expectedProfile);
        if (!modules.SequenceEqual(expected, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"honua-protocol-profile.json modules [{string.Join(",", modules)}] do not match profile '{expectedProfile}' " +
                $"[{string.Join(",", expected)}].");
        }
    }

    public static string[] ExpectedModules(string profile) => profile switch
    {
        "gsr" => ["geoservices"],
        "ogc-api" => ["ogc-api"],
        "ogc-api-classic" => ["ogc-api", "ogc-classic"],
        "all" => ["geoservices", "ogc-api", "ogc-classic", "odata", "stac", "sensorthings", "scene", "grpc", "mcp"],
        _ => throw new InvalidOperationException(
            $"Unsupported protocol profile '{profile}'. Supported profiles: gsr, ogc-api, ogc-api-classic, all."),
    };
}
