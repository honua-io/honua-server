// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Honua.Core.Features.Geoprocessing.Domain;
using Honua.Core.Features.Mcp.Provenance;
using Honua.Core.Features.Metadata.AgentNotes;
using Honua.Geoprocessing.LocalRunner;

namespace Honua.Ai.Protocols.Mcp.Provenance;

internal static class McpArtifactProvenance
{
    public static List<McpGeoprocessingArtifactDigest> DescribeArtifacts(IEnumerable<ArtifactRef> artifacts)
        => artifacts
            .Where(static artifact => !string.IsNullOrWhiteSpace(artifact.ArtifactId))
            .Select(DescribeArtifact)
            .ToList();

    private static McpGeoprocessingArtifactDigest DescribeArtifact(ArtifactRef artifact)
    {
        var inlineContent = artifact.Uri is null ? null : ArtifactPreview.DecodeDataUri(artifact.Uri)?.Bytes;
        return new McpGeoprocessingArtifactDigest
        {
            ArtifactId = AgentNoteUntrustedTextSanitizer.SanitizeSingleLine(artifact.ArtifactId, 200),
            Sha256 = inlineContent is null ? null : McpCanonicalDigest.ComputeBytes(inlineContent),
            Bytes = inlineContent?.LongLength,
            ReferenceSha256 = artifact.Uri is null ? null : McpCanonicalDigest.ComputeText(artifact.Uri),
        };
    }
}
