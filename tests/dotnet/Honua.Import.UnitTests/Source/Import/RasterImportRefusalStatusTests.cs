// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Domain;
using Honua.Import.RasterImport;
using Microsoft.AspNetCore.Http;

namespace Honua.Server.Tests.Import;

public sealed class RasterImportRefusalStatusTests
{
    [Trait("Tier", "Fast")]
    [Theory]
    [InlineData(RasterImportFailureKind.InvalidRequest, StatusCodes.Status422UnprocessableEntity)]
    [InlineData(RasterImportFailureKind.LayerNotFound, StatusCodes.Status404NotFound)]
    [InlineData(RasterImportFailureKind.UnsupportedContent, StatusCodes.Status415UnsupportedMediaType)]
    [InlineData(RasterImportFailureKind.TooLarge, StatusCodes.Status413PayloadTooLarge)]
    [InlineData(RasterImportFailureKind.LayerBusy, StatusCodes.Status409Conflict)]
    public void StatusCodeFor_EachRefusal_NamesItsStatus(RasterImportFailureKind kind, int expected)
        => RasterImportEndpoints.StatusCodeFor(kind).Should().Be(expected);
}
