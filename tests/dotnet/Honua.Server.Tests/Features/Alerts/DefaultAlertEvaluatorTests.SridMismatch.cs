// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Immutable;
using FluentAssertions;
using Honua.Alerts;
using Honua.Core.Features.Alerts.Domain;
using Honua.Core.Features.FeatureStore.Domain;
using Honua.TestKit.Attributes;
using Microsoft.Extensions.Logging;
using NetTopologySuite.Geometries;
using NetTopologySuite.IO;
using NSubstitute;

namespace Honua.Server.Tests.Features.Alerts;

public sealed partial class DefaultAlertEvaluatorTests
{
    [UnitTest]
    public async Task EvaluateAsync_LogsWarningOnGeofenceSridMismatch_AndPreservesPreviousState()
    {
        var logger = CreateEnabledEvaluatorLogger();
        var evaluator = new DefaultAlertEvaluator(logger);
        var zone = CreateZone();
        var projectedPoint = new Point(500_000, 2_350_000) { SRID = 26904 };
        var ewkbWriter = new WKBWriter { Strict = false, HandleSRID = true };
        var feature = Feature.Create(7, ewkbWriter.Write(projectedPoint), ImmutableDictionary<string, object?>.Empty);
        var rule = CreateRule(AlertTriggerType.Enter);
        var change = new AlertChange
        {
            Generation = 2,
            LayerId = rule.LayerId,
            ObjectId = 7,
            Operation = AlertChangeOperation.Update,
            ChangedAt = DateTimeOffset.UtcNow,
        };
        var previous = new AlertStateSnapshot
        {
            RuleId = rule.RuleId,
            LayerId = rule.LayerId,
            ObjectId = 7,
            Inside = true,
            LastGeneration = 1,
        };

        var result = await evaluator.EvaluateAsync(change, feature, rule, zone, previous, change.ChangedAt);

        result.UpdatedState!.Inside.Should().BeTrue();
        result.Events.Should().BeEmpty();
        var warning = GetWarningCalls(logger).Should().ContainSingle().Subject;
        ((EventId)warning.GetArguments()[1]!).Id.Should().Be(9446);
        warning.GetArguments()[2]!.ToString().Should().Contain("26904").And.Contain("4326");
    }

    [UnitTest]
    public async Task EvaluateAsync_MatchingGeofenceSrid_DoesNotLogMismatchWarning()
    {
        var logger = CreateEnabledEvaluatorLogger();
        var evaluator = new DefaultAlertEvaluator(logger);
        var zone = CreateZone();
        var feature = CreateFeature(8);
        var rule = CreateRule(AlertTriggerType.Enter);
        var change = new AlertChange
        {
            Generation = 1,
            LayerId = rule.LayerId,
            ObjectId = 8,
            Operation = AlertChangeOperation.Insert,
            ChangedAt = DateTimeOffset.UtcNow,
        };

        var result = await evaluator.EvaluateAsync(change, feature, rule, zone, null, change.ChangedAt);

        result.UpdatedState!.Inside.Should().BeTrue();
        result.Events.Should().ContainSingle();
        GetWarningCalls(logger).Should().BeEmpty();
    }

    private static ILogger<DefaultAlertEvaluator> CreateEnabledEvaluatorLogger()
    {
        var logger = Substitute.For<ILogger<DefaultAlertEvaluator>>();
        logger.IsEnabled(LogLevel.Warning).Returns(true);
        return logger;
    }

    private static List<NSubstitute.Core.ICall> GetWarningCalls(ILogger<DefaultAlertEvaluator> logger)
        => logger.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(ILogger.Log)
                && Equals(call.GetArguments()[0], LogLevel.Warning))
            .ToList();
}
