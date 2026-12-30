// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s.Models;

namespace Pole.Features.Core.Kubernetes;

/// <summary>
///     An init container that ends when the network policy of its pod is in effect. On K3s a new pod runs before its
///     rules exist, and a connection from that time stays open.
/// </summary>
/// <remarks>
///     The API server shows it: it always listens, and the policy of these pods does not allow it. While it answers, the
///     container waits, without a limit: a pod never starts open. The answer of the DNS server proves that the network
///     of the pod works, so that a closed port means the policy. It is asked for a name of the cluster, which it knows
///     itself. Before that, nc has to reach a port of the pod itself: without nc, every address looks closed.
///     It proves only the start. It cannot tell a closed port from an API server that does not listen, and it checks one
///     address, so it says nothing about the other address family of the pod.
/// </remarks>
public static class NetworkPolicyWait
{
    /// <summary>BusyBox, pinned by digest.</summary>
    public const string DefaultImage = "docker.io/library/busybox:1.37.0" +
        "@sha256:5b0da975d434fb4475a57a353c505122dffbe8b066b7414a3a4391e20bc41028";

    /// <summary>
    ///     The name in the pods of resources of a tenant. It is longer than the name of a web service may be, because the
    ///     container of the service has that name.
    /// </summary>
    public const string WorkloadContainer = "vpole-wait-for-the-network-policy";

    private const string Script = """
                                  set -eu
                                  # The shell is process 1 and ignores a signal without a handler.
                                  trap 'exit 1' TERM
                                  nc -l -s 127.0.0.1 -p 50000 </dev/null >/dev/null 2>&1 &
                                  tries=0
                                  until nc -z -w 2 127.0.0.1 50000 2>/dev/null; do
                                    tries=$((tries + 1))
                                    if [ "$tries" -ge 5 ]; then
                                      echo "Failed: nc of this image cannot open a connection."
                                      exit 1
                                    fi
                                    sleep 1
                                  done
                                  name=$(awk '$1 == "search" { print $2; exit }' /etc/resolv.conf)
                                  closed=0
                                  while [ "$closed" -lt 3 ]; do
                                    if ! nslookup "${name:-cluster.local}" | grep -q '^Server:'; then
                                      closed=0
                                      echo "Waiting: the DNS server does not answer."
                                    elif nc -z -w 2 "$KUBERNETES_SERVICE_HOST" "$KUBERNETES_SERVICE_PORT"; then
                                      closed=0
                                      echo "Waiting: the API server is still reachable."
                                    else
                                      closed=$((closed + 1))
                                      echo "Closed: check $closed of 3."
                                    fi
                                    [ "$closed" -eq 3 ] || sleep 1
                                  done
                                  """;

    /// <summary>
    ///     The only init container of a pod, so it ends before the code of a tenant or Redis starts. It gets nothing of
    ///     the tenant: no configuration, Secrets or volumes.
    /// </summary>
    /// <param name="image">Null when the pod need not wait.</param>
    public static IList<V1Container>? ForWorkload(string? image)
    {
        if (image is null)
            return null;

        var container = Container(WorkloadContainer, image);
        // A pod with an image of a tenant sets no user. BusyBox would run as root there, which the pod refuses.
        container.SecurityContext.RunAsUser = 10001;
        container.SecurityContext.RunAsGroup = 10001;
        return [container];
    }

    /// <summary>
    ///     Whether the wait holds the pod now. That includes a wait that cannot run, for example because the cluster
    ///     cannot load its image: the tenant has no part in either.
    /// </summary>
    public static bool Holds(V1Pod pod) => pod.Metadata.DeletionTimestamp is null &&
        pod.Status?.InitContainerStatuses?.Any(status =>
            status.Name == WorkloadContainer && status.State?.Terminated is not { ExitCode: 0 }) == true;

    /// <param name="name">The name of the container, which no other container of the pod may have.</param>
    /// <param name="image">An image with BusyBox.</param>
    public static V1Container Container(string name, string image) => new()
    {
        Name = name,
        Image = image,
        Command = ["sh", "-c", Script],
        SecurityContext = RestrictedPodSecurity.Container(readOnlyRootFilesystem: true),
        Resources = new V1ResourceRequirements
        {
            Requests = new Dictionary<string, ResourceQuantity> { ["cpu"] = new("10m"), ["memory"] = new("16Mi") },
            Limits = new Dictionary<string, ResourceQuantity> { ["memory"] = new("64Mi") },
        },
    };
}
