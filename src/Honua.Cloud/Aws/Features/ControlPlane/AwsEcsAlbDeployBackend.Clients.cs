// Copyright (c) Honua Geo Inc. All rights reserved.
// Licensed under the Fair Core License, Version 1.0, ALv2 Future License. See LICENSE in the project root.

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using Amazon;
using Amazon.ECS;
using Amazon.ECS.Model;
using Amazon.ElasticLoadBalancingV2;
using Amazon.ElasticLoadBalancingV2.Model;
using Amazon.Runtime;
using Honua.Cloud.Aws.Features.ControlPlane;
using Honua.Core.Features.ControlPlane.Abstractions;
using Honua.Core.Features.ControlPlane.Domain;
using Honua.ServiceDefaults;
using AlbAction = Amazon.ElasticLoadBalancingV2.Model.Action;

namespace Honua.ControlPlane;

internal sealed class AwsSdkAlbClient : IAwsAlbClient, IDisposable
{
    // AWS SDK clients are thread-safe and meant to be reused for the process lifetime. This client
    // is a singleton, but its construction varies by region, so cache one ELBv2 client per resolved
    // region rather than building (and discarding) one per call.
    private readonly ConcurrentDictionary<string, AmazonElasticLoadBalancingV2Client> _clients =
        new(StringComparer.Ordinal);

    public async Task<AwsAlbListenerRuleState> GetListenerRuleWeightsAsync(
        string ruleArn,
        string? region,
        CancellationToken cancellationToken = default)
    {
        var client = GetClient(region);
        var response = await client.DescribeRulesAsync(
                new DescribeRulesRequest
                {
                    RuleArns = [ruleArn]
                },
                cancellationToken)
            .ConfigureAwait(false);

        var rule = response.Rules?.FirstOrDefault()
            ?? throw new AmazonElasticLoadBalancingV2Exception($"Listener rule '{ruleArn}' was not found.");
        return MapRule(rule);
    }

    public async Task<AwsAlbListenerRuleState> UpdateListenerRuleWeightsAsync(
        string ruleArn,
        IReadOnlyList<AwsAlbTargetGroupWeight> weights,
        string? region,
        CancellationToken cancellationToken = default)
    {
        var client = GetClient(region);

        // Read the existing rule first so ModifyRule can preserve the forward
        // action's TargetGroupStickinessConfig, action ordering, and any sibling
        // action types (for example authenticate-cognito chained before forward).
        // ModifyRule replaces the entire Actions array, so a blind rebuild would
        // silently drop those settings — the runbook contract is to mutate weights
        // on the existing rule, not to recreate it.
        var describeResponse = await client.DescribeRulesAsync(
                new DescribeRulesRequest { RuleArns = [ruleArn] },
                cancellationToken)
            .ConfigureAwait(false);
        var existingRule = describeResponse.Rules?.FirstOrDefault()
            ?? throw new AmazonElasticLoadBalancingV2Exception($"Listener rule '{ruleArn}' was not found.");

        var existingActions = (IReadOnlyList<AlbAction>?)existingRule.Actions ?? Array.Empty<AlbAction>();
        var updatedActions = AwsAlbActionMutator.RebuildActionsWithUpdatedWeights(existingActions, weights, ruleArn);

        var response = await client.ModifyRuleAsync(
                new ModifyRuleRequest
                {
                    RuleArn = ruleArn,
                    Actions = [.. updatedActions]
                },
                cancellationToken)
            .ConfigureAwait(false);

        var rule = response.Rules?.FirstOrDefault()
            ?? throw new AmazonElasticLoadBalancingV2Exception($"ModifyRule did not return a rule body for '{ruleArn}'.");
        return MapRule(rule);
    }

    public async Task<AwsAlbTargetHealthState> DescribeTargetHealthAsync(
        string targetGroupArn,
        string? region,
        CancellationToken cancellationToken = default)
    {
        var client = GetClient(region);
        var response = await client.DescribeTargetHealthAsync(
                new DescribeTargetHealthRequest
                {
                    TargetGroupArn = targetGroupArn
                },
                cancellationToken)
            .ConfigureAwait(false);

        var targets = new List<AwsAlbTargetHealth>();
        if (response.TargetHealthDescriptions != null)
        {
            foreach (var description in response.TargetHealthDescriptions)
            {
                targets.Add(new AwsAlbTargetHealth
                {
                    TargetId = description.Target?.Id,
                    Port = description.Target?.Port,
                    State = description.TargetHealth?.State?.Value
                });
            }
        }

        return new AwsAlbTargetHealthState { Targets = targets };
    }

    private AmazonElasticLoadBalancingV2Client GetClient(string? region)
    {
        var key = string.IsNullOrWhiteSpace(region) ? string.Empty : region;
        return _clients.GetOrAdd(key, static k => string.IsNullOrEmpty(k)
            ? new AmazonElasticLoadBalancingV2Client()
            : new AmazonElasticLoadBalancingV2Client(RegionEndpoint.GetBySystemName(k)));
    }

    public void Dispose()
    {
        foreach (var client in _clients.Values)
        {
            client.Dispose();
        }

        _clients.Clear();
    }

    private static AwsAlbListenerRuleState MapRule(Rule rule)
    {
        var weights = new List<AwsAlbTargetGroupWeight>();
        var forward = rule.Actions?.FirstOrDefault(action => action.Type == ActionTypeEnum.Forward);
        var tuples = forward?.ForwardConfig?.TargetGroups;
        if (tuples != null)
        {
            foreach (var tuple in tuples)
            {
                if (string.IsNullOrWhiteSpace(tuple.TargetGroupArn))
                {
                    continue;
                }

                weights.Add(new AwsAlbTargetGroupWeight
                {
                    TargetGroupArn = tuple.TargetGroupArn,
                    Weight = tuple.Weight ?? 0
                });
            }
        }

        return new AwsAlbListenerRuleState
        {
            ListenerRuleArn = rule.RuleArn ?? string.Empty,
            TargetGroupWeights = weights
        };
    }
}

internal static class AwsAlbActionMutator
{
    public static List<AlbAction> RebuildActionsWithUpdatedWeights(
        IReadOnlyList<AlbAction> existingActions,
        IReadOnlyList<AwsAlbTargetGroupWeight> newWeights,
        string ruleArn)
    {
        var existingForward = existingActions.FirstOrDefault(action => action.Type == ActionTypeEnum.Forward)
            ?? throw new AmazonElasticLoadBalancingV2Exception(
                $"Listener rule '{ruleArn}' has no forward action; weighted traffic shifting requires an existing forward action.");

        var updatedForward = new AlbAction
        {
            Type = ActionTypeEnum.Forward,
            Order = existingForward.Order,
            ForwardConfig = new ForwardActionConfig
            {
                TargetGroups = newWeights
                    .Select(weight => new TargetGroupTuple
                    {
                        TargetGroupArn = weight.TargetGroupArn,
                        Weight = weight.Weight
                    })
                    .ToList(),
                TargetGroupStickinessConfig = existingForward.ForwardConfig?.TargetGroupStickinessConfig
            }
        };

        var result = new List<AlbAction>(existingActions.Count);
        var replaced = false;
        foreach (var action in existingActions)
        {
            if (!replaced && action.Type == ActionTypeEnum.Forward)
            {
                result.Add(updatedForward);
                replaced = true;
            }
            else
            {
                result.Add(action);
            }
        }

        return result;
    }
}

internal sealed partial class AwsSdkEcsClient : IAwsEcsClient, IDisposable
{
    // AWS SDK clients are thread-safe and meant to be reused for the process lifetime. This client
    // is a singleton, but its construction varies by region, so cache one AmazonECSClient per
    // resolved region rather than building (and discarding) one per call.
    private readonly ConcurrentDictionary<string, AmazonECSClient> _clients =
        new(StringComparer.Ordinal);

    public async Task<AwsEcsServiceState> DescribeServiceAsync(
        string cluster,
        string serviceName,
        string? region,
        CancellationToken cancellationToken = default)
    {
        var client = GetClient(region);
        var response = await client.DescribeServicesAsync(
                new DescribeServicesRequest
                {
                    Cluster = cluster,
                    Services = [serviceName]
                },
                cancellationToken)
            .ConfigureAwait(false);

        var service = response.Services?.FirstOrDefault()
            ?? throw new AmazonECSException($"ECS service '{serviceName}' was not found in cluster '{cluster}'.");

        var deployments = new List<AwsEcsDeploymentState>();
        if (service.Deployments != null)
        {
            foreach (var deployment in service.Deployments)
            {
                deployments.Add(new AwsEcsDeploymentState
                {
                    DeploymentId = deployment.Id,
                    CreatedAt = deployment.CreatedAt,
                    Status = deployment.Status,
                    TaskDefinitionArn = deployment.TaskDefinition,
                    RolloutState = deployment.RolloutState?.Value,
                    RolloutStateReason = deployment.RolloutStateReason,
                    RunningCount = deployment.RunningCount ?? 0,
                    DesiredCount = deployment.DesiredCount ?? 0,
                    PendingCount = deployment.PendingCount ?? 0
                });
            }
        }

        return new AwsEcsServiceState
        {
            ServiceName = service.ServiceName ?? serviceName,
            TaskDefinitionArn = service.TaskDefinition,
            RunningCount = service.RunningCount ?? 0,
            DesiredCount = service.DesiredCount ?? 0,
            PendingCount = service.PendingCount ?? 0,
            Status = service.Status,
            Deployments = deployments
        };
    }

    public async System.Threading.Tasks.Task UpdateServiceTaskDefinitionAsync(
        string cluster,
        string serviceName,
        string taskDefinitionArn,
        string? region,
        CancellationToken cancellationToken = default)
    {
        var client = GetClient(region);
        await client.UpdateServiceAsync(
                new UpdateServiceRequest
                {
                    Cluster = cluster,
                    Service = serviceName,
                    TaskDefinition = taskDefinitionArn
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    private AmazonECSClient GetClient(string? region)
    {
        var key = string.IsNullOrWhiteSpace(region) ? string.Empty : region;
        return _clients.GetOrAdd(key, static k => string.IsNullOrEmpty(k)
            ? new AmazonECSClient()
            : new AmazonECSClient(RegionEndpoint.GetBySystemName(k)));
    }

    public void Dispose()
    {
        foreach (var client in _clients.Values)
        {
            client.Dispose();
        }

        _clients.Clear();
    }
}

internal sealed record AwsEcsAlbDeployClients(
    IAwsAlbClient Alb,
    IAwsEcsClient Ecs,
    IRollbackDataPlaneProbe? DataPlaneProbe = null);
