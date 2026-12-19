// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text.Json;
using FluentAssertions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.TestKit.Attributes;
using Honua.TestKit.Constants;

namespace Honua.Core.Tests.Features.Metadata.Domain.V2;

[Protocol(ProtocolNames.TestQuality)]
[Operation(Operations.Validation)]
public sealed class MetadataReleaseOmittedCollectionsTests
{
    private const string PackageWithOmittedEntriesJson = """
        {
          "packageId": "11111111-1111-1111-1111-111111111111",
          "metadata": {
            "id": "pkg.1",
            "name": "pkg-1"
          },
          "sourceEnvironment": "dev",
          "sourceRevision": 1,
          "sourceEtag": "etag-1",
          "entries": null,
          "createdBy": "tester",
          "createdAt": "2026-05-24T12:00:00Z",
          "updatedAt": "2026-05-24T12:00:00Z"
        }
        """;

    private const string PackageWithOmittedDependentsJson = """
        {
          "packageId": "11111111-1111-1111-1111-111111111111",
          "metadata": {
            "id": "pkg.1",
            "name": "pkg-1"
          },
          "sourceEnvironment": "dev",
          "sourceRevision": 1,
          "sourceEtag": "etag-1",
          "entries": [
            {
              "semanticId": "res.parcels",
              "artifactKind": 0,
              "desiredMetadataRevision": 1,
              "dependentSemanticIds": null
            }
          ],
          "createdBy": "tester",
          "createdAt": "2026-05-24T12:00:00Z",
          "updatedAt": "2026-05-24T12:00:00Z"
        }
        """;

    private const string PackageWithOmittedFieldsJson = """
        {
          "packageId": "11111111-1111-1111-1111-111111111111",
          "metadata": {
            "id": "pkg.1",
            "name": "pkg-1"
          },
          "sourceEnvironment": "dev",
          "sourceRevision": 1,
          "sourceEtag": "etag-1",
          "createdBy": "tester",
          "createdAt": "2026-05-24T12:00:00Z",
          "updatedAt": "2026-05-24T12:00:00Z"
        }
        """;

    private const string PackageWithOmittedDependentsPropJson = """
        {
          "packageId": "11111111-1111-1111-1111-111111111111",
          "metadata": {
            "id": "pkg.1",
            "name": "pkg-1"
          },
          "sourceEnvironment": "dev",
          "sourceRevision": 1,
          "sourceEtag": "etag-1",
          "entries": [
            {
              "semanticId": "res.parcels",
              "artifactKind": 0,
              "desiredMetadataRevision": 1
            }
          ],
          "createdBy": "tester",
          "createdAt": "2026-05-24T12:00:00Z",
          "updatedAt": "2026-05-24T12:00:00Z"
        }
        """;

    private static readonly DateTimeOffset GeneratedAt = new(2026, 5, 24, 12, 0, 0, TimeSpan.Zero);

    [UnitTheory]
    [InlineData(PackageWithOmittedFieldsJson)]
    [InlineData(PackageWithOmittedEntriesJson)]
    [InlineData(PackageWithOmittedDependentsPropJson)]
    [InlineData(PackageWithOmittedDependentsJson)]
    public void Analyze_DeserializedPackageWithOmittedOrNullCollections_DoesNotThrow(string json)
    {
        var package = JsonSerializer.Deserialize(json, MetadataReleaseJsonContext.Default.MetadataReleasePackage)!;
        var source = new MetadataV2GraphSnapshot(new MetadataV2Graph { Environment = "dev", Revision = 1, GeneratedAt = GeneratedAt }, "etag-dev", GeneratedAt);
        var target = new MetadataV2GraphSnapshot(new MetadataV2Graph { Environment = "staging", Revision = 1, GeneratedAt = GeneratedAt }, "etag-staging", GeneratedAt);

        var act = () => MetadataCompatibilityAnalyzer.Analyze(
            package,
            source,
            target,
            Array.Empty<MetadataDataScriptEntry>(),
            GeneratedAt);

        act.Should().NotThrow();
    }
}
