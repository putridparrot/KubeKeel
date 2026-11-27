using k8s;
using k8s.Autorest;
using KubePilot.Clusters;
using k8s.Models;
using KubePilot.Extensions;
using PutridParrot.Results;

namespace KubePilot.Services;

// https://kubernetes.io/docs/reference/generated/kubernetes-api/v1.32/

/// <summary>
/// Typed access to the "active" context for the existing per-resource pages. Connections themselves are
/// owned and shared by <see cref="IClusterManager"/>; switching context or namespace here no longer
/// rebuilds a client.
/// </summary>
public class KubernetesClientService : IKubernetesClientService
{
    private readonly IClusterManager _clusterManager;
    private string? _contextName;
    private string? _namespace;

    public KubernetesClientService(IClusterManager clusterManager)
    {
        _clusterManager = clusterManager;
        _contextName = clusterManager.CurrentContextName;
        _namespace = Contexts().FirstOrDefault(c => c.Name == _contextName)?.Namespace;
    }

    public void UseContext(string contextName, string? ns = null)
    {
        if (Contexts().All(c => c.Name != contextName))
        {
            throw new KeyNotFoundException($"No kubeconfig context named '{contextName}'.");
        }

        _contextName = contextName;
        _namespace = string.IsNullOrEmpty(ns) ? null : ns;
    }

    public void SetNamespace(string? ns = null) => _namespace = string.IsNullOrEmpty(ns) ? null : ns;

    public string GetCurrentContext() => _contextName ?? string.Empty;
    public string GetCurrentNamespace() => _namespace ?? string.Empty;

    private IReadOnlyList<KubeContext> Contexts() => _clusterManager.Contexts;

    /// <summary>The client for the active context, or null when there is no usable context.</summary>
    private IKubernetes? Client => ClientFor(_contextName);

    private IKubernetes? ClientFor(string? contextName) =>
        contextName is not null && _clusterManager.TryGetConnection(contextName, out var connection)
            ? connection!.Client
            : null;

    private IKubernetes RequireClient() =>
        Client ?? throw new InvalidOperationException("No Kubernetes context is selected.");

    public async Task<IResult<V1PodList>> GetPodsAsync(string? nameSpace = null, bool? watch = null)
    {
        return await GetOrDefault(Client,
            k => nameSpace.HasValue() ? k.CoreV1.ListNamespacedPodAsync(nameSpace) : k.CoreV1.ListPodForAllNamespacesAsync(),
            () => new V1PodList { Items = [] });
    }

    public async Task<IResult<V1ConfigMapList>> GetConfigMapsAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.CoreV1.ListNamespacedConfigMapAsync(nameSpace) : k.CoreV1.ListConfigMapForAllNamespacesAsync(),
            () => new V1ConfigMapList { Items = [] });
    }

    public async Task<IResult<V1DaemonSetList>> GetDaemonSetsAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.AppsV1.ListNamespacedDaemonSetAsync(nameSpace) : k.AppsV1.ListDaemonSetForAllNamespacesAsync(),
            () => new V1DaemonSetList { Items = [] });
    }

    public async Task<IResult<V1DeploymentList>> GetDeploymentsAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.AppsV1.ListNamespacedDeploymentAsync(nameSpace) : k.AppsV1.ListDeploymentForAllNamespacesAsync(),
            () => new V1DeploymentList { Items = [] });
    }

    public async Task<IResult<V1EndpointsList>> GetEndpointsAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.CoreV1.ListNamespacedEndpointsAsync(nameSpace) : k.CoreV1.ListEndpointsForAllNamespacesAsync(), 
            () => new V1EndpointsList { Items = [] });
    }

    public async Task<string[]> GetNamespaceNamesAsync()
    {
        var namespaces = await GetNamespacesAsync();
        if (namespaces.IsSuccess())
        {
            var ns = namespaces.Value.Items.Select(s => s.Metadata.Name).ToArray();
            return [string.Empty, ..ns];
        }
        return [];
    }
    public async Task<IResult<V1NamespaceList>> GetNamespacesAsync(string? contextName = null)
    {
        return await GetOrDefault(contextName is null ? Client : ClientFor(contextName),
            k => k.CoreV1.ListNamespaceAsync(), () => new V1NamespaceList { Items = [] });
    }

    public async Task<IResult<V1NodeList>> GetNodesAsync()
    {
        return await GetOrDefault(Client, k => k.CoreV1.ListNodeAsync(), () => new V1NodeList { Items = [] });
    }

    public async Task<IResult<V1ReplicationControllerList>> GetReplicationControllersAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.CoreV1.ListNamespacedReplicationControllerAsync(nameSpace) : k.CoreV1.ListReplicationControllerForAllNamespacesAsync(), 
            () => new V1ReplicationControllerList { Items = [] });
    }

    public async Task<IResult<V1ReplicaSetList>> GetReplicaSetsAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.AppsV1.ListNamespacedReplicaSetAsync(nameSpace) : k.AppsV1.ListReplicaSetForAllNamespacesAsync(), 
            () => new V1ReplicaSetList { Items = [] });
    }

    public async Task<IResult<V1ServiceList>> GetServicesAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.CoreV1.ListNamespacedServiceAsync(nameSpace) : k.CoreV1.ListServiceForAllNamespacesAsync(),
            () => new V1ServiceList { Items = [] });
    }

    public async Task<IResult<V1StatefulSetList>> GetStatefulSetsAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.AppsV1.ListNamespacedStatefulSetAsync(nameSpace) : k.AppsV1.ListStatefulSetForAllNamespacesAsync(),
            () => new V1StatefulSetList { Items = [] });
    }

    public async Task<IResult<V1CronJobList>> GetCronJobsAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.BatchV1.ListNamespacedCronJobAsync(nameSpace) : k.BatchV1.ListCronJobForAllNamespacesAsync(),
            () => new V1CronJobList { Items = [] });
    }

    public async Task<IResult<V1JobList>> GetJobsAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.BatchV1.ListNamespacedJobAsync(nameSpace) : k.BatchV1.ListJobForAllNamespacesAsync(), 
            () => new V1JobList { Items = [] });
    }

    public async Task<IResult<V1EndpointSliceList>> GetEndpointSlicesAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.DiscoveryV1.ListNamespacedEndpointSliceAsync(nameSpace) : k.DiscoveryV1.ListEndpointSliceForAllNamespacesAsync(),
            () => new V1EndpointSliceList { Items = [] });
    }

    public async Task<IResult<V1SecretList>> GetSecretsAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.CoreV1.ListNamespacedSecretAsync(nameSpace) : k.CoreV1.ListSecretForAllNamespacesAsync(),
            () => new V1SecretList { Items = [] });
    }

    public async Task<IResult<V1PersistentVolumeList>> GetPersistentVolumesAsync()
    {
        return await GetOrDefault(Client, k => k.CoreV1.ListPersistentVolumeAsync(),
            () => new V1PersistentVolumeList { Items = [] });
    }

    public async Task<IResult<V1IngressList>> GetIngressesAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.NetworkingV1.ListNamespacedIngressAsync(nameSpace) : k.NetworkingV1.ListIngressForAllNamespacesAsync(),
            () => new V1IngressList { Items = [] });
    }

    public async Task<IResult<V1IngressClassList>> GetIngressClassesAsync()
    {
        return await GetOrDefault(Client, k => k.NetworkingV1.ListIngressClassAsync(),
            () => new V1IngressClassList { Items = [] });
    }

    public async Task<IResult<V1PersistentVolumeClaimList>> GetPersistentVolumeClaimsAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.CoreV1.ListNamespacedPersistentVolumeClaimAsync(nameSpace) : k.CoreV1.ListPersistentVolumeClaimForAllNamespacesAsync(),
            () => new V1PersistentVolumeClaimList { Items = [] });
    }

    public async Task<IResult<V1StorageClassList>> GetStorageClassesAsync()
    {
        return await GetOrDefault(Client, k => k.StorageV1.ListStorageClassAsync(),
            () => new V1StorageClassList { Items = [] });
    }

    public async Task<IResult<V1VolumeAttachmentList>> GetVolumeAttachmentsAsync()
    {
        return await GetOrDefault(Client, k => k.StorageV1.ListVolumeAttachmentAsync(),
            () => new V1VolumeAttachmentList { Items = [] });
    }

    public async Task<IResult<V1VolumeAttributesClassList>> GetVolumeAttributesClassesAsync()
    {
        return await GetOrDefault(Client, k => k.StorageV1.ListVolumeAttributesClassAsync(),
            () => new V1VolumeAttributesClassList { Items = [] });
    }

    public async Task<IResult<V1APIServiceList>> GetApiServicesAsync()
    {
        return await GetOrDefault(Client, k => k.ApiregistrationV1.ListAPIServiceAsync(),
            () => new V1APIServiceList { Items = [] });
    }

    public async Task<IResult<V1CertificateSigningRequestList>> GetCertificateSigningRequestsAsync()
    {
        return await GetOrDefault(Client, k => k.CertificatesV1.ListCertificateSigningRequestAsync(),
            () => new V1CertificateSigningRequestList { Items = [] });
    }

    public async Task<IResult<V1ClusterRoleList>> GetClusterRolesAsync()
    {
        return await GetOrDefault(Client, k => k.RbacAuthorizationV1.ListClusterRoleAsync(),
            () => new V1ClusterRoleList { Items = [] });
    }

    public async Task<IResult<V1ClusterRoleBindingList>> GetClusterRoleBindingsAsync()
    {
        return await GetOrDefault(Client, k => k.RbacAuthorizationV1.ListClusterRoleBindingAsync(),
            () => new V1ClusterRoleBindingList { Items = [] });
    }

    public async Task<IResult<V1ComponentStatusList>> GetComponentStatusesAsync()
    {
        return await GetOrDefault(Client, k => k.CoreV1.ListComponentStatusAsync(),
            () => new V1ComponentStatusList { Items = [] });
    }

    public async Task<IResult<V1FlowSchemaList>> GetFlowSchemasAsync()
    {
        return await GetOrDefault(Client, k => k.FlowcontrolApiserverV1.ListFlowSchemaAsync(),
            () => new V1FlowSchemaList { Items = [] });
    }

    public async Task<IResult<V1IPAddressList>> GetIPAddressesAsync()
    {
        return await GetOrDefault(Client, k => k.NetworkingV1.ListIPAddressAsync(), () => new V1IPAddressList { Items = [] });
    }

    public async Task<IResult<V1LeaseList>> GetLeasesAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.CoordinationV1.ListNamespacedLeaseAsync(nameSpace) : k.CoordinationV1.ListLeaseForAllNamespacesAsync(), 
            () => new V1LeaseList { Items = [] });
    }

    public async Task<IResult<V1alpha2LeaseCandidateList>> GetLeaseCandidatesAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.CoordinationV1alpha2.ListNamespacedLeaseCandidateAsync(nameSpace) : k.CoordinationV1alpha2.ListLeaseCandidateForAllNamespacesAsync(),
            () => new V1alpha2LeaseCandidateList { Items = [] });
    }

    public async Task<IResult<V1PriorityLevelConfigurationList>> GetPriorityLevelConfigurationsAsync()
    {
        return await GetOrDefault(Client, k => k.FlowcontrolApiserverV1.ListPriorityLevelConfigurationAsync(),
            () => new V1PriorityLevelConfigurationList { Items = [] });
    }

    public async Task<IResult<V1ResourceQuotaList>> GetResourceQuotasAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.CoreV1.ListNamespacedResourceQuotaAsync(nameSpace) : k.CoreV1.ListResourceQuotaForAllNamespacesAsync(), 
            () => new V1ResourceQuotaList { Items = [] });
    }

    public async Task<IResult<V1RoleList>> GetRolesAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.RbacAuthorizationV1.ListNamespacedRoleAsync(nameSpace) : k.RbacAuthorizationV1.ListRoleForAllNamespacesAsync(),
            () => new V1RoleList { Items = [] });
    }

    public async Task<IResult<V1RoleBindingList>> GetRoleBindingsAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.RbacAuthorizationV1.ListNamespacedRoleBindingAsync(nameSpace) : k.RbacAuthorizationV1.ListRoleBindingForAllNamespacesAsync(),
            () => new V1RoleBindingList { Items = [] });
    }

    public async Task<IResult<V1RuntimeClassList>> GetRuntimeClassesAsync()
    {
        return await GetOrDefault(Client, k => k.NodeV1.ListRuntimeClassAsync(), () => new V1RuntimeClassList { Items = [] });
    }

    public async Task<IResult<V1ServiceAccountList>> GetServiceAccountsAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.CoreV1.ListNamespacedServiceAccountAsync(nameSpace) : k.CoreV1.ListServiceAccountForAllNamespacesAsync(),
            () => new V1ServiceAccountList { Items = [] });
    }

    private static async Task<IResult<T>> GetOrDefault<T>(IKubernetes? k, Func<IKubernetes, Task<T>> getter, Func<T> defaultResult)
    {
        if(k == null)
        {
            return Result.Failure(defaultResult(), "Kubernetes client is not initialized.");
        }

        try
        {
            return Result.Success(await getter(k));
        }
        catch (HttpOperationException e)
        {
            return Result.Failure(defaultResult(), $"Error - {e.Response.ReasonPhrase}");
        }
        catch (Exception e)
        {
            return Result.Failure(defaultResult(), e.Message);
        }
    }

    public async Task<IResult<V1ServiceCIDRList>> GetServiceCIDRSAsync()
    {
        return await GetOrDefault(Client, k => k.NetworkingV1.ListServiceCIDRAsync(),
            () => new V1ServiceCIDRList { Items = [] });
    }

    public async Task<IResult<V1alpha1StorageVersionList>> GetStorageVersionsAsync()
    {
        return await GetOrDefault(Client, k => k.InternalApiserverV1alpha1.ListStorageVersionAsync(),
            () => new V1alpha1StorageVersionList { Items = [] });
    }

    public async Task<IResult<V1beta1StorageVersionMigrationList>> GetStorageVersionMigrationsAsync()
    {
        return await GetOrDefault(Client, k => k.StoragemigrationV1beta1.ListStorageVersionMigrationAsync(),
            () => new V1beta1StorageVersionMigrationList { Items = [] });
    }

    public async Task<IResult<V1beta1ClusterTrustBundleList>> GetClusterTrustBundlesAsync()
    {
        return await GetOrDefault(Client, k => k.CertificatesV1beta1.ListClusterTrustBundleAsync(),
            () => new V1beta1ClusterTrustBundleList { Items = [] });
    }

    public async Task<IResult<V1ControllerRevisionList>> GetControllerRevisionsAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.AppsV1.ListNamespacedControllerRevisionAsync(nameSpace) : k.AppsV1.ListControllerRevisionForAllNamespacesAsync(),
            () => new V1ControllerRevisionList { Items = [] });
    }

    public async Task<IResult<V1CustomResourceDefinitionList>> GetCustomResourceDefinitionsAsync()
    {
        return await GetOrDefault(Client, k => k.ApiextensionsV1.ListCustomResourceDefinitionAsync(),
            () => new V1CustomResourceDefinitionList { Items = [] });
    }

    public async Task<IResult<V1beta1DeviceClassList>> GetDeviceClassesAsync()
    {
        return await GetOrDefault(Client, k => k.ResourceV1beta1.ListDeviceClassAsync(),
            () => new V1beta1DeviceClassList { Items = [] });
    }

    public async Task<IResult<V1LimitRangeList>> GetLimitRangesAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.CoreV1.ListNamespacedLimitRangeAsync(nameSpace) : k.CoreV1.ListLimitRangeForAllNamespacesAsync(),
            () => new V1LimitRangeList { Items = [] });
    }

    public async Task<IResult<V2HorizontalPodAutoscalerList>> GetHorizontalPodAutoscalersAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.AutoscalingV2.ListNamespacedHorizontalPodAutoscalerAsync(nameSpace) : k.AutoscalingV2.ListHorizontalPodAutoscalerForAllNamespacesAsync(),
            () => new V2HorizontalPodAutoscalerList { Items = [] });
    }

    public async Task<IResult<V1MutatingWebhookConfigurationList>> GetMutatingWebhookConfigurationsAsync()
    {
        return await GetOrDefault(Client, k => k.AdmissionregistrationV1.ListMutatingWebhookConfigurationAsync(),
            () => new V1MutatingWebhookConfigurationList { Items = [] });
    }

    public async Task<IResult<V1PodTemplateList>> GetPodTemplatesAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.CoreV1.ListNamespacedPodTemplateAsync(nameSpace) : k.CoreV1.ListPodTemplateForAllNamespacesAsync(),
            () => new V1PodTemplateList { Items = [] });
    }

    public async Task<IResult<V1PodDisruptionBudgetList>> GetPodDisruptionBudgetsAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.PolicyV1.ListNamespacedPodDisruptionBudgetAsync(nameSpace) : k.PolicyV1.ListPodDisruptionBudgetForAllNamespacesAsync(),
            () => new V1PodDisruptionBudgetList { Items = [] });
    }

    public async Task<IResult<V1PriorityClassList>> GetPriorityClassesAsync()
    {
        return await GetOrDefault(Client, k => k.SchedulingV1.ListPriorityClassAsync(),
            () => new V1PriorityClassList { Items = [] });
    }

    public async Task<IResult<V1beta1ResourceClaimList>> GetResourceClaimsAsync(string? nameSpace = null)
    {
            return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.ResourceV1beta1.ListNamespacedResourceClaimAsync(nameSpace) : k.ResourceV1beta1.ListResourceClaimForAllNamespacesAsync(),
                () => new V1beta1ResourceClaimList { Items = [] });
    }

    public async Task<IResult<V1beta1ResourceClaimTemplateList>> GetResourceClaimTemplatesAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.ResourceV1beta1.ListNamespacedResourceClaimTemplateAsync(nameSpace) : k.ResourceV1beta1.ListResourceClaimTemplateForAllNamespacesAsync(),
            () => new V1beta1ResourceClaimTemplateList { Items = [] });
    }

    public async Task<IResult<V1beta1ResourceSliceList>> GetResourceSlicesAsync()
    {
        return await GetOrDefault(Client, k => k.ResourceV1beta1.ListResourceSliceAsync(),
            () => new V1beta1ResourceSliceList { Items = [] });
    }

    public async Task<IResult<V1ValidatingAdmissionPolicyList>> GetValidatingAdmissionPoliciesAsync()
    {
        return await GetOrDefault(Client, k => k.AdmissionregistrationV1.ListValidatingAdmissionPolicyAsync(),
            () => new V1ValidatingAdmissionPolicyList { Items = [] });
    }       

    public async Task<IResult<V1ValidatingAdmissionPolicyBindingList>> GetValidatingAdmissionPolicyBindingsAsync()
    {
        return await GetOrDefault(Client, k => k.AdmissionregistrationV1.ListValidatingAdmissionPolicyBindingAsync(),
            () => new V1ValidatingAdmissionPolicyBindingList { Items = [] });
    }

    public async Task<IResult<V1ValidatingWebhookConfigurationList>> GetValidatingWebhookConfigurationsAsync()
    {
        return await GetOrDefault(Client, k => k.AdmissionregistrationV1.ListValidatingWebhookConfigurationAsync(),
            () => new V1ValidatingWebhookConfigurationList { Items = [] });
    }

    public async Task<IResult<V1NetworkPolicyList>> GetNetworkPoliciesAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.NetworkingV1.ListNamespacedNetworkPolicyAsync(nameSpace) : k.NetworkingV1.ListNetworkPolicyForAllNamespacesAsync(),
            () => new V1NetworkPolicyList { Items = [] });
    }

    public async Task<IResult<V1alpha1MutatingAdmissionPolicyList>> GetMutatingAdmissionPoliciesAsync()
    {
        return await GetOrDefault(Client, k => k.AdmissionregistrationV1alpha1.ListMutatingAdmissionPolicyAsync(),
            () => new V1alpha1MutatingAdmissionPolicyList { Items = [] });
    }

    public async Task<IResult<V1alpha1MutatingAdmissionPolicyBindingList>> GetMutatingAdmissionPolicyBindingsAsync()
    {
        return await GetOrDefault(
            Client, k => k.AdmissionregistrationV1alpha1.ListMutatingAdmissionPolicyBindingAsync(),
            () => new V1alpha1MutatingAdmissionPolicyBindingList { Items = [] });
    }

    public async Task<string> GetPodLogsAsync(string nameSpace, string podName)
    {
        var stream = await RequireClient().CoreV1.ReadNamespacedPodLogAsync(
            name: podName, nameSpace, 
            //container:
            follow: false,
            tailLines:100);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    public async Task<IResult<PodMetricsList>> GetPodMetricsAsync()
    {
        // kubectl get apiservices (v1beta1.metrics.k8s.io. If it's missing, you'll need to install the Metrics Server)
        return Result.Success(await RequireClient().GetKubernetesPodsMetricsAsync());
    }

    public async Task<IResult<NodeMetricsList>> GetNodeMetricsAsync()
    {
        // kubectl get apiservices (v1beta1.metrics.k8s.io. If it's missing, you'll need to install the Metrics Server)
        return Result.Success(await RequireClient().GetKubernetesNodesMetricsAsync());
    }

    public async Task<IResult<V1APIResourceList>> GetApiResourcesAsync()
    {
        return await GetOrDefault(Client, 
            k => k.CoreV1.GetAPIResourcesAsync(),
            () => new V1APIResourceList { GroupVersion = string.Empty, Resources = [] });
    }

    public async Task<IResult<V1APIGroupList>> GetAPIVersionsAsync()
    {
        return await GetOrDefault(Client,
            k => k.Apis.GetAPIVersionsAsync(),
            () => new V1APIGroupList());
    }

    public async Task<IResult<Corev1EventList>> GetEventsAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.CoreV1.ListNamespacedEventAsync(nameSpace) : k.CoreV1.ListEventForAllNamespacesAsync(),
            () => new Corev1EventList());
    }

    public async Task<IResult<V1CSIDriverList>> GetCsiDriversAsync()
    {
        return await GetOrDefault(Client,
            k => k.StorageV1.ListCSIDriverAsync(),
            () => new V1CSIDriverList());
    }
    public async Task<IResult<V1CSINodeList>> GetCsiNodesAsync()
    {
        return await GetOrDefault(
            Client, k => k.StorageV1.ListCSINodeAsync(),
            () => new V1CSINodeList());
    }

    public async Task<IResult<V1CSIStorageCapacityList>> GetCsiStorageCapacitiesAsync(string? nameSpace = null)
    {
        return await GetOrDefault(Client, k => nameSpace.HasValue() ? k.StorageV1.ListNamespacedCSIStorageCapacityAsync(nameSpace) : k.StorageV1.ListCSIStorageCapacityForAllNamespacesAsync(),
            () => new V1CSIStorageCapacityList());
    }

    public async Task<IResult<V1Pod>> DescribePodAsync(string podName, string nameSpace)
    {
        return await GetOrDefault(
            Client, k => k.CoreV1.ReadNamespacedPodAsync(podName, nameSpace),
            () => new V1Pod());
    }

    public async Task<IResult<V1Node>> DescribeNodeAsync(string nodeName)
    {
        return await GetOrDefault(
            Client, k => k.CoreV1.ReadNodeAsync(nodeName),
            () => new V1Node());
    }

    // kubectl get deployment my-app -o yaml
    public async Task<IResult<V1Deployment>> DescribeDeploymentAsync(string deploymentName, string namespaceName = "default")
    {
        return await GetOrDefault(
            Client, k => k.AppsV1.ReadNamespacedDeploymentAsync(deploymentName, namespaceName),
            () => new V1Deployment());
    }

    public async Task<IResult<V1Ingress>> DescribeIngressAsync(string ingressName, string namespaceName = "default")
    {
        return await GetOrDefault(Client, k => k.NetworkingV1.ReadNamespacedIngressAsync(ingressName, namespaceName),
            () => new V1Ingress());
    }

}