// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.Migration.Abstractions;
using Honua.Core.Features.Migration.Domain;

namespace Honua.Db.Postgres.Tests.Features.Import;

public sealed partial class GeoServerImportServiceApplyPlanTests
{
    [Theory]
    [InlineData(MigrationFeatureCopyStatus.Copied, 1, "Correct the source table and import again")]
    [InlineData(MigrationFeatureCopyStatus.AlreadyApplied, 0, "Correct the copy and import again")]
    public async Task ImportConfigurationAsync_CopyCannotBePublished_DiscardsOnlyAFreshCopyAndSaysWhatToCorrect(
        MigrationFeatureCopyStatus status, int discardedCopies, string advice)
    {
        var fixture = LoadFixture("CatalogApplySlice");
        var publisher = new RecordingLayerPublishingService { PublishRefusal = "Primary key is required." };
        var catalogWriter = new RecordingMigrationCatalogWriter { FeatureCopyStatus = status };

        var result = await CreateService(new FixtureHttpHandler(fixture.Responses), publisher, catalogWriter)
            .ImportConfigurationAsync(OpsApplyRequest(fixture));

        LayerOutcomes(result).Should().Equal(("layer:ops:roads", "manual-review", null));
        result.ApplyExecution!.StepResults.Single(static step => step.SourceId == "layer:ops:roads")
            .Message.Should().Contain("Primary key is required.").And.Contain(advice);
        catalogWriter.DiscardedCopies.Should().BeEquivalentTo(catalogWriter.FeatureCopyRequests.Take(discardedCopies));
    }
}
