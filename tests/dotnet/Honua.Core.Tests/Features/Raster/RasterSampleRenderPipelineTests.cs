// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Runtime.InteropServices;
using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.Rendering;
using Honua.TestKit.Attributes;

namespace Honua.Core.Tests.Features.Raster;

public sealed class RasterSampleRenderPipelineTests
{
    [UnitTest]
    public void Apply_RescaledFloat32WithNoDataTagRoundedToDecimal_ClearsNoDataPixels()
    {
        const string noDataTag = "-9999.9";
        var samples = MemoryMarshal.AsBytes<float>([-9999.9f, 0f, 50f, 100f]).ToArray();
        var metadata = new CogMetadata(
            2, 2, 1, "float32", 3857, "DEFLATE", 2, 2, [], new RasterExtent { XMin = 0, YMin = 0, XMax = 2, YMax = 2 },
            BitsPerSample: 32, NoData: noDataTag);

        var rendered = RasterSampleRenderPipeline.Apply(
            metadata, samples, new RasterRenderSpec { IsDefault = false, Rescale = [new RasterRescaleRange(0, 100)] });

        rendered!.Samples.Should().Equal(0, 1, 128, 255);
        rendered.Metadata.NoData.Should().Be("0");
    }
}
