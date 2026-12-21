// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using Amazon.CloudWatch;
using Amazon.CloudWatch.Model;
using FluentAssertions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.ControlPlane;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Honua.TestKit.Attributes;

namespace Honua.Server.Tests.Features.Infrastructure.ControlPlane;

public sealed class CloudWatchDeployTelemetryProviderEvaluatorTests
{
    private const string ErrorRateExpression = "errors / requests";
    private const string LatencyExpression = "p95_latency";
    private const string SampleExpression = "request_count";
    private const string ErrorCountExpression = "target_5xx_count";

    [Fact]
    public async Task EvaluateAsync_HealthyCloudWatchMetrics_ReturnsPromoteSignal()
    {
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 50,
            [ErrorRateExpression] = 0.01,
            [LatencyExpression] = 120
        });

        var decision = await Evaluate(client);

        decision.Should().NotBeNull();
        decision!.WaitForMoreTelemetry.Should().BeFalse();
        decision.RollbackRecommended.Should().BeFalse();
        client.RequestedExpressions.Should().Contain([SampleExpression, ErrorRateExpression, LatencyExpression]);
    }

    [Fact]
    public async Task EvaluateAsync_BreachingErrorRate_ReturnsRollbackSignal()
    {
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 50,
            [ErrorRateExpression] = 0.4,
            [LatencyExpression] = 120
        });

        var decision = await Evaluate(client);

        decision.Should().NotBeNull();
        decision!.RollbackRecommended.Should().BeTrue();
        decision.WaitForMoreTelemetry.Should().BeFalse();
        decision.Message.Should().Contain("error rate");
    }

    [Fact]
    public async Task EvaluateAsync_BreachingLatency_ReturnsRollbackSignal()
    {
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 50,
            [ErrorRateExpression] = 0.01,
            [LatencyExpression] = 9000
        });

        var decision = await Evaluate(client);

        decision.Should().NotBeNull();
        decision!.RollbackRecommended.Should().BeTrue();
        decision.Message.Should().Contain("latency");
    }

    [Fact]
    public async Task EvaluateAsync_BelowMinimumSampleCount_WaitsForMoreTelemetry()
    {
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 3,
            [ErrorRateExpression] = 0.4,
            [LatencyExpression] = 9000
        });

        var decision = await Evaluate(client);

        decision.Should().NotBeNull();
        decision!.WaitForMoreTelemetry.Should().BeTrue();
        decision.RollbackRecommended.Should().BeFalse();
        // Error-rate / latency must not be read until the minimum sample gate clears.
        client.RequestedExpressions.Should().ContainSingle().Which.Should().Be(SampleExpression);
    }

    [Fact]
    public async Task EvaluateAsync_WithoutExplicitQueries_FailsClosedToWait()
    {
        // CloudWatch has no preset query dialect (presets emit PromQL); a connection that relies on
        // a preset must fall back to a wait rather than shipping PromQL to CloudWatch.
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal));

        var evaluator = CreateDispatcher(client);
        var decision = await evaluator.EvaluateAsync(CreateOperation(new Dictionary<string, string>
        {
            ["telemetry.connection"] = "prod-cw",
            ["telemetry.policy"] = "aws-lambda-canary",
            ["telemetry.prometheus.canary_job"] = "honua-canary"
        }));

        decision.Should().NotBeNull();
        decision!.WaitForMoreTelemetry.Should().BeTrue();
        client.RequestedExpressions.Should().BeEmpty();
    }

    [Fact]
    public async Task EvaluateAsync_ResolvesRegion_FromConnectionRegion()
    {
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 50,
            [ErrorRateExpression] = 0.01,
            [LatencyExpression] = 120
        });

        await Evaluate(client, region: "eu-west-1");

        client.LastRegion.Should().Be("eu-west-1");
    }

    [Fact]
    public async Task EvaluateAsync_InfersRegion_FromRegionalBaseUrl()
    {
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 50,
            [ErrorRateExpression] = 0.01,
            [LatencyExpression] = 120
        });

        await Evaluate(client, baseUrl: "https://monitoring.us-east-2.amazonaws.com");

        client.LastRegion.Should().Be("us-east-2");
    }

    [Fact]
    public async Task EvaluateAsync_CustomBaseUrl_ForwardsServiceUrlOverride()
    {
        // A non-standard CloudWatch BaseUrl (for example a LocalStack Community endpoint) must be
        // forwarded to the SDK as a ServiceURL so the telemetry gate can run against an emulator.
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 50,
            [ErrorRateExpression] = 0.01,
            [LatencyExpression] = 120
        });

        await Evaluate(client, region: "us-east-1", baseUrl: "http://localhost:4566");

        client.LastServiceUrl.Should().Be("http://localhost:4566");
    }

    [Fact]
    public async Task EvaluateAsync_StandardRegionalBaseUrl_DoesNotForwardServiceUrl()
    {
        // A standard regional monitoring endpoint is used only for region inference and must NOT
        // be forwarded as a ServiceURL override, so production connections keep default endpoints.
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 50,
            [ErrorRateExpression] = 0.01,
            [LatencyExpression] = 120
        });

        await Evaluate(client, baseUrl: "https://monitoring.us-east-2.amazonaws.com");

        client.LastServiceUrl.Should().BeNull();
    }

    // The ServiceUrl override repurposes connection.BaseUrl (which on trunk drove only region
    // inference). Only the canonical commercial regional endpoint — monitoring.{region}.amazonaws.com
    // — is treated as "standard" (region inference only, no ServiceURL override). Every other host
    // shape routes via an explicit ServiceURL so non-standard CloudWatch edges keep working. The
    // three tests below pin that intentional behaviour for China, FIPS, and VPC PrivateLink hosts.

    [Theory]
    // China partition: the ...amazonaws.com.cn suffix is NOT the commercial endpoint, so it must
    // be forwarded as an explicit ServiceURL (and region is not inferred from the host).
    [InlineData("https://monitoring.cn-north-1.amazonaws.com.cn")]
    // FIPS endpoint: the "monitoring-fips" host label is not the bare "monitoring" label, so it is
    // not treated as the standard endpoint and routes via explicit ServiceURL.
    [InlineData("https://monitoring-fips.us-east-1.amazonaws.com")]
    // VPC PrivateLink (interface endpoint) DNS name: a vpce-* host targeting the CloudWatch service
    // is non-standard and must be forwarded verbatim as the ServiceURL.
    [InlineData("https://vpce-0a1b2c3d-abcde.monitoring.us-east-1.vpce.amazonaws.com")]
    public async Task EvaluateAsync_NonStandardCloudWatchHost_ForwardsExplicitServiceUrl(string baseUrl)
    {
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 50,
            [ErrorRateExpression] = 0.01,
            [LatencyExpression] = 120
        });

        // Region must be supplied explicitly because a non-standard host is NOT region-inferable;
        // the SigV4 signing region therefore comes from the connection's Region, not the URL.
        await Evaluate(client, region: "us-east-1", baseUrl: baseUrl);

        client.LastServiceUrl.Should().Be(
            baseUrl,
            "non-standard CloudWatch hosts (China/FIPS/VPC) must route via an explicit ServiceURL override");
    }

    [Theory]
    [InlineData("https://monitoring.cn-north-1.amazonaws.com.cn")]
    [InlineData("https://monitoring-fips.us-east-1.amazonaws.com")]
    [InlineData("https://vpce-0a1b2c3d-abcde.monitoring.us-east-1.vpce.amazonaws.com")]
    public async Task EvaluateAsync_NonStandardCloudWatchHost_DoesNotInferRegionFromHost(string baseUrl)
    {
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 50,
            [ErrorRateExpression] = 0.01,
            [LatencyExpression] = 120
        });

        // No explicit Region and a non-standard host: region inference only fires for the canonical
        // monitoring.{region}.amazonaws.com shape, so these hosts yield a null region (SDK default
        // chain) rather than mis-parsing a label as the region.
        await Evaluate(client, region: null, baseUrl: baseUrl);

        client.LastRegion.Should().BeNull(
            "only the canonical commercial monitoring.{region}.amazonaws.com host is region-inferable");
    }

    [Fact]
    public void CreateClient_WithServiceUrl_AppliesEndpointOverride()
    {
        using var client = AwsSdkCloudWatchMetricClient.CreateClient("us-east-1", "http://localhost:4566");

        // The AWS SDK treats ServiceURL and RegionEndpoint as mutually exclusive: setting an
        // explicit ServiceURL clears RegionEndpoint (mirrors AwsS3FileStorage). The override must
        // win so the client targets the emulator endpoint.
        client.Config.ServiceURL.Should().Be("http://localhost:4566/");
        client.Config.RegionEndpoint.Should().BeNull();

        // Without a pinned signing region the SDK resolves one from the ambient chain, ending in
        // EC2 instance metadata, which hangs every request inside a container.
        client.Config.AuthenticationRegion.Should().Be("us-east-1");
    }

    [Fact]
    public void CreateClient_WithoutServiceUrl_UsesDefaultRegionalEndpoint()
    {
        using var client = AwsSdkCloudWatchMetricClient.CreateClient("us-east-1", serviceUrl: null);

        client.Config.RegionEndpoint!.SystemName.Should().Be("us-east-1");
        string.IsNullOrEmpty(client.Config.ServiceURL).Should().BeTrue();
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(-1.0)]
    public async Task EvaluateAsync_InvalidLatencyReading_IsTreatedAsAbsentNotHealthy(double invalidReading)
    {
        // Metric math over an undefined ratio can return NaN/±Inf; the gate treats it as absent.
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 50,
            [ErrorRateExpression] = 0.01,
            [LatencyExpression] = invalidReading
        });

        var decision = await Evaluate(client);

        decision.Should().NotBeNull();
        decision!.WaitForMoreTelemetry.Should().BeTrue("an invalid reading must never satisfy the latency threshold");
        decision.RollbackRecommended.Should().BeFalse();
        decision.Message.Should().Contain("latency");
    }

    [Fact]
    public void SelectSignalValue_MultipleSeries_IsAmbiguousAndRejected()
    {
        // A SEARCH or GROUP BY expression returns one result per series for the single query.
        var response = new GetMetricDataResponse
        {
            MetricDataResults =
            [
                new MetricDataResult { Id = "honua_deploy_signal", Label = "blue", Values = [0.01] },
                new MetricDataResult { Id = "honua_deploy_signal", Label = "green", Values = [0.9] }
            ]
        };

        var act = () => AwsSdkCloudWatchMetricClient.SelectSignalValue(response);

        act.Should().Throw<InvalidOperationException>().WithMessage("*2 series*");
    }

    [Fact]
    public void SelectSignalValue_SingleSeries_ReturnsNewestDatapoint()
    {
        var response = new GetMetricDataResponse
        {
            MetricDataResults = [new MetricDataResult { Id = "honua_deploy_signal", Values = [0.0125, 0.9] }]
        };

        AwsSdkCloudWatchMetricClient.SelectSignalValue(response).Should().Be(0.0125);
    }

    [Fact]
    public void SelectSignalValue_NoResultsNoDatapointsOrNonFinite_IsAbsent()
    {
        AwsSdkCloudWatchMetricClient.SelectSignalValue(new GetMetricDataResponse()).Should().BeNull();
        AwsSdkCloudWatchMetricClient.SelectSignalValue(new GetMetricDataResponse { MetricDataResults = [] }).Should().BeNull();
        AwsSdkCloudWatchMetricClient.SelectSignalValue(new GetMetricDataResponse
        {
            MetricDataResults = [new MetricDataResult { Id = "honua_deploy_signal", Values = [] }]
        }).Should().BeNull();
        AwsSdkCloudWatchMetricClient.SelectSignalValue(new GetMetricDataResponse
        {
            MetricDataResults = [new MetricDataResult { Id = "honua_deploy_signal", Values = [double.NaN] }]
        }).Should().BeNull();
    }

    [Fact]
    public async Task EvaluateAsync_AmbiguousMultiSeriesErrorRate_HoldsInsteadOfPassing()
    {
        // The healthy series comes first, so a first-result reader would pass the gate on it.
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 50,
            [LatencyExpression] = 120
        })
        {
            ResponseOverrides =
            {
                [ErrorRateExpression] = new GetMetricDataResponse
                {
                    MetricDataResults =
                    [
                        new MetricDataResult { Id = "honua_deploy_signal", Label = "stable", Values = [0.0] },
                        new MetricDataResult { Id = "honua_deploy_signal", Label = "candidate", Values = [0.6] }
                    ]
                }
            }
        };

        var decision = await Evaluate(client);

        decision.Should().NotBeNull();
        decision!.WaitForMoreTelemetry.Should().BeTrue("an ambiguous multi-series reading never satisfies the error-rate requirement");
        decision.RollbackRecommended.Should().BeFalse();
        decision.Message.Should().Contain("telemetry query backend is unavailable");
    }

    [UnitTest]
    public void SelectSignalReading_CompletedWithoutSeriesOrDatapoints_IsAbsentSeries()
    {
        // A SEARCH over HTTPCode_Target_5XX_Count that matches no metric returns no result, and a
        // matched metric with no datapoint in the window returns a Complete result with no values.
        AwsSdkCloudWatchMetricClient.SelectSignalReading(new GetMetricDataResponse { MetricDataResults = [] })
            .Should().Be(CloudWatchSignalReading.Absent);
        AwsSdkCloudWatchMetricClient.SelectSignalReading(new GetMetricDataResponse
        {
            MetricDataResults = [new MetricDataResult { Id = "honua_deploy_signal", StatusCode = StatusCode.Complete, Values = [] }]
        }).Should().Be(CloudWatchSignalReading.Absent);
    }

    [UnitTest]
    public void SelectSignalReading_PartialFailedPagedOrNonFinite_IsNotAbsentSeries()
    {
        AwsSdkCloudWatchMetricClient.SelectSignalReading(new GetMetricDataResponse
        {
            MetricDataResults = [new MetricDataResult { Id = "honua_deploy_signal", StatusCode = StatusCode.PartialData, Values = [] }]
        }).Should().Be(CloudWatchSignalReading.Unavailable, "a partial result is not proof that no error was published");
        AwsSdkCloudWatchMetricClient.SelectSignalReading(new GetMetricDataResponse
        {
            MetricDataResults = [new MetricDataResult { Id = "honua_deploy_signal", StatusCode = StatusCode.InternalError, Values = [] }]
        }).Should().Be(CloudWatchSignalReading.Unavailable);
        AwsSdkCloudWatchMetricClient.SelectSignalReading(new GetMetricDataResponse
        {
            NextToken = "more",
            MetricDataResults = [new MetricDataResult { Id = "honua_deploy_signal", StatusCode = StatusCode.Complete, Values = [] }]
        }).Should().Be(CloudWatchSignalReading.Unavailable, "a paged answer is not the whole answer");
        AwsSdkCloudWatchMetricClient.SelectSignalReading(new GetMetricDataResponse
        {
            MetricDataResults = [new MetricDataResult { Id = "honua_deploy_signal", Values = [double.NaN] }]
        }).Should().Be(CloudWatchSignalReading.Unavailable);
        AwsSdkCloudWatchMetricClient.SelectSignalReading(new GetMetricDataResponse
        {
            MetricDataResults = [new MetricDataResult { Id = "honua_deploy_signal", StatusCode = StatusCode.PartialData, Values = [0.0] }]
        }).Should().Be(CloudWatchSignalReading.Unavailable, "a partial result with values is not a complete telemetry reading");
        AwsSdkCloudWatchMetricClient.SelectSignalReading(new GetMetricDataResponse
        {
            MetricDataResults = [new MetricDataResult { Id = "honua_deploy_signal", StatusCode = StatusCode.InternalError, Values = [0.0] }]
        }).Should().Be(CloudWatchSignalReading.Unavailable);
    }

    [UnitTest]
    public async Task EvaluateAsync_ErrorCountSeriesAbsentWithSampleFloorMet_PromotesWithZeroErrors()
    {
        // A healthy ALB target group publishes no HTTPCode_Target_5XX_Count datapoint.
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 120,
            [LatencyExpression] = 120
        })
        {
            ResponseOverrides = { [ErrorCountExpression] = new GetMetricDataResponse { MetricDataResults = [] } }
        };

        var decision = await EvaluateErrorCount(client);

        decision.Should().NotBeNull();
        decision!.WaitForMoreTelemetry.Should().BeFalse("a floor-meeting window without a 5XX series has zero errors");
        decision.RollbackRecommended.Should().BeFalse();
        decision.Message.Should().Contain("error-count series absent").And.Contain("read as 0 errors",
            "the decision evidence records the substitution");
        client.RequestedExpressions.Should().Contain(ErrorCountExpression);
    }

    [UnitTest]
    public async Task EvaluateAsync_ErrorCountSeriesAbsentWithSampleCountMissing_HoldsAndNeverReadsTheNumerator()
    {
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [LatencyExpression] = 120
        })
        {
            ResponseOverrides =
            {
                [SampleExpression] = new GetMetricDataResponse { MetricDataResults = [] },
                [ErrorCountExpression] = new GetMetricDataResponse { MetricDataResults = [] }
            }
        };

        var decision = await EvaluateErrorCount(client);

        decision.Should().NotBeNull();
        decision!.WaitForMoreTelemetry.Should().BeTrue("an empty sample-count series is no evidence of traffic");
        decision.RollbackRecommended.Should().BeFalse();
        decision.Message.Should().Contain("no sample-count signal");
        client.RequestedExpressions.Should().NotContain(ErrorCountExpression);
    }

    [UnitTest]
    public async Task EvaluateAsync_ErrorCountSeriesAbsentWithSampleCountBelowFloor_Holds()
    {
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 3,
            [LatencyExpression] = 120
        })
        {
            ResponseOverrides = { [ErrorCountExpression] = new GetMetricDataResponse { MetricDataResults = [] } }
        };

        var decision = await EvaluateErrorCount(client);

        decision.Should().NotBeNull();
        decision!.WaitForMoreTelemetry.Should().BeTrue();
        decision.Message.Should().Contain("below the required minimum");
    }

    [UnitTest]
    public async Task EvaluateAsync_ErrorCountSampleCountMultiSeries_HoldsInsteadOfPassing()
    {
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [LatencyExpression] = 120
        })
        {
            ResponseOverrides =
            {
                [SampleExpression] = new GetMetricDataResponse
                {
                    MetricDataResults =
                    [
                        new MetricDataResult { Id = "honua_deploy_signal", Label = "stable", Values = [500] },
                        new MetricDataResult { Id = "honua_deploy_signal", Label = "candidate", Values = [40] }
                    ]
                },
                [ErrorCountExpression] = new GetMetricDataResponse { MetricDataResults = [] }
            }
        };

        var decision = await EvaluateErrorCount(client);

        decision.Should().NotBeNull();
        decision!.WaitForMoreTelemetry.Should().BeTrue("an ambiguous denominator never licenses reading the numerator as zero");
        decision.RollbackRecommended.Should().BeFalse();
    }

    [UnitTest]
    public async Task EvaluateAsync_ErrorCountPartialRead_HoldsInsteadOfReadingZero()
    {
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 120,
            [LatencyExpression] = 120
        })
        {
            ResponseOverrides =
            {
                [ErrorCountExpression] = new GetMetricDataResponse
                {
                    MetricDataResults = [new MetricDataResult { Id = "honua_deploy_signal", StatusCode = StatusCode.PartialData, Values = [] }]
                }
            }
        };

        var decision = await EvaluateErrorCount(client);

        decision.Should().NotBeNull();
        decision!.WaitForMoreTelemetry.Should().BeTrue();
        decision.Message.Should().Contain("no error-count signal");
    }

    [UnitTheory]
    [InlineData(1, false)]
    [InlineData(30, true)]
    public async Task EvaluateAsync_ErrorCountPresent_DividesBySampleCountOfTheSameWindow(double errors, bool rollback)
    {
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 100,
            [ErrorCountExpression] = errors,
            [LatencyExpression] = 120
        });

        var decision = await EvaluateErrorCount(client);

        decision.Should().NotBeNull();
        decision!.WaitForMoreTelemetry.Should().BeFalse();
        decision.RollbackRecommended.Should().Be(rollback, "the threshold is 0.05 and the rate is errors / 100");
        decision.Message.Should().Contain($"{errors} errors over 100 samples");
        client.LastPeriodSeconds.Should().Be(300);
    }

    [UnitTest]
    public async Task EvaluateAsync_ErrorRateSeriesAbsent_StillHolds()
    {
        // The substitution is bounded to an error-count numerator: an empty ratio cannot tell no
        // errors from no traffic, so telemetry.error_rate.query still holds.
        var client = new FakeCloudWatchMetricClient(new Dictionary<string, double?>(StringComparer.Ordinal)
        {
            [SampleExpression] = 120,
            [LatencyExpression] = 120
        })
        {
            ResponseOverrides = { [ErrorRateExpression] = new GetMetricDataResponse { MetricDataResults = [] } }
        };

        var decision = await Evaluate(client);

        decision.Should().NotBeNull();
        decision!.WaitForMoreTelemetry.Should().BeTrue();
        decision.Message.Should().Contain("no error-rate signal");
    }

    private static async Task<DeployTelemetryDecision?> EvaluateErrorCount(FakeCloudWatchMetricClient client)
    {
        var evaluator = CreateDispatcher(client);
        return await evaluator.EvaluateAsync(CreateOperation(new Dictionary<string, string>
        {
            ["telemetry.connection"] = "prod-cw",
            ["telemetry.error_count.query"] = ErrorCountExpression,
            ["telemetry.error_rate.threshold"] = "0.05",
            ["telemetry.latency_p95.query"] = LatencyExpression,
            ["telemetry.latency_p95.threshold_ms"] = "2000",
            ["telemetry.sample_count.query"] = SampleExpression,
            ["telemetry.sample_count.minimum"] = "10"
        }));
    }

    private static async Task<DeployTelemetryDecision?> Evaluate(
        FakeCloudWatchMetricClient client,
        string? region = null,
        string baseUrl = "https://monitoring.us-east-1.amazonaws.com")
    {
        var evaluator = CreateDispatcher(client, region, baseUrl);
        return await evaluator.EvaluateAsync(CreateOperation(new Dictionary<string, string>
        {
            ["telemetry.connection"] = "prod-cw",
            ["telemetry.error_rate.query"] = ErrorRateExpression,
            ["telemetry.error_rate.threshold"] = "0.05",
            ["telemetry.latency_p95.query"] = LatencyExpression,
            ["telemetry.latency_p95.threshold_ms"] = "2000",
            ["telemetry.sample_count.query"] = SampleExpression,
            ["telemetry.sample_count.minimum"] = "10"
        }));
    }

    private static DeployTelemetrySignalEvaluator CreateDispatcher(
        FakeCloudWatchMetricClient client,
        string? region = null,
        string baseUrl = "https://monitoring.us-east-1.amazonaws.com")
    {
        var cloudWatchProvider = new CloudWatchDeployTelemetryProviderEvaluator(client);
        var options = new ControlPlaneOptions
        {
            TelemetryConnections =
            [
                new DeployTelemetryConnectionOptions
                {
                    ConnectionId = "prod-cw",
                    Provider = "cloudwatch",
                    BaseUrl = baseUrl,
                    Region = region,
                    TimeoutSeconds = 2
                }
            ]
        };

        return new DeployTelemetrySignalEvaluator(
            new TestControlPlaneOptionsMonitor(options),
            [cloudWatchProvider],
            NullLogger<DeployTelemetrySignalEvaluator>.Instance);
    }

    private static WorkflowOperationRecord CreateOperation(IReadOnlyDictionary<string, string> parameters)
    {
        var now = DateTimeOffset.UtcNow.AddMinutes(-5);
        return new WorkflowOperationRecord
        {
            OperationId = $"deploy-{Guid.NewGuid():N}",
            Kind = WorkflowOperationKind.Deploy,
            Status = WorkflowOperationStatus.Reconciling,
            CreatedAt = now,
            UpdatedAt = now,
            CurrentPhase = "Reconciling rollout",
            Audit = new OperationAuditInfo(),
            Concurrency = new OperationConcurrencyPolicy
            {
                PartitionKey = "production:prod-api",
                RequiresExclusiveLease = true
            },
            Deploy = new DeployOperationSpec
            {
                TargetId = "prod-api",
                TargetKind = DeployTargetKind.AwsEcs,
                Backend = "honua-aws-ecs-alb",
                Environment = "production",
                TargetName = "honua-server",
                ArtifactReference = "ghcr.io/honua/server",
                RuntimeProfile = "dotnet-api",
                CurrentRevision = "sha256:old",
                DesiredRevision = "sha256:new",
                Parameters = new Dictionary<string, string>(parameters, StringComparer.Ordinal)
            }
        };
    }

    private sealed class TestControlPlaneOptionsMonitor(ControlPlaneOptions currentValue) : IOptionsMonitor<ControlPlaneOptions>
    {
        public ControlPlaneOptions CurrentValue => currentValue;

        public ControlPlaneOptions Get(string? name) => currentValue;

        public IDisposable? OnChange(Action<ControlPlaneOptions, string?> listener) => null;
    }

    private sealed class FakeCloudWatchMetricClient(IReadOnlyDictionary<string, double?> values) : ICloudWatchMetricClient
    {
        public ConcurrentQueue<string> RequestedExpressions { get; } = new();

        public string? LastRegion { get; private set; }

        public string? LastServiceUrl { get; private set; }

        public int LastPeriodSeconds { get; private set; }

        public Dictionary<string, GetMetricDataResponse> ResponseOverrides { get; } = new(StringComparer.Ordinal);

        public Task<CloudWatchSignalReading> GetExpressionReadingAsync(
            string? region,
            string expression,
            DateTime startUtc,
            DateTime endUtc,
            int periodSeconds,
            string? serviceUrl = null,
            CancellationToken cancellationToken = default)
        {
            LastRegion = region;
            LastServiceUrl = serviceUrl;
            LastPeriodSeconds = periodSeconds;
            RequestedExpressions.Enqueue(expression);
            if (ResponseOverrides.TryGetValue(expression, out var response))
            {
                return Task.FromResult(AwsSdkCloudWatchMetricClient.SelectSignalReading(response));
            }

            return Task.FromResult(values.TryGetValue(expression, out var value)
                ? new CloudWatchSignalReading(value, SeriesAbsent: false)
                : CloudWatchSignalReading.Unavailable);
        }
    }
}
