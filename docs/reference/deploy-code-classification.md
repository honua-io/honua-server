---
type: reference
title: "Deploy and control-plane code classification"
description: "Read-only classification of kept deploy, control-plane, rollback, canary, and watchdog code, scripts, and workflows on trunk by actual runtime target."
---
# Deploy and control-plane code classification

> **Proposal only — nothing deleted.** This document re-classifies every kept deploy,
> control-plane, rollback, canary, and watchdog file, script, and related workflow on
> `trunk` (`5f265cb0d1c`) by its **actual runtime target** to inform `#11646`, `#11650`,
> and `#7881`. Deploy rollback code stays.

## Key correction

`src/Honua.Cloud/Aws/Features/ControlPlane/AwsEcsAlbDeployBackend.cs` (and its seven
partial files) **does not serve the CloudFormation Launch Stack install**.

- The **CloudFormation Launch Stack installer** (`deploy.yaml`) owns stack creation,
  stack updates, ALB/CloudWatch alarms, and deployment circuit-breaker rollbacks for
  customer ECS Fargate installs.
- **`AwsEcsAlbDeployBackend`** (`BackendName = "honua-aws-ecs-alb"`,
  `TargetKind = DeployTargetKind.AwsEcs`) is a **separate in-server `IDeployBackend`**
  registered in `src/Honua.Server/Startup/BatchAndDeployBackendsRegistration.cs`. It
  directly calls AWS ECS/ELBv2 APIs for weighted target-group cutover, task-definition
  deploys, alarm admission, and real-AWS certification mechanics.

Earlier classifications treated all ECS deploy code as serving the Launch Stack
install. The tables below sort all 188 inventoried files plus the 16 related workflows
using these five target labels:

| Target label | Meaning |
| --- | --- |
| `CloudFormation Launch Stack` | Executed by or specifically supporting the certified AWS Launch Stack ECS Fargate install (runtime observability, watchdog kill switch, RDS cell restore). |
| `Separate ECS deploy backend` | The server's in-process `honua-aws-ecs-alb` / `honua-gitops-aws-ecs` deploy backends, their ECS/ELBv2 helpers, and their certification harness. Does **not** drive CloudFormation stack updates. |
| `Other cloud/orchestrator target` | AWS Lambda, Kubernetes / Argo Rollouts, Azure, Docker Compose, Terraform post-apply validation, or GP-buffer canary rehearsal. |
| `Shared` | Substrate-neutral control-plane state, durable job orchestration, operation gateway, rollback/health/telemetry evaluation, release workflows, and DI composition used across targets (including Launch Stack). |
| `Dead/Unreferenced` | No production, CI workflow, or script callers on `trunk` (at most a standalone unit test). |

## Summary counts (188 files + 16 workflows)

| Area | Files | Primary target(s) |
| --- | ---: | --- |
| `src/Honua.Cloud/Aws/Features/ControlPlane/` | 23 | Separate ECS deploy backend (14), CloudFormation Launch Stack (1), Other: AWS Batch (3), Other: Lambda (3), Shared (2) |
| `src/Honua.Cloud/Aws/Features/Monitoring/` | 2 | CloudFormation Launch Stack |
| `src/Honua.Cloud/Aws/Features/Observability/` | 2 | CloudFormation Launch Stack |
| `src/Honua.Cloud/Azure/Features/ControlPlane/` | 3 | Other: Azure |
| `src/Honua.Server/Features/ControlPlane/` | 128 | Shared (103), Other: Compose (13), Other: K8s/Argo (9), Other: Azure (1), Other: Lambda (1), Mixed: Separate ECS/K8s GitOps (1) |
| `src/Honua.Server/Startup/` (control-plane registration) | 3 | Shared |
| `src/Honua.Server/Features/Infrastructure/Monitoring/` (deploy/watchdog/rollback) | 5 | Shared (3), CloudFormation Launch Stack (2) |
| `src/Honua.Server/Features/Operations/` (rollback) | 2 | Shared |
| `src/Honua.Server/Features/Temporal/` (rollback) | 1 | Shared |
| `scripts/cloud/` | 11 | Other: Lambda (6), Other: Terraform post-apply (3), Separate ECS deploy backend (1), Other: K8s / Dead-in-CI (1) |
| `scripts/ci/test-manual-rollback-readiness.py` | 1 | Other: Compose |
| `scripts/qualification/*canary*` + `docker/gp-reliability/canary-rehearsal.yml` | 7 | Other: GP candidate canary |
| `.github/workflows/` (related deploy/canary/watchdog/release) | 16 | Shared (9), Separate ECS deploy backend (1), Other (6) |

---

## 1. AWS Cloud Control Plane, Watchdog, and Observability (`src/Honua.Cloud/Aws/`)

### Separate ECS deploy backend (`honua-aws-ecs-alb`)

All files below are **not** used by CloudFormation Launch Stack updates. They remain
registered in `src/Honua.Server/Startup/BatchAndDeployBackendsRegistration.cs` (under
`#if !HONUA_EXCLUDE_AWS`) and serve the separate in-server ECS/ALB deploy backend.

| File | Callers (`src/`) | Tests | Recommendation |
| --- | --- | --- | --- |
| `src/Honua.Cloud/Aws/Features/ControlPlane/AwsEcsAlbDeployBackend.cs` | `BatchAndDeployBackendsRegistration.cs`, `AwsSdkEcsClient.ReleaseImage.cs`, `DeploymentSettledCdnConsumer.cs` | `Honua.Architecture.Tests/DeployBackendRollbackTruthfulnessTests.cs`, `Honua.CloudIntegration.Tests/AwsEcsAlbRealCertificationTests.cs`, `AwsEcsAlbRollbackFailureRealCertificationTests.cs`, `AwsEcsAlbCertificationSupport.cs`, `Honua.Server.Tests/Features/Infrastructure/ControlPlane/AwsEcsAlbDeployBackendTests*.cs`, `AwsEcsAlbDeployBackendLiveTests.cs`, `AwsAlbActionMutatorTests.cs`, `OpsControlPlaneHardeningTests.cs`, `ReleaseImageConvergenceTests*.cs`, `DeploymentSettledCdnConsumerTests*.cs`, `AuditFixPlatform_JobsCloudTests.cs` | **Keep for review** (rollback code stays; candidate for `#7881` scoping decision) |
| `AwsEcsAlbDeployBackend.Alarms.cs` | Partial of `AwsEcsAlbDeployBackend` | Same `AwsEcsAlbDeployBackend` suite | Keep with parent |
| `AwsEcsAlbDeployBackend.FailedRollout.cs` | Partial of `AwsEcsAlbDeployBackend` | Same `AwsEcsAlbDeployBackend` suite | Keep with parent (rollback path) |
| `AwsEcsAlbDeployBackend.Image.cs` | Partial of `AwsEcsAlbDeployBackend` | Same `AwsEcsAlbDeployBackend` suite | Keep with parent |
| `AwsEcsAlbDeployBackend.Resume.cs` | Partial of `AwsEcsAlbDeployBackend` | Same `AwsEcsAlbDeployBackend` suite | Keep with parent |
| `AwsEcsAlbDeployBackend.RevisionScope.cs` | Partial of `AwsEcsAlbDeployBackend` | Same `AwsEcsAlbDeployBackend` suite | Keep with parent |
| `AwsEcsAlbDeployBackend.StableService.cs` | Partial of `AwsEcsAlbDeployBackend` | Same `AwsEcsAlbDeployBackend` suite | Keep with parent |
| `AwsEcsAlbDeployBackend.TargetReplacement.cs` | Partial of `AwsEcsAlbDeployBackend` | Same `AwsEcsAlbDeployBackend` suite | Keep with parent |
| `src/Honua.Cloud/Aws/Features/ControlPlane/AwsDeploymentAlarmAdmission.cs` | `BatchAndDeployBackendsRegistration.cs`, `AwsEcsAlbDeployBackend.cs`, `AwsSdkDeploymentAlarmClient.cs` | `AwsDeploymentAlarmAdmissionTests.cs`, `AwsEcsAlbDeployBackendTests.AlarmAdmission.cs`, `AwsEcsAlbDeployBackendTests.TaskDefinitionDeploys.cs`, `ReleaseImageConvergenceTests.AlarmHeldCandidate.cs` | Keep with `AwsEcsAlbDeployBackend` |
| `src/Honua.Cloud/Aws/Features/ControlPlane/AwsSdkDeploymentAlarmClient.cs` | `BatchAndDeployBackendsRegistration.cs` | Covered indirectly via `IAwsDeploymentAlarmClient` mocks (no dedicated unit test file) | Keep with `AwsEcsAlbDeployBackend` |
| `src/Honua.Cloud/Aws/Features/ControlPlane/AwsSdkEcsClient.ReleaseImage.cs` | `BatchAndDeployBackendsRegistration.cs`, `AwsEcsAlbDeployBackend.cs` | `AwsEcsAlbRealCertificationTests.cs`, `AwsEcsAlbRollbackFailureRealCertificationTests.cs`, `AwsEcsAlbDeployBackendLiveTests.cs`, `ReleaseImageConvergenceTests.cs` | Keep with `AwsEcsAlbDeployBackend` |
| `src/Honua.Cloud/Aws/Features/ControlPlane/EcsTaskDefinitionImage.cs` | `AwsEcsAlbDeployBackend.Image.cs` | `ReleaseImageConvergenceTests.cs` | Keep with `AwsEcsAlbDeployBackend` |
| `src/Honua.Cloud/Aws/Features/ControlPlane/EcsTaskDefinitionRevision.cs` | `AwsEcsAlbDeployBackend.Resume.cs`, `.RevisionScope.cs`, `.StableService.cs` | `AwsEcsAlbDeployBackendTests.RevisionScope.cs` | Keep with `AwsEcsAlbDeployBackend` |
| `src/Honua.Cloud/Aws/Features/ControlPlane/EcsServingTask.cs` | `EcsTaskDeploymentProbe.cs`, `QualificationEcsDeployment.cs`, `DeploymentSettledCdnConsumer.Events.cs` | `EcsTaskDeploymentProbeTests.cs`, `DeploymentSettledCdnConsumerTests.cs` | **Keep** (the server's own ECS task and service) |
| `src/Honua.Cloud/Aws/Features/ControlPlane/EcsTaskDeploymentProbe.cs` | `BatchAndDeployBackendsRegistration.cs`, `GdalWorkerServiceCollectionExtensions.cs` | `EcsTaskDeploymentProbeTests.cs` | **Keep** (tells a replaced task to stop claiming jobs) |
| `src/Honua.Cloud/Aws/Features/ControlPlane/QualificationEcsDeployment.cs` | `src/Honua.Server/Features/HealthCheck/QualificationFaultMiddleware.cs` | No dedicated unit test (reads `ECS_CONTAINER_METADATA_URI_V4` for qualification wedge marker) | **Keep** (qualification harness helper on ECS) |

### CloudFormation Launch Stack (AWS runtime support)

| File | Callers (`src/`) | Tests | Recommendation |
| --- | --- | --- | --- |
| `src/Honua.Cloud/Aws/Features/Monitoring/AwsOpsWatchdogKillSwitch.cs` | `AwsOpsWatchdogServiceCollectionExtensions.cs` | `Honua.Aws.UnitTests/AwsOpsWatchdogKillSwitchTests.cs` | **Keep** (SSM watchdog kill switch) |
| `src/Honua.Cloud/Aws/Features/Monitoring/AwsOpsWatchdogServiceCollectionExtensions.cs` | `src/Honua.Server/Program.cs:661` | Covered via `AddAwsOpsWatchdogKillSwitch` tests in `AwsOpsWatchdogKillSwitchTests.cs` | **Keep** |
| `src/Honua.Cloud/Aws/Features/Observability/AwsOpsHeartbeatPublisher.cs` | `src/Honua.Server/Features/Infrastructure/Monitoring/OpsHeartbeatRegistration.cs:31` | `Honua.Server.Tests/Features/Infrastructure/Monitoring/OpsHeartbeatPublisherTests.cs` | **Keep** (CloudWatch `PutMetricData` heartbeat) |
| `src/Honua.Cloud/Aws/Features/Observability/AwsOpsEventQueue.cs` | `src/Honua.Server/Features/Infrastructure/Monitoring/ObservabilityServiceCollectionExtensions.cs:141` (`AddAwsOpsEventQueue`) | No direct unit test file | **Keep** (SQS ops-event queue consumer) |
| `src/Honua.Cloud/Aws/Features/ControlPlane/AwsCellRestoreClients.cs` | `src/Honua.Server/Features/ControlPlane/Restore/RestoreAwsAdapters.cs` | `Honua.Server.Tests/Features/ControlPlane/AwsRestoreNetworkingTests.cs` | **Keep** (RDS cell-restore client) |

### Other cloud/orchestrator target (optional AWS Batch remote execution)

The certified Launch Stack ECS/Fargate install runs background imports in-process
(`runner: in-process`) and managed GP jobs on the local baseline. The files below serve
the `honua-aws-batch` remote execution backend — used by the `aws-serverless` substrate
and when an operator explicitly opts into remote AWS Batch GP/import workloads — rather
than being required by the default Launch Stack install.

| File | Callers (`src/`) | Tests | Recommendation |
| --- | --- | --- | --- |
| `src/Honua.Cloud/Aws/Features/ControlPlane/AwsBatchComputeBackend.cs` | `BatchAndDeployBackendsRegistration.cs` | `Honua.CloudIntegration.Tests/AwsBatchExecutionRealCertificationTests.cs`, `AwsBatchComputeBackendTests.cs`, `AwsBatchJobDefinitionTierSelectorTests.cs`, `AwsBatchRequestCancellationTests.cs`, `AwsBatchServiceUrlPolicyTests.cs`, `AwsBatchStackTagTests.cs`, `AwsBatchStateMapperTests.cs`, `CustomCodeSubmitTests.cs`, `ManagedGpuPack*.cs`, `CustomCodeArtifactIngestorTests.cs`, `GeoprocessingJobServiceTests.cs` | **Keep/review (`#7881`)** — optional remote GP/import backend (`aws-serverless` / opted-in Batch) |
| `src/Honua.Cloud/Aws/Features/ControlPlane/AwsBatchJobClient.cs` | `BatchAndDeployBackendsRegistration.cs`, `AwsBatchComputeBackend.cs` | Same AWS Batch suite + `AuditFixPlatform_AwsTests.cs`, `CustomCodeBatchBoundaryTests.cs`, `GpDeploymentHandoffTests.cs` | **Keep/review (`#7881`)** — pairs with `AwsBatchComputeBackend` |
| `src/Honua.Cloud/Aws/Features/ControlPlane/CustomCodeRunWindow.cs` | `AwsBatchComputeBackend.cs` | Covered via `AwsBatchComputeBackendTests.cs` | **Keep/review (`#7881`)** — pairs with `AwsBatchComputeBackend` |

### Shared (AWS telemetry & workload adapters)

| File | Callers (`src/`) | Tests | Recommendation |
| --- | --- | --- | --- |
| `src/Honua.Cloud/Aws/Features/ControlPlane/CloudWatchDeployTelemetryProviderEvaluator.cs` | `BatchAndDeployBackendsRegistration.cs` | `AuditFixPlatform_AwsTests.cs`, `CloudWatchDeployTelemetryProviderEvaluatorTests.cs`, `DeployWorkflowReconcilerCloudWatchZeroErrorTests.cs` | **Keep** (CloudWatch deploy telemetry gate) |
| `src/Honua.Cloud/Aws/Features/ControlPlane/EcsWorkloadControl.cs` | `BatchAndDeployBackendsRegistration.cs`, `Executors/AwsGovernedWorkloadExecutor.cs` | `GovernedWorkloadExecutorTests.cs` | **Keep** (governed ECS workload ops; used by autonomy/ops actions) |

### Other cloud/orchestrator target (AWS Lambda)

| File | Callers (`src/`) | Tests | Recommendation |
| --- | --- | --- | --- |
| `src/Honua.Cloud/Aws/Features/ControlPlane/AwsLambdaAliasClient.cs` | `BatchAndDeployBackendsRegistration.cs`, `AwsLambdaGitOpsDeployBackend.cs`, `LambdaAliasRecycle.cs`, `scripts/cloud/lambda-deploy-driver/Program.cs` | `DeployBackendRollbackTruthfulnessTests.cs`, `AuditFixPlatform_AwsTests.cs`, `AwsLambdaAliasRealCertificationTests.cs`, `AwsLambdaGitOpsDeployBackendTests.cs`, `DeployWorkflowReconcilerLambdaTests.cs`, `ReleaseImageConvergenceTests.cs`, `RollbackDataPlaneHealthTests.cs`, `scripts/cloud/test-certify-lambda-preview.py` | **Trim candidate (`#7881`)** — non-certified Lambda target |
| `src/Honua.Cloud/Aws/Features/ControlPlane/AwsLambdaGitOpsDeployBackend.cs` | `BatchAndDeployBackendsRegistration.cs`, `scripts/cloud/lambda-deploy-driver/LambdaDeployDriver.csproj`, `Program.cs` | `AwsLambdaGitOpsDeployBackendTests.cs`, `DeployWorkflowReconcilerLambdaTests.cs`, `ReleaseImageConvergenceTests.cs`, `RollbackDataPlaneHealthTests.cs`, `scripts/cloud/test-certify-lambda-preview.py` | **Trim candidate (`#7881`)** — non-certified Lambda target |
| `src/Honua.Cloud/Aws/Features/ControlPlane/LambdaAliasRecycle.cs` | `BatchAndDeployBackendsRegistration.cs`, `Executors/AwsGovernedWorkloadExecutor.cs` | `GovernedWorkloadExecutorTests.cs` | **Trim candidate (`#7881`)** — non-certified Lambda target |

---

## 2. Azure Cloud Control Plane (`src/Honua.Cloud/Azure/Features/ControlPlane/`)

All files below belong to **`Other cloud/orchestrator target` (Azure)** — Azure is not a
certified 2026.1 deployment target. All three remain wired in
`src/Honua.Server/Startup/BatchAndDeployBackendsRegistration.cs` under
`#if !HONUA_EXCLUDE_AZURE`.

| File | Callers (`src/`) | Tests | Recommendation |
| --- | --- | --- | --- |
| `src/Honua.Cloud/Azure/Features/ControlPlane/AzureBatchClient.cs` | `Program.cs`, `BatchAndDeployBackendsRegistration.cs`, `src/Honua.Server/Features/ControlPlane/AzureBatchComputeBackend.cs` | `HttpRbacSecuritySweepTests.cs`, `AzureBatchComputeBackendTests.cs`, `AzureBatchDataPlaneClientTests.cs`, `AzureBatchEndpointHardeningTests.cs` | **Trim candidate (`#7881`)** |
| `src/Honua.Cloud/Azure/Features/ControlPlane/AzureControlPlaneCredential.cs` | `AzureBatchClient.cs`, `AzureMonitorDeployTelemetryProviderEvaluator.cs` | Covered indirectly via callers above | **Trim candidate (`#7881`)** |
| `src/Honua.Cloud/Azure/Features/ControlPlane/AzureMonitorDeployTelemetryProviderEvaluator.cs` | `BatchAndDeployBackendsRegistration.cs` | `AuditFixPlatform_JobsCloudTests.cs`, `AzureMonitorDeployTelemetryProviderEvaluatorTests.cs` | **Trim candidate (`#7881`)** |

---

## 3. Server Control Plane (`src/Honua.Server/Features/ControlPlane/`) — 128 files

### Other cloud/orchestrator targets (25 files)

| Target | Files | Callers (`src/`) | Tests | Recommendation |
| --- | --- | --- | --- | --- |
| Azure | `AzureBatchComputeBackend.cs` | `BatchAndDeployBackendsRegistration.cs`, `ControlPlaneOptions.cs`, `KubernetesJobBatchComputeBackend.cs` (comment refs) | `AzureBatchComputeBackendTests.cs`, `AzureBatchEndpointHardeningTests.cs`, `ExecutionJobReconcilerTests.cs` | **Trim candidate (`#7881`)** |
| AWS Lambda (event endpoint) | `ControlPlaneLambdaEventEndpoint.cs` | `ControlPlaneReconcileRegistration.cs` (`AddHonuaControlPlaneLambdaEventTargets`) | `ControlPlaneLambdaEventEndpointTests.cs`, `ControlPlaneLambdaEventTargetsTests.cs`, off-host cache-disabled event-endpoint test in `tests/dotnet/Honua.Server.Tests/Features/Infrastructure/ControlPlane/`, `scripts/ci/check-retired-cache.test.py` | **Keep/review (`#7881`)** — hybrid event-mode trigger entrypoint |
| Kubernetes / Argo Rollouts (9) | `ArgoRolloutsClient.cs`, `KubernetesArgoRolloutsDeployBackend.cs`, `KubernetesApiRequestFactory.cs`, `KubernetesErrorBodyReader.cs`, `KubernetesJobBatchComputeBackend.cs`, `KubernetesJobClient.cs`, `KubernetesJobEnvironment.cs`, `KubernetesJobManifestSerializer.cs`, `KubernetesJobModels.cs` | `BatchAndDeployBackendsRegistration.cs`, `ControlPlaneOptions.cs`, `Program.cs` (`KubernetesJobClient`) | `DeployBackendRollbackTruthfulnessTests.cs`, `ArgoRolloutsPatchSerializerTests.cs`, `KubernetesArgoRolloutsDeployBackendTests.cs`, `KubernetesJobClientTests.cs`, `KubernetesJobBatchComputeBackendTests.cs`, `KubernetesJobEnvironmentTests.cs`, `KubernetesJobManifestSecurityContextTests.cs`, `RollbackDataPlaneHealthTests.cs`, `ExecutionJobReconcilerTests.cs`, `ControlPlaneOptionsValidatorTests.cs`, `Honua.CloudIntegration.Tests/Kubernetes*.cs` (`.github/workflows/cloud-integration-harness.yml`) | **Trim candidate (`#7881`)** — keep rollback contracts truthful while present |
| Docker Compose (13) | `ComposeDeployBackend.cs`, `ComposeExecutor/ComposeContractApproval.cs`, `ComposeExecutorCodes.cs`, `ComposeExecutorOptions.cs`, `ComposeExecutorProtocol.cs`, `ComposeExecutorRules.cs`, `ComposeProjectController.cs`, `ComposeProjectController.ContractGate.cs`, `ComposeReaderGate.cs`, `ComposeServiceReadback.cs`, `ComposeSocketClient.cs`, `DockerComposeProcess.cs`, `RestoreCredentialCommands.cs` | `BatchAndDeployBackendsRegistration.cs`, `DeployWorkflowService.cs`, `Executors/DeployOperationExecutor.cs`, `Executors/OpsActionAdminConfigChangeApplier.cs`, `Restore/DurableRestoreOperations.cs`, `Hosting/ComposeExecutor/ComposeExecutorCommand.cs`, `ManagedComposeObserver.cs`, `McpPlatformOpsReader.cs`, `ObservabilityServiceCollectionExtensions.cs`, `LegacyGatewayOperationAdapter.cs` | `DeployBackendRollbackTruthfulnessTests.cs`, `ComposeProposalExecutorIntegrationTests.cs`, `ComposeProposalExecutorTests*.cs`, `DeployControlEndpointsTests.cs`, `DurableRestoreLifecycleIntegrationTests.cs`, `ManagedComposeObserverTests*.cs`, `McpPlatformOpsReaderTests*.cs`, `OperationGatewayStateMachineTests.cs`, `HttpRbacSecuritySweepTests.cs`, `ManagedSecretPostgresRestoreTests.cs`, `AuditFixServer_Batch4ServerOpsGrpcTests.cs` | **Keep** (local evaluation & Compose release lifecycle; `.github/workflows/compose-release-lifecycle.yml`) |
| Mixed: Separate ECS + K8s GitOps (1) | `GitOpsDeployBackends.cs` (`KubernetesGitOpsDeployBackend`, `AwsEcsGitOpsDeployBackend`) | `BatchAndDeployBackendsRegistration.cs` | `DeployWorkflowServiceTests.cs`, `GitOpsDeployBackendCapabilityTests.cs`, `ReleaseImageConvergenceTests.cs` | **Trim candidate (`#7881`)** — neither backend serves CloudFormation Launch Stack |

### Shared control-plane runtime, reconciliation, approval, and restore (103 files)

All files below are **Shared** infrastructure (PostgreSQL control-plane state,
operation gateway, approvals, durable job orchestration, health/telemetry gates,
metadata/coordinated release lifecycle, cell restore, and rollback). None should be
deleted.

| Group | Files | Primary callers (`src/`) | Representative tests |
| --- | --- | --- | --- |
| Core storage, options, validation & HTTP (15) | `ControlPlaneEnumValidation.cs`, `ControlPlaneHttpClients.cs`, `ControlPlaneLambdaConnectionRelease.cs` (serverless/event-handler guard used by 18 `src/` files), `ControlPlaneNotReadyGuard.cs`, `ControlPlaneOptions.cs`, `ControlPlaneProbeHttpHandler.cs`, `ControlPlaneRetentionOptions.cs`, `ControlPlaneStorage.cs`, `ControlPlaneTriggerOptions.cs`, `PostgresFeatureChangeCompactor.cs`, `PostgresFeatureChangeCompactor.Sql.cs`, `PostgresFeatureChangeOutboxRetention.cs`, `PostgresOperationProposalStore.cs`, `PostgresOperationProposalStore.Batches.cs`, `PostgresOperationProposalStore.Evidence.cs` | `Program.cs`, `PostgresSharedStateRegistration.cs`, `ControlPlaneReconcileRegistration.cs`, `DeployControlEndpoints.cs`, `AdminLiveEndpoints.cs`, `CapabilityManifestOptionsSnapshot.cs`, 18+ feature DI extensions | `ControlPlaneEnumValidationTests.cs`, `ControlPlaneHttpClientsTests.cs`, `ControlPlaneLambdaConnectionReleaseTests.cs`, `ControlPlaneOptionsTests`, `ControlPlaneProbeHttpHandlerTests.cs`, `ControlPlaneStateHarness.cs`, `PostgresOperationProposalStoreTests.cs`, `FeatureChangeOutboxRetentionTests.cs`, `FeatureChangeReadHorizonTests.cs`, `TemporalRollbackRestoreTests.cs`, `AotSuppressionAuditTests.cs` |
| Workflow operation store, sweeps & leases (11) | `BackstopSweepBackgroundService.cs`, `ExecutionJobBackstopSweepService.cs`, `JobOrchestrationServiceCollectionExtensions.cs` (`AddJobOrchestration`), `OperationLeases.cs`, `PostgresWorkflowOperationStore.cs`, `PostgresWorkflowOperationStore.Queries.cs`, `ReconcilerLeaseHelper.cs`, `TransitionObservingWorkflowOperationStore.cs`, `WorkflowOperationBackstopSweepService.cs`, `WorkflowOperationLeaseRunner.cs`, `WorkflowOperationRetention.cs` | `Program.cs`, `FeatureRegistrationExtensions.cs:216`, `ControlPlaneReconcileRegistration.cs`, `PostgresSharedStateRegistration.cs`, `ExecutionWorkerHostComposition.cs` | `DurableJobSubstrateRegistrationTests.cs`, `ExecutionWorkerProfileTests.cs`, `PostgresWorkflowOperationStoreTests.cs`, `ReconcilerLeaseHelperTests.cs`, `DeployReleaseTimelineTests.cs`, `ControlPlaneTriggerTests.cs`, `ControlPlaneDeployTriggerTests.cs`, `ServerSurfacePlaneTests.cs`, `AdminRealtimeGroupsTests.cs` |
| Event dispatch & scheduled ticks (5) | `ControlPlaneEventEndpoints.cs`, `ControlPlaneEventHandler.cs`, `OperationReconcileDispatcher.cs`, `ScheduledTickDispatcher.cs`, `ScheduledTickEndpoints.cs` (`MapScheduledTickEndpoints`) | `ServerSurfacePlaneEndpoints.cs:169`, `ControlPlaneReconcileRegistration.cs`, `ControlPlaneLambdaEventEndpoint.cs`, `ExecutionWorkerHostComposition.cs` | `ControlPlaneEventAuthorizationTests.cs`, `RouteAuthorizationInventoryGuardTests.cs`, `ErrorHandlingPolicyTests.cs`, `OperationReconcileDispatcherTests.cs`, `ScheduledTickDispatcherTests.cs`, `ScheduledTickTriggerModeTests.cs`, `Wave15AuditRegressionTests.cs` |
| Operation gateway, approvals & autonomy (20) | `ApprovedExecutionKey.cs`, `AutonomousOperationConvergence.cs`, `ConfigurationOperationCatalogs.cs`, `FindingInvocation.cs`, `IOpsRemediationGateway.cs`, `OperationApprovalAuthorization.cs`, `OperationApprovalDenialRecorder.cs`, `OperationExecutorCatalog.cs`, `OperationGateway.cs`, `OperationGateway.EvidenceConsumption.cs`, `OperationHumanApprovalAuthority.cs`, `OperationHumanApprovalAuthority.CoordinatedRelease.cs`, `OperationHumanApprovalAuthority.Deploy.cs`, `OperationHumanApprovalBindingV1.cs`, `OperationHumanApprovalEvidenceValidation.cs`, `OperationHumanApprovalModels.cs`, `OperationInitiationResolver.cs`, `OperationProposalJsonContext.cs`, `OperationProposalRoleAuthority.cs`, `OperationProposerApiKeyAuthority.cs` | `Program.cs`, `ProposalEndpoints.cs`, `DeployControlEndpoints*.cs`, `CoordinatedReleaseControlEndpoints.cs`, `OperationsServiceCollectionExtensions.cs`, `AdminOperationApprovalBridge.cs`, `FolderApprovalAuthorization.cs`, `McpPlatformOpsReader.cs`, `OpsFindingsService.cs` | `OperationEnvelopeArchitectureTests.cs`, `OperationGatewayStateMachineTests*.cs`, `OperationGatewayAutonomyTests*.cs`, `OperationGatewayAuditJsonTests.cs`, `OperationHumanApprovalAuthorityTests.cs`, `OperationApprovalDenialRecorderTests.cs`, `OperationProposalRoleAuthorityTests.cs`, `OperationProposerApiKeyAuthorityTests.cs`, `GatewayExecutorCompletenessTests.cs`, `ConfigurationOperationCatalogsTests.cs`, `DeployTargetKindContractTests.cs`, `OpsFindingsServiceTests.Remediation.cs` |
| Deploy workflow, health gates & rollback probes (18) | `DeployHealthProbe.cs`, `DeployPromotionPolicy.cs`, `DeployTelemetryPolicy.cs`, `DeployTelemetrySignalEvaluator.cs`, `DeployTelemetrySignalEvaluatorLog.cs`, `DeployWorkflowReconciler.cs`, `DeployWorkflowReconciler.Admission.cs`, `DeployWorkflowReconciler.InterruptedSubmission.cs`, `DeployWorkflowReconciler.ManualPromotion.cs`, `DeployWorkflowReconciler.RollbackRetry.cs`, `DeployWorkflowReconciler.TransientDeferral.cs`, `DeployWorkflowService.cs`, `DeployWorkflowService.HumanApproval.cs`, `DeployWorkflowService.InterruptedSubmission.cs`, `DeployWorkflowService.ManualCutover.cs`, `DeployWorkflowService.RestoreCellRelease.cs`, `DeployWorkflowService.TargetIdentity.cs`, `RollbackDataPlaneProbe.cs` | `Program.cs`, `BatchAndDeployBackendsRegistration.cs`, `ControlPlaneReconcileRegistration.cs`, `DeployControlEndpoints*.cs`, `DeployOperationExecutor.cs`, `CoordinatedReleaseStepExecutors.cs`, `AwsEcsAlbDeployBackend.cs`, `ComposeDeployBackend.cs` | `DeployHealthProbeTests.cs`, `DeployTelemetryPolicyTests.cs`, `DeployTelemetrySignalEvaluatorTests*.cs`, `DeployWorkflowServiceTests.cs`, `DeployWorkflowReconcilerHealthGateTests.cs`, `DeployWorkflowReconcilerCloudWatchZeroErrorTests.cs`, `DeployRollbackRecoveryTests.cs`, `RollbackDataPlaneHealthTests.cs`, `AwsEcsAlbRollbackFailureRealCertificationTests.cs`, `ControlPlaneConcurrencyWave3Tests.cs`, `ControlPlanePrivateProbeTests.cs` |
| Metadata release, coordinated release & catalog watchers (16) | `CatalogActivationWatcher.cs`, `CdnInvalidationTransitionListener.cs`, `CoordinatedReleaseApprovalBinding.cs`, `CoordinatedReleaseControlService.cs`, `CoordinatedReleasePrincipal.cs`, `CoordinatedReleaseReconciler.cs`, `CoordinatedReleaseStepExecutors.cs`, `MetadataReleaseControlService.cs`, `MetadataReleaseReconciler.cs`, `MetadataReleaseReconciler.Stages.cs`, `MetadataReleaseScriptExecutor.cs`, `MetadataReleaseStageActions.cs`, `PlatformConvergenceKey.cs`, `ReleaseChangeCdnInvalidation.cs`, `ReleaseReconciliationTransientErrors.cs`, `SubstrateProfileResolver.cs` | `Program.cs`, `ControlPlaneReconcileRegistration.cs`, `CoordinatedReleaseControlEndpoints.cs`, `MetadataReleaseControlEndpoints.cs`, `DeployControlEndpoints.cs`, `WorkflowRollbackOperations.cs`, `McpPlatformOpsReader.cs`, `OpsFindingsService.cs` | `CatalogActivationWatcherTests.cs`, `CdnInvalidationTransitionListenerTests.cs`, `CoordinatedReleaseControlEndpointsTests*.cs`, `CoordinatedReleaseHumanApprovalTests.cs`, `CoordinatedReleaseReconcilerTests.cs`, `CoordinatedReleaseRollbackSettlementIntegrationTests*.cs`, `MetadataReleaseControlEndpointsTests.cs`, `MetadataReleaseReconcilerTests.cs`, `MetadataReleaseLifecycleFixTests.cs`, `PostgresCdnReleaseRecordTests.cs`, `ReleaseReconciliationRecoveryTests.cs`, `SubstrateProfileResolverTests.cs` |
| Executors (11) | `Executors/AdminConfigOperationExecutor.cs`, `AlertDispatchAutonomousOperationConvergence.cs`, `AwsGovernedWorkloadExecutor.cs`, `DeployOperationExecutor.cs`, `GovernedWorkloadExecutor.cs`, `MetadataReleaseOperationExecutor.cs`, `OpsActionAdminConfigChangeApplier.cs`, `OpsActionCatalog.cs`, `OpsActionModel.cs`, `OpsActionWorkloadApplier.cs`, `RestoreGuardedDeployOperationExecutor.cs` | `Program.cs`, `BatchAndDeployBackendsRegistration.cs`, `OperationGateway.cs`, `ProposalEndpoints.cs`, `DeployControlEndpoints.cs`, `LegacyGatewayOperationAdapter.cs`, `McpPlatformOpsReader.cs`, `OpsFindingsService.cs` | `SeatParityContractTests.cs`, `AlertDispatchAutonomousOperationConvergenceTests.cs`, `GovernedWorkloadExecutorTests.cs`, `OpsActionCatalogTests.cs`, `ApprovedDeployOperationExecutorTests.cs`, `ProposalEndpointsTests.RollbackReadiness.cs`, `PlatformReleaseConvergeEndpointTests.cs`, `GatewayExecutorCompletenessTests.cs`, `RootProvisioningOperationLineageTests.cs` |
| Restore & pre-migration gate (7) | `Restore/DurableRestoreOperations.cs`, `DurableRestoreWorker.TransientRetry.cs`, `PreMigrationRestoreRegistration.cs` (`AddPreMigrationRestore`), `RestoreAdapters.cs`, `RestoreAwsAdapters.cs`, `RestoreDeployAdmission.cs`, `RestoreGate.cs` | `Program.cs:561`, `DeployWorkflowService*.cs`, `DeployControlEndpoints.RestoreCellRelease.cs`, `OperationGateway.cs`, `OperationReconcileDispatcher.cs`, `RestoreGuardedDeployOperationExecutor.cs` | `DurableRestoreWorkerTests.cs`, `DurableRestoreLifecycleIntegrationTests.cs`, `PreMigrationRestoreCoordinatorTests.cs`, `RestoreDeployAdmissionTests.cs`, `DeployControlEndpointsTests.RestoreCellRelease.cs`, `DeployHumanApprovalReplayTests.cs`, `DeployRollbackRecoveryTests.cs` |

*(Count check: 15 + 11 + 5 + 20 + 18 + 16 + 11 + 7 = 103 Shared files; plus 25 Other/Mixed = 128 total in `src/Honua.Server/Features/ControlPlane/`.)*

---

## 4. Startup, Monitoring, Operations, and Temporal Rollback Files (11 files)

| File | Target | Callers (`src/`) | Tests | Recommendation |
| --- | --- | --- | --- | --- |
| `src/Honua.Server/Startup/BatchAndDeployBackendsRegistration.cs` | `Shared` | `Program.cs:487` | `DeployBackendRollbackTruthfulnessTests.cs`, `ExecutionJobReconcilerTests.InProcessBackend.cs`, `ExecutionWorkerProfileTests.cs` | **Keep** (registers all backends; edit only when trimming non-certified backends under `#7881`) |
| `src/Honua.Server/Startup/ControlPlaneIamDefaults.cs` | `Shared` | `src/Honua.Db/Postgres/ServiceCollectionExtensions.cs` | In-memory default IAM tests | **Keep** |
| `src/Honua.Server/Startup/ControlPlaneReconcileRegistration.cs` | `Shared` | `Program.cs:497,607,938,941` | `ExecutionWorkerProfileTests.cs`, `DurableJobSubstrateRegistrationTests.cs`, `ControlPlaneLambdaEventTargetsTests.cs` | **Keep** |
| `src/Honua.Server/Features/Infrastructure/Monitoring/DeployPreflightMigrationPlanCache.cs` | `Shared` | `DeployPreflightProbe.cs` | `DeployPreflightProbe*.cs` | **Keep** |
| `src/Honua.Server/Features/Infrastructure/Monitoring/DeployPreflightProbe.cs` | `Shared` | `Program.cs`, `DeployControlEndpoints.cs`, `ObservabilityEndpoints.cs`, `OpsFindingsService.cs`, `OpsHealthSnapshotService.cs`, `SupportTelemetrySnapshotCollector.cs` | `LocalSubstrateMigrationGateTests.cs`, `DeployPreflightProbe*.cs`, `OpsFindingsServiceTests.cs`, `OpsFindingsWorkflowSourceCollectionTests.cs` | **Keep** |
| `src/Honua.Server/Features/Infrastructure/Monitoring/OpsFindingsService.CatalogRollback.cs` | `Shared` | `ObservabilityServiceCollectionExtensions.cs`, `OpsAutonomyPolicyDefaults.cs`, `OpsFindingsAutonomyEvaluationService.cs`, `OpsFindingsEvidence.cs`, `OpsHealthSnapshotService.cs`, `ServingLatencyBreachDetector.cs` | `SeatParityContractTests.cs`, `OpsFindingsServiceTests.CatalogRollback.cs`, `OpsFindingsServiceTests.*.cs`, `McpPlatformOpsReaderTests.cs`, `OpsNotificationReminderRunnerTests.cs` | **Keep** (rollback stays) |
| `src/Honua.Server/Features/Infrastructure/Monitoring/OpsWatchdogEventMapper.cs` | `CloudFormation Launch Stack` | `OpsExternalEventMapper.cs`, `OpsNotificationReminderRunner.cs` | `OpsWatchdogEventMapperTests.cs`, `OpsNotificationReminderRunnerTests.cs` | **Keep** |
| `src/Honua.Server/Features/Infrastructure/Monitoring/OpsWatchdogStartupReconciliation.cs` | `CloudFormation Launch Stack` | `Program.cs:667` | `OpsAutonomySettingsWriterTests.cs`, `OpsWatchdogStartupReconciliationTests.cs` | **Keep** |
| `src/Honua.Server/Features/Operations/WorkflowRollbackApprovalMapper.cs` | `Shared` | `OperationsServiceCollectionExtensions.cs` | `McpPlatformOpsAndRollbackWave4Tests.cs`, `WorkflowRollbackApprovalTests.cs` | **Keep** (rollback stays) |
| `src/Honua.Server/Features/Operations/WorkflowRollbackOperations.cs` | `Shared` | `CoordinatedReleaseControlEndpoints.cs`, `DeployControlEndpoints.cs`, `OperationGateway.cs`, `OperationsServiceCollectionExtensions.cs`, `ServerOperationDescriptorProvider.cs`, `WorkflowRollbackApprovalMapper.cs` | `OperationEnvelopeArchitectureTests.cs`, `DeployControlPlatformAuthorityTests.cs`, `McpPlatformOpsAndRollbackWave4Tests.cs`, `WorkflowRollbackApprovalTests.cs` | **Keep** (rollback stays) |
| `src/Honua.Server/Features/Temporal/TemporalRollbackAnnouncer.cs` | `Shared` | `FeatureRegistrationExtensions.cs` | `TemporalRollbackAnnouncerTests.cs` | **Keep** (rollback stays) |

---

## 5. Cloud, Rollback, and Canary Scripts (19 files)

| File | Target | Callers / Workflows | Tests | Recommendation |
| --- | --- | --- | --- | --- |
| `scripts/cloud/deploy-canary.sh` | `Other cloud/orchestrator target` (Kubernetes `kubectl`) + `Dead/Unreferenced` in production/CI | **Zero** `src/` or workflow callers | `tests/python/unit/test_canary_health_probe.py` (sole caller) | **Primary trim candidate (`#11650`, `#7881`)** — drives `kubectl`, not ECS/CloudFormation |
| `scripts/cloud/certify-ecs-alb-serving.sh` | `Separate ECS deploy backend` | `.github/workflows/real-aws-certification.yml` | `scripts/ci/certify-ecs-alb-serving.test.py` | **Keep** while `real-aws-certification.yml` certifies `honua-aws-ecs-alb` |
| `scripts/cloud/certify-lambda-preview.sh` | `Other cloud/orchestrator target` (AWS Lambda) | `.github/workflows/lambda-preview-certification.yml` | `scripts/cloud/test-certify-lambda-preview.py` | **Trim candidate (`#7881`)** |
| `scripts/cloud/lambda-certification.md` | `Other cloud/orchestrator target` (AWS Lambda) | `scripts/ci/check-retired-cache.py` | `scripts/cloud/test-certify-lambda-preview.py` | **Trim candidate (`#7881`)** |
| `scripts/cloud/lambda-certification.py` | `Other cloud/orchestrator target` (AWS Lambda) | `certify-lambda-preview.sh`, `scripts/ci/check-retired-cache.py` | `scripts/cloud/test-certify-lambda-preview.py`, `scripts/ci/check-retired-cache.test.py`, `ClientCompatSeedMigratedDatabaseTests.cs` | **Trim candidate (`#7881`)** |
| `scripts/cloud/lambda-deploy-driver/LambdaDeployDriver.csproj` | `Other cloud/orchestrator target` (AWS Lambda) | `.github/workflows/lambda-preview-certification.yml` | `scripts/ci/managed-test-build.py`, `scripts/cloud/test-certify-lambda-preview.py` | **Trim candidate (`#7881`)** |
| `scripts/cloud/lambda-deploy-driver/Program.cs` | `Other cloud/orchestrator target` (AWS Lambda) | Compiled into `LambdaDeployDriver.dll` (`lambda-certification.py:958`) | Tested via `test-certify-lambda-preview.py` | **Trim candidate (`#7881`)** |
| `scripts/cloud/test-certify-lambda-preview.py` | `Other cloud/orchestrator target` (AWS Lambda) | `.github/workflows/lambda-preview-certification.yml`, `scripts/ci/check-retired-cache.py` | Self-test script | **Trim candidate (`#7881`)** |
| `scripts/cloud/post-deployment-verification.sh` | `Other cloud/orchestrator target` (generic HTTP / Terraform post-apply) | `run-cloud-post-apply-validation.sh`, `scripts/scale/scale-test.sh` | Exercised by `cloud-post-apply-validation.yml` | **Keep** (reusable HTTP verification probe) |
| `scripts/cloud/run-cloud-post-apply-validation.sh` | `Other cloud/orchestrator target` (Terraform post-apply / local target) | `.github/workflows/cloud-post-apply-validation.yml`, `cloud-post-apply-validation-nightly.yml` | Local target in `cloud-post-apply-validation.yml` | **Keep/review (`#11650`)** |
| `scripts/cloud/start-local-post-apply-target.sh` | `Other cloud/orchestrator target` (local post-apply target) | `.github/workflows/cloud-post-apply-validation.yml` | `scripts/ci/fixtures/test-shell-server-ownership.py` | **Keep** with `cloud-post-apply-validation.yml` |
| `scripts/ci/test-manual-rollback-readiness.py` | `Other cloud/orchestrator target` (legacy Compose rollback) | `scripts/ci/validate-ci-router.sh` | Tests `tests/integration/test_compose_manual_rc1_rollback.py` | **Keep** (rollback test; founder rule: rollback stays) |
| `scripts/qualification/gp-canary.sh` | `Other cloud/orchestrator target` (GP buffer canary, not serving deploy) | `.github/workflows/gp-buffer-canary.yml` | `scripts/qualification/test_gp_canary.py` | **Keep** (GP reliability qualification) |
| `scripts/qualification/gp_canary.py` | `Other cloud/orchestrator target` (GP buffer canary) | `gp-canary.sh`, `.github/workflows/gp-buffer-canary.yml` | `scripts/qualification/test_gp_canary.py` | **Keep** |
| `scripts/qualification/gp-canary-streak.sh` | `Other cloud/orchestrator target` (GP buffer canary) | `.github/workflows/gp-buffer-canary.yml` | `scripts/qualification/test_gp_lifecycle_harness.py` | **Keep** |
| `scripts/qualification/gp_canary_streak.py` | `Other cloud/orchestrator target` (GP buffer canary) | `gp-canary-streak.sh` | `scripts/qualification/test_gp_canary.py` | **Keep** |
| `scripts/qualification/gp_canary_rehearsal.py` | `Other cloud/orchestrator target` (GP buffer canary) | `.github/workflows/gp-buffer-canary.yml` | `scripts/qualification/test_gp_canary.py` | **Keep** |
| `scripts/qualification/test_gp_canary.py` | `Other cloud/orchestrator target` (GP buffer canary) | `.github/workflows/gp-buffer-canary.yml` | Self-test suite | **Keep** |
| `docker/gp-reliability/canary-rehearsal.yml` | `Other cloud/orchestrator target` (GP buffer canary) | `.github/workflows/gp-buffer-canary.yml` | Rehearsal topology for `gp_canary_rehearsal.py` | **Keep** |

---

## 6. Related Workflows (`.github/workflows/`)

| Workflow | Target | Role | Recommendation |
| --- | --- | --- | --- |
| `deploy.yml` | `Shared` | Builds and publishes server images (consumed by Launch Stack and other targets) | **Keep** |
| `deploy-platform-images.yml` | `Shared` | Builds and publishes worker/platform images | **Keep** |
| `certified-image-dispatch.yml` | `Shared` | Dispatches ECS-only nightly container build on green trunk CI | **Keep** |
| `promote-server-tags.yml` | `Shared` | Retags attested multi-arch OCI digests without rebuilding | **Keep** |
| `alerting-enabled-candidate.yml` | `Shared` | Verifies alerting webhook delivery E2E on candidate changes | **Keep** |
| `trunk-signal-watchdog.yml` | `Shared` | CI-signal watchdog (monitors cancelled/stuck trunk CI; not runtime deploy) | **Keep** |
| `trunk-red-hold-release.yml` | `Shared` | Releases `trunk-red-hold` PR labels when trunk CI returns green | **Keep** |
| `release-bundle.yml` | `Shared` | Legacy v1 release-train orchestrator | **Trim candidate (`#11650`)** once v2 gate driver replaces it |
| `release-bundle-tooling.yml` | `Shared` | Tests `scripts/release/**` bundle tooling | **Keep** while `release-bundle.yml` remains |
| `real-aws-certification.yml` | `Separate ECS deploy backend` | Runs `RealAwsCertification` + `certify-ecs-alb-serving.sh` against separate ECS/ALB harness | **Keep/review (`#7881`)** |
| `gp-buffer-canary.yml` | `Other cloud/orchestrator target` (GP canary) | Runs GP buffer canary harness, rehearsal, and streak check | **Keep** |
| `compose-release-lifecycle.yml` | `Other cloud/orchestrator target` (Compose) | Validates Compose executor and release lifecycle | **Keep** |
| `cloud-post-apply-validation.yml` | `Other cloud/orchestrator target` (post-apply) | Runs post-deployment HTTP verification + `CloudDeploymentValidationTests` | **Keep/review (`#11650`)** |
| `cloud-post-apply-validation-nightly.yml` | `Other cloud/orchestrator target` (post-apply) | Nightly wrapper for `cloud-post-apply-validation.yml` | **Keep/review (`#11650`)** |
| `cloud-integration-harness.yml` | `Other cloud/orchestrator target` (K8s/LocalStack) | Runs Kubernetes Job + LocalStack integration tests | **Keep/review (`#7881`)** |
| `lambda-preview-certification.yml` | `Other cloud/orchestrator target` (AWS Lambda) | Builds `LambdaDeployDriver` and certifies Lambda Preview target | **Trim candidate (`#7881`)** |

---

## Summary of trim candidates (proposal only — no deletions)

For review in `#11650` and `#7881`:

1. **Immediate unreferenced candidate (`#11650`):** `scripts/cloud/deploy-canary.sh` (and its sole unit test `tests/python/unit/test_canary_health_probe.py`) — drives `kubectl` canary rollouts with zero runtime or workflow callers.
2. **Legacy v1 release orchestrator (`#11650`):** `.github/workflows/release-bundle.yml` (once replaced by the new gate driver).
3. **Non-certified target backends (`#7881`):**
   - **AWS Lambda:** `AwsLambdaAliasClient.cs`, `AwsLambdaGitOpsDeployBackend.cs`, `LambdaAliasRecycle.cs`, `scripts/cloud/certify-lambda-preview.sh`, `scripts/cloud/lambda-certification.{md,py}`, `scripts/cloud/lambda-deploy-driver/**`, `scripts/cloud/test-certify-lambda-preview.py`, `.github/workflows/lambda-preview-certification.yml` (note: keep `ControlPlaneLambdaConnectionRelease.cs` as `Shared` unless event-handler mode is retired).
   - **Azure:** `src/Honua.Cloud/Azure/Features/ControlPlane/**`, `src/Honua.Server/Features/ControlPlane/AzureBatchComputeBackend.cs`.
   - **Kubernetes / Argo Rollouts:** `ArgoRolloutsClient.cs`, `KubernetesArgoRolloutsDeployBackend.cs`, `KubernetesApiRequestFactory.cs`, `KubernetesErrorBodyReader.cs`, `KubernetesJob*.cs`, `.github/workflows/cloud-integration-harness.yml`.
   - **GitOps deploy backends:** `GitOpsDeployBackends.cs` (`AwsEcsGitOpsDeployBackend`, `KubernetesGitOpsDeployBackend`).
4. **Separate ECS deploy backend scoping decision (`#7881`):** `AwsEcsAlbDeployBackend*.cs`, `AwsDeploymentAlarmAdmission.cs`, `AwsSdkDeploymentAlarmClient.cs`, `AwsSdkEcsClient.ReleaseImage.cs`, `EcsTaskDefinitionImage.cs`, `EcsTaskDefinitionRevision.cs`, `scripts/cloud/certify-ecs-alb-serving.sh`, `.github/workflows/real-aws-certification.yml`. Keep until explicitly decided — **do not assume it serves CloudFormation Launch Stack, and keep all rollback code intact.**
