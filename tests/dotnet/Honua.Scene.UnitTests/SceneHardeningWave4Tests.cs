// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Text;
using FluentAssertions;
using Honua.Core.Features.Scene.Catalog;
using Honua.Core.Features.Scene.Domain;
using Honua.Core.Features.Scene.Generation;
using Honua.Scene.Assets;
using Honua.Scene.Grpc;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Configuration;

namespace Honua.Scene.UnitTests;

public sealed class SceneHardeningWave4Tests
{
    [UnitTheory]
    [InlineData("127.0.0.1.")]
    [InlineData(" 127.0.0.1 ")]
    [InlineData("169.254.169.254.")]
    [InlineData("10.0.0.1.")]
    [InlineData("2130706433")]
    public void ScenePublicHostValidator_RejectsTrailingDotAndPaddedPrivateHosts(string host)
    {
        ScenePublicHostValidator.IsPublicHost(host).Should().BeFalse();
    }

    [UnitTest]
    public void SceneGrpcTargetResolver_HasExplicitPublicBaseUrl_ValidatesConfig()
    {
        var empty = new ConfigurationBuilder().Build();
        var configured = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Public:BaseUrl"] = "https://maps.example.test",
            })
            .Build();

        SceneGrpcTargetResolver.HasExplicitPublicBaseUrl(empty).Should().BeFalse();
        SceneGrpcTargetResolver.HasExplicitPublicBaseUrl(configured).Should().BeTrue();
    }

    [UnitTest]
    public void ToResolveSceneResponse_OmitsAccessSessionWhenDisallowed()
    {
        var entry = SceneCatalog.ToEntry(new SceneDatasetRecord
        {
            Id = "protected-campus",
            Name = "Protected Campus",
            AssetRoot = "/data/campus",
            ServingFormat = SceneServingFormat.ThreeDTiles,
            ContentKind = SceneContentKind.Mesh,
            IsPublic = false,
            RequiresAuth = true,
            CreatedBy = "tester",
        });

        var response = SceneGrpcResolutionMapper.ToResolveSceneResponse(new SceneResolveProjectionInput
        {
            Entry = entry,
            Resolution = SceneCatalog.ResolveEndpoints(entry, "https://maps.example.test"),
            SafeHttpBaseUrl = "https://maps.example.test",
            GrpcTargets = [],
            EditionEntitled = true,
            HttpSceneServingPermitted = true,
            ThreeDTilesDeliveryPermitted = true,
            AllowAccessSessionAffordance = false,
        });

        response.Endpoints.Should().ContainSingle();
        response.Endpoints[0].Http.AccessSession.Should().BeNull();
    }

    [UnitTheory]
    [InlineData(".honua-hydration::$DATA")]
    [InlineData(".honua-hydration.")]
    [InlineData(".honua-hydration ")]
    [InlineData(".honua-manifest.json::$DATA")]
    [InlineData("tiles/file.glb:stream")]
    public void SceneAssetResolver_RejectsControlFileAliasesAndAlternateStreams(string path)
    {
        SceneAssetResolver.IsSafeRelativePath(path).Should().BeFalse();
    }

    [UnitTest]
    public void TileStyleSpecWriter_BlocksInjectionAndEscapesLiterals()
    {
        var symbology = new Symbology3D
        {
            Rules =
            [
                new Symbology3DRule
                {
                    Attribute = "height} || true || ${x",
                    Comparison = Symbology3DComparison.Equals,
                    Value = "a",
                    Visible = true,
                },
                new Symbology3DRule
                {
                    Attribute = "name",
                    Comparison = Symbology3DComparison.Equals,
                    Value = "line1\nline2\r\u2028${secret}",
                    Visible = false,
                },
            ],
        };

        var spec = TileStyleSpecWriter.Build(symbology);
        spec.Style.Show!.Conditions[0][0].Should().Be("false");
        spec.Style.Show!.Conditions[1][0].Should().Contain("\\n").And.Contain("\\r").And.Contain("\\u2028").And.Contain("\\${secret}");
    }

    [UnitTest]
    public void ObjToGlbConverter_RespectsCancellationToken()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => ObjToGlbConverter.Convert(Encoding.UTF8.GetBytes("v 0 0 0\n"), cancellationToken: cts.Token);
        act.Should().Throw<OperationCanceledException>();
    }
}
