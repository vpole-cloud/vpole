// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using MongoDB.Driver;
using Pole.Features.Domains.Domain;
using Pole.Features.GitOps.Compiler;

namespace Pole.Tests.Integration.GitOps;

public abstract partial class DeclarativePipelineTestBase
{
    private protected IMongoCollection<HostnameBinding> DomainBindings =>
        Fixture.Database.GetCollection<HostnameBinding>("HostnameBindings");

    private protected static ManifestFile[] HostnameSnapshot(string relativeName = "api") =>
    [
        .. DomainZoneSnapshot(),
        new(
            "hostname.yaml",
            $$"""
              apiVersion: gitops.vpole.cloud/v1alpha1
              kind: HostnameBinding
              metadata:
                name: api-hostname
              spec:
                zone: company-zone
                resource: {kind: WebService, name: demo-api}
                deploymentTarget: {{NamedCatalogTestData.TargetName}}
                relativeName: {{relativeName}}
              """),
    ];
}
