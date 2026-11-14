// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using Amazon.ECS.Model;
using KeyValuePair = Amazon.ECS.Model.KeyValuePair;
using Honua.ControlPlane;
using Honua.TestKit.Attributes;

namespace Honua.Aws.UnitTests;

public sealed class EcsTaskDefinitionImageTests
{
    private const string OriginalImage = "registry.example/honua@sha256:" +
        "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string PromotedImage = "registry.example/honua@sha256:" +
        "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [UnitTheory]
    [InlineData("existing")]
    [InlineData("missing")]
    public void CloneWithImage_Promotion_UpdatesOnlySelectedContainerImageIdentity(string identitySetting)
    {
        var environment = new List<KeyValuePair> { new() { Name = "OtherSetting", Value = "preserved" } };
        if (identitySetting == "existing")
        {
            environment.Add(new KeyValuePair { Name = "Deployment__ImageUri", Value = OriginalImage });
        }
        var source = new TaskDefinition
        {
            Family = "honua",
            ContainerDefinitions =
            [
                new() { Name = "honua", Image = OriginalImage, Environment = environment },
                new() { Name = "sidecar", Image = "sidecar:stable", Environment = environment },
            ],
        };

        var clone = EcsTaskDefinitionImage.CloneWithImage(source, "honua", PromotedImage);

        var selected = Assert.Single(clone.ContainerDefinitions, container => container.Name == "honua");
        Assert.Equal(PromotedImage, selected.Image);
        Assert.Equal(PromotedImage, Assert.Single(selected.Environment, item => item.Name == "Deployment__ImageUri").Value);
        Assert.Equal("preserved", Assert.Single(selected.Environment, item => item.Name == "OtherSetting").Value);
        Assert.Same(environment, Assert.Single(clone.ContainerDefinitions, container => container.Name == "sidecar").Environment);
        Assert.Equal(OriginalImage, source.ContainerDefinitions[0].Image);
        Assert.DoesNotContain(environment, item => item.Value == PromotedImage);
    }
}
