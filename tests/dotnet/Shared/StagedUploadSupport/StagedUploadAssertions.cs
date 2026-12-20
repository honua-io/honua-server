// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using FluentAssertions;
using Honua.Core.Features.StagedUploads.Domain;

namespace Honua.Tests.Shared;

internal static class StagedUploadAssertions
{
    public static async Task ShouldFailAsync(Func<Task> action, StagedUploadFailure failure)
        => (await Xunit.Assert.ThrowsAsync<StagedUploadException>(action)).Failure.Should().Be(failure);
}
