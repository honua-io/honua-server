// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Protocols.Scene;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Protocols.Scene;

[Protocol(TestProtocols.Scene)]
public sealed class SceneOpenUsdManifestWriterTests
{
    [UnitTest]
    public void Write_SameInput_ProducesStableContentAndEtag()
    {
        var first = OpenUsdSceneManifestWriter.Write(BuildInput());
        var second = OpenUsdSceneManifestWriter.Write(BuildInput());

        first.Content.Should().Be(second.Content);
        first.ETag.Should().Be(second.ETag);
        first.Content.Should().Contain("\"honua:sourceFormat\" = \"OGC 3D Tiles\"");
        first.Content.Should().Contain("\"honua:nativeUsdGeometry\" = \"false\"");
        first.Content.Should().Contain("\"honua:projectId\" = \"project-1\"");
        first.Content.Should().Contain("Observation_obs_001");
        first.Content.Should().NotContain("evidenceUris");
    }

    [UnitTest]
    public void Write_EscapesUsdStringMetadata()
    {
        var input = BuildInput() with
        {
            SceneName = "Quoted \"Scene\"",
            SceneDescription = "Line one\nLine two"
        };

        var manifest = OpenUsdSceneManifestWriter.Write(input);

        manifest.Content.Should().Contain("\"honua:name\" = \"Quoted \\\"Scene\\\"\"");
        manifest.Content.Should().Contain("\"honua:description\" = \"Line one\\nLine two\"");
    }

    [UnitTest]
    public void Write_DictionaryKeys_AreQuotedSoNamespacedKeysParse()
    {
        var content = OpenUsdSceneManifestWriter.Write(BuildInput()).Content;

        content.Should().Contain("string \"honua:exportSchemaVersion\" = \"1.0\"");
        content.Should().MatchRegex(@"double ""honua:\w+"" = ");
        content.Should().MatchRegex(@"int ""honua:\w+"" = ");
        content.Should().MatchRegex(@"string\[\] ""honua:\w+"" = \[");
        content.Should().NotMatchRegex(@"(string|string\[\]|double|int) honua:");
    }

    [UnitTest]
    public void Write_ObservationIdsThatSanitizeAlike_GetDistinctPrimNames()
    {
        var input = BuildInput() with
        {
            Observations = new OpenUsdObservationsManifestInput
            {
                SchemaVersion = "1.0",
                Observations =
                [
                    new OpenUsdObservation { Id = "A-1", Kind = "progress" },
                    new OpenUsdObservation { Id = "A_1", Kind = "progress" },
                ]
            }
        };

        var content = OpenUsdSceneManifestWriter.Write(input).Content;

        content.Should().Contain("def Scope \"Observation_A_1\" (");
        content.Should().Contain("def Scope \"Observation_A_1_2\" (");
    }

    private static OpenUsdSceneManifestInput BuildInput()
        => new(
            SceneId: "scene-1",
            SceneName: "Scene One",
            SceneDescription: "Test scene",
            IsProtected: false,
            Crs: "EPSG:4979",
            Extent: new OpenUsdSceneExtent(-1, 1, 2, 3, 0, 10, "test"),
            Tileset: new OpenUsdTilesetManifestInput
            {
                Asset = new OpenUsdTilesetAsset
                {
                    Version = "1.1",
                    TilesetVersion = "tileset-1",
                    Generator = "test"
                },
                Extras = new OpenUsdTilesetExtras
                {
                    LayerKind = "structure",
                    LayerId = "scene-1",
                    ProjectMeta = new OpenUsdProjectMeta
                    {
                        Id = "project-1",
                        Name = "Project One",
                        WorkPackages =
                        [
                            new OpenUsdWorkPackage { Id = "wp-1", Name = "Foundation" }
                        ]
                    }
                }
            },
            Observations: new OpenUsdObservationsManifestInput
            {
                SchemaVersion = "1.0",
                SidecarUri = "observations.json",
                SidecarUrl = "https://example.test/scenes/scene-1/observations.json",
                Observations =
                [
                    new OpenUsdObservation
                    {
                        Id = "obs-001",
                        Kind = "progress",
                        Status = "open",
                        Severity = "info",
                        Longitude = -1,
                        Latitude = 1,
                        EvidenceCount = 2
                    }
                ]
            },
            ManifestUrl: "https://example.test/scenes/scene-1/exports/openusd/stage.usda",
            TilesetUrl: "https://example.test/scenes/scene-1/tileset.json",
            ObservationsUrl: "https://example.test/scenes/scene-1/observations.json",
            AccessEnvelopeUrl: null);

    [UnitTest]
    public void Write_ControlCharacters_EmitValidUsdaHexEscapesWithoutUnicodeEscapes()
    {
        var input = BuildInput() with
        {
            SceneDescription = "a\0b\vc\u001bd\u007fe\u0085f"
        };

        var manifest = OpenUsdSceneManifestWriter.Write(input);

        manifest.Content.Should().NotContain("\\u00");
        manifest.Content.Should().Contain("\\x00");
        manifest.Content.Should().Contain("\\v");
        manifest.Content.Should().Contain("\\x1b");
        manifest.Content.Should().Contain("\\x7f");
        manifest.Content.Should().Contain("\\xc2\\x85");
    }

    [UnitTest]
    public void BuildSiblingUrl_QueryWithSlashAndBareFilename_ResolvesCorrectly()
    {
        OpenUsdSceneManifestReader.BuildSiblingUrl(
            "https://host/s1/tileset.json?next=/foo",
            "observations.json")
            .Should().Be("https://host/s1/observations.json");

        OpenUsdSceneManifestReader.BuildSiblingUrl(
            "tileset.json",
            "observations.json")
            .Should().Be("observations.json");
    }
}
