// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Core.Configuration;
using Honua.Core.Features.Edit;
using Honua.Core.Features.FeatureStore.Abstractions;
using Honua.Core.Features.Geometry.Abstractions;
using Honua.Core.Features.Infrastructure.Abstractions;
using Honua.Core.Features.Metadata.Abstractions;
using Honua.Core.Features.Metadata.Domain.V2;
using Honua.Core.Features.Validation;
using Honua.Infrastructure.Caching;
using Honua.Infrastructure.Events;
using Honua.Infrastructure.Validation;
using Honua.Protocols.OData;
using Honua.Protocols.OData.Models;
using Honua.Protocols.OData.Services;
using Honua.TestKit.Attributes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Honua.Protocols.OData.UnitTests.Services;

[global::Xunit.Trait("Tier", "Fast")]
public sealed class ODataBatchHandlerCancellationTests
{
    [Fact]
    public async Task ProcessBatchAsync_CancelledDuringNonAtomicSubRequest_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        var context = new DefaultHttpContext
        {
            RequestServices = new CancellingServiceProvider(cts)
        };
        var handler = CreateHandler();
        var request = new ODataBatchRequest
        {
            Requests =
            [
                new ODataBatchRequestItem { Id = "r1", Method = "GET", Url = "Layers" }
            ]
        };

        var act = () => handler.ProcessBatchAsync(context, request, "https://example.test", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ProcessBatchAsync_CancelledDuringAtomicGroupResolution_PropagatesOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        var context = new DefaultHttpContext
        {
            RequestServices = new CancellingServiceProvider(cts)
        };
        var handler = CreateHandler();
        var request = new ODataBatchRequest
        {
            Requests =
            [
                new ODataBatchRequestItem
                {
                    Id = "r1",
                    AtomicityGroup = "g1",
                    Method = "POST",
                    Url = "Layers(1)/Features",
                    Body = new Dictionary<string, object?> { ["name"] = "test" }
                }
            ]
        };

        var act = () => handler.ProcessBatchAsync(context, request, "https://example.test", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private static ODataBatchHandler CreateHandler()
    {
        var deps = new ODataBatchDependencies(
            Substitute.For<IFeatureReader>(),
            Substitute.For<IFeatureWriter>(),
            Substitute.For<IGeometryService>(),
            new FeatureMutationValidator(Substitute.For<IGeometryValidator>()),
            Substitute.For<ICrsRegistry>(),
            new EditLimits(),
            new ODataValidationService(
                new CommonQueryValidator(Options.Create(new LimitsOptions())),
                Options.Create(new ODataOptions())),
            new ETagService(),
            new ODataEditParameterAdapter(NullLogger<ODataEditParameterAdapter>.Instance),
            new EditProcessor(NullLogger<EditProcessor>.Instance),
            new FeatureMutationEventService(Substitute.For<IFeatureChangeEventPublisher>()));
        return new ODataBatchHandler(deps, new ETagService(), NullLogger<ODataBatchHandler>.Instance);
    }

    private sealed class CancellingServiceProvider(CancellationTokenSource cts) : IServiceProvider
    {
        public object? GetService(Type serviceType)
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }
    }
}
