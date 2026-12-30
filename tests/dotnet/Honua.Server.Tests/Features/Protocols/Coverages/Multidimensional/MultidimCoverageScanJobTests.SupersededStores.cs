// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Raster.Abstractions;
using Honua.Core.Features.Raster.Domain;
using Honua.Core.Features.Raster.ZarrParser;
using Honua.Server.Features.Protocols.Coverages.Multidimensional;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Honua.Server.Tests.Features.Protocols.Coverages.Multidimensional;

public sealed partial class MultidimCoverageScanJobTests
{
    private const string CurrentRoot = "maui/sst.nc.honua-reg-7.zarr";

    [UnitTest]
    public async Task RegisterDerivedZarrAsync_DerivedRootMoved_UnregistersOnlyThisCoveragesFormerStore()
    {
        var registration = RegistrationWithMetadata();
        var current = ExistingDerivedZarr(registration) with { Id = 120, RootPath = CurrentRoot };
        var former = ExistingDerivedZarr(registration) with { Description = "Derived from multidimensional coverage 7." };
        var otherCoverage = former with { Id = 100, Description = "Derived from multidimensional coverage 70." };
        var userRegistered = former with { Id = 101, Description = null };
        var store = Substitute.For<IZarrStore>();
        store.ListByLayerAsync(registration.LayerId, Arg.Any<CancellationToken>())
            .Returns(new[] { current, former, otherCoverage, userRegistered });

        var result = await MultidimCoverageScanJob.RegisterDerivedZarrAsync(
            new DerivedZarrRegistrationContext
            {
                ZarrStore = store,
                ZarrMetadataReader = new ZarrMetadataExtractor(),
                RangeReaders = [BuildConsolidatedZarrReader(registration.Provider, CurrentRoot)],
                Registration = registration,
                ZarrRootPath = CurrentRoot,
                SourceMetadata = registration.Metadata,
                Logger = NullLogger.Instance,
            },
            CancellationToken.None);

        result.Problem.Should().BeNull();
        result.Reference!.ZarrStoreId.Should().Be(current.Id);
        await store.Received(1).UnregisterAsync(former.Id, Arg.Any<CancellationToken>());
        await store.Received(1).UnregisterAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }

    [UnitTest]
    public async Task RegisterDerivedZarrAsync_NewStoreCannotBeScanned_KeepsTheFormerStoreRegistered()
    {
        var registration = RegistrationWithMetadata();
        var current = ExistingDerivedZarr(registration) with { Id = 120, RootPath = CurrentRoot };
        var former = ExistingDerivedZarr(registration) with { Description = "Derived from multidimensional coverage 7." };
        var store = Substitute.For<IZarrStore>();
        store.ListByLayerAsync(registration.LayerId, Arg.Any<CancellationToken>()).Returns(new[] { current, former });

        var result = await MultidimCoverageScanJob.RegisterDerivedZarrAsync(
            new DerivedZarrRegistrationContext
            {
                ZarrStore = store,
                ZarrMetadataReader = new ZarrMetadataExtractor(),
                RangeReaders = [BuildUnsupportedCodecZarrReader(registration.Provider)],
                Registration = registration,
                ZarrRootPath = CurrentRoot,
                SourceMetadata = registration.Metadata,
                Logger = NullLogger.Instance,
            },
            CancellationToken.None);

        result.Problem.Should().NotBeNull();
        await store.DidNotReceive().UnregisterAsync(Arg.Any<long>(), Arg.Any<CancellationToken>());
    }
}
