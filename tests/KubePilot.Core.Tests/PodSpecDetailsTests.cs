using KubePilot.Resources;
using static KubePilot.Core.Tests.FakeKubeApi;

namespace KubePilot.Core.Tests;

public class PodSpecDetailsTests
{
    private static readonly KubeObject Pod = new(Json("""
        {"metadata":{"name":"web-1","namespace":"shop"},
         "spec":{
           "nodeName":"n1","serviceAccountName":"web-sa","priorityClassName":"high","restartPolicy":"Always",
           "nodeSelector":{"disktype":"ssd"},
           "tolerations":[{"key":"dedicated","operator":"Equal","value":"web","effect":"NoSchedule"},
                          {"key":"node.kubernetes.io/not-ready","operator":"Exists","effect":"NoExecute","tolerationSeconds":300}],
           "affinity":{"podAntiAffinity":{}},
           "volumes":[{"name":"cfg","configMap":{"name":"web-config"}},{"name":"data","persistentVolumeClaim":{"claimName":"web-data"}},
                      {"name":"tmp","emptyDir":{"medium":"Memory","sizeLimit":"64Mi"}},
                      {"name":"token","projected":{"sources":[{"serviceAccountToken":{"path":"token"}},{"configMap":{"name":"kube-root-ca.crt"}}]}}],
           "containers":[{"name":"web",
             "envFrom":[{"configMapRef":{"name":"web-env"}}],
             "env":[{"name":"MODE","value":"prod"},
                    {"name":"PASSWORD","valueFrom":{"secretKeyRef":{"name":"db","key":"password"}}},
                    {"name":"POD_NAME","valueFrom":{"fieldRef":{"fieldPath":"metadata.name"}}}],
             "volumeMounts":[{"name":"cfg","mountPath":"/etc/web","readOnly":true},{"name":"data","mountPath":"/data","subPath":"web"}],
             "livenessProbe":{"httpGet":{"path":"/healthz","port":8080},"initialDelaySeconds":5},
             "readinessProbe":{"tcpSocket":{"port":"http"},"periodSeconds":5,"failureThreshold":1}}]},
         "status":{"qosClass":"Burstable"}}
        """), "Pod", "v1");

    [Fact]
    public void Env_LiteralsReferencesAndEnvFrom()
    {
        var env = PodSpecDetails.Containers(Pod).Single().Env;

        Assert.Equal(["(all keys)", "MODE", "PASSWORD", "POD_NAME"], env.Select(e => e.Name));
        Assert.Equal(new ObjectRef("ConfigMap", "web-env", "shop"), env[0].Ref);
        Assert.Equal("prod", env[1].Value);
        Assert.Equal(("secret db, key password", "Secret"), (env[2].Source, env[2].Ref!.Kind));
        Assert.Null(env[2].Value); // a secret's value isn't in the pod spec
        Assert.Equal("field metadata.name", env[3].Source);
    }

    [Fact]
    public void Mounts_AndProbes()
    {
        var container = PodSpecDetails.Containers(Pod).Single();

        Assert.Equal([("/etc/web", true, null), ("/data", false, "web")], container.Mounts.Select(m => (m.MountPath, m.ReadOnly, m.SubPath)));
        Assert.Equal("HTTP GET :8080/healthz · after 5s, every 10s, timeout 1s, fails after 3", container.Probes[0].Description);
        Assert.Equal(("Readiness", "TCP port http · every 5s, timeout 1s, fails after 1"), (container.Probes[1].Kind, container.Probes[1].Description));
    }

    [Fact]
    public void Volumes_DescribeTheirSources()
    {
        var volumes = PodSpecDetails.Volumes(Pod);

        Assert.Equal(
            [("cfg", "configMap", "web-config"), ("data", "persistentVolumeClaim", "web-data"), ("tmp", "emptyDir", "Memory, limit 64Mi"),
             ("token", "projected", "serviceAccountToken, configMap kube-root-ca.crt")],
            volumes.Select(v => (v.Name, v.Type, v.Detail)));
        Assert.Equal("PersistentVolumeClaim", volumes[1].Ref!.Kind);
    }

    [Fact]
    public void Scheduling_NodeSelectorTolerationsAndIdentity()
    {
        var s = PodSpecDetails.Scheduling(Pod);

        Assert.Equal(new ObjectRef("Node", "n1", null), s.Node);
        Assert.Equal("ssd", s.NodeSelector["disktype"]);
        Assert.Equal(["dedicated=web: NoSchedule", "node.kubernetes.io/not-ready (any value): NoExecute for 300s"], s.Tolerations);
        Assert.True(s.HasAffinity);
        Assert.Equal(("web-sa", "high", "Burstable", "Always"), (s.ServiceAccount, s.PriorityClass, s.QosClass, s.RestartPolicy));
    }
}
