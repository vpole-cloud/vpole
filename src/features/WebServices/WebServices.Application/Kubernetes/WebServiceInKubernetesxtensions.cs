// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using k8s.Models;
using Pole.Features.Core.Kubernetes;
using Pole.Features.ResourceDeployments.Contracts;
using Pole.Features.WebServices.Domain;

namespace Pole.Features.WebServices.Application.Kubernetes;

public static class WebServiceInKubernetesxtensions
{
    extension(WebService webService)
    {
        public WebServiceInKubernetes ToKubernetes(
            string kubernetesNamespace,
            ResourceDeploymentIngressConfiguration? ingressConfiguration,
            ResourceDeploymentComputeConfiguration computeConfiguration,
            int fixedReplicas,
            WorkloadIdentityLabels placementIdentity) => WebServiceInKubernetes.Create(
            webService,
            kubernetesNamespace,
            ingressConfiguration,
            computeConfiguration,
            fixedReplicas,
            placementIdentity);
    }

    extension(ProcessArguments arguments)
    {
        /// <summary>
        ///     Kubernetes replaces <c>$(NAME)</c> and <c>$$</c> in a command, and in a probe not in the same way as in a
        ///     container. An escaped dollar sign comes back as it was, so the process gets the text that was written.
        /// </summary>
        public IList<string> ToKubernetes() =>
        [
            .. arguments.Values.Select(value => value.Replace("$", "$$", StringComparison.Ordinal))
        ];
    }

    extension(ProbeConfig probeConfig)
    {
        public V1Probe ToV1Probe() => new()
        {
            HttpGet = probeConfig.Action is HttpProbe http
                ? new V1HTTPGetAction { Path = http.Path, Port = http.Port }
                : null,
            TcpSocket = probeConfig.Action is TcpProbe tcp ? new V1TCPSocketAction { Port = tcp.Port } : null,
            Exec = probeConfig.Action is CommandProbe command
                ? new V1ExecAction { Command = command.Command.ToKubernetes() }
                : null,
            InitialDelaySeconds = probeConfig.InitialDelaySeconds,
            PeriodSeconds = probeConfig.PeriodSeconds,
            TimeoutSeconds = probeConfig.TimeoutSeconds,
            FailureThreshold = probeConfig.FailureThreshold,
            SuccessThreshold = probeConfig.SuccessThreshold,
        };
    }
}
