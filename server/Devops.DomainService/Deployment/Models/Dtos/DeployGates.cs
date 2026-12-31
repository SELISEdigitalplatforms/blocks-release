using Devops.DomainService.Billing;
using Devops.DomainService.Deployment.Interfaces;

namespace Devops.DomainService.Deployment.Models.Dtos;

/// <summary>
/// What a deploy passes before anything starts: the project's plan (billing) and the deployment-mode step. Taken
/// together so the build service's constructor stays small. Without a billing guard no billing check runs (every build
/// proceeds); DI always supplies it.
/// </summary>
public sealed record DeployGates(IDeploymentModeService Mode, IReleaseBillingGuard? Billing = null);
