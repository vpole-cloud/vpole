// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using Microsoft.Extensions.DependencyInjection;
using Pole.Features.GitOps.Application.Jobs;
using Pole.Features.GitOps.Application.Lifecycle;
using Pole.Features.GitOps.Application.Sources;
using Pole.Features.GitOps.Compiler;
using Pole.Features.GitOps.Domain;
using Pole.Features.GitOps.Primitives;
using Pole.Tests.Integration.Infrastructure;
using Xunit;

namespace Pole.Tests.Integration.GitOps;

public abstract partial class DeclarativePipelineTestBase
{
    /// <summary>
    ///     Publishes <paramref name="remaining" />, confirms the removal of every other declaration of the
    ///     source and processes the scheduled lifecycle run.
    /// </summary>
    private protected Task<GitReconciliationRun> ConfirmRemovalAsync(ManifestFile[] remaining, string commit) =>
        ConfirmLifecycleAsync(remaining, commit, new GitPreviewResourceChanges(GitPreviewRemovalDisposition.Remove));

    /// <summary>
    ///     Publishes <paramref name="files" />, confirms the preview of <paramref name="intent" /> and processes the
    ///     scheduled lifecycle run.
    /// </summary>
    private protected async Task<GitReconciliationRun> ConfirmLifecycleAsync(
        ManifestFile[] files,
        string commit,
        GitPreviewIntent intent)
    {
        var sources = Services.GetRequiredService<GitRepositorySources>();
        var owner = (await sources.LoadAsync(Data.TenantId, source, default))!;
        repository.Publish(owner.Repository.ExternalRepositoryId, files, commit);
        var previews = Services.GetRequiredService<GitLifecyclePreviews>();
        var preview = Assert.IsType<GitOperationPreview>(
            (await previews.CreateAsync(
                new CreateLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    owner.Revision,
                    intent),
                default)).Value);
        var scheduled = Assert.IsType<GitLifecycleScheduled>(
            (await previews.ConfirmAsync(
                new ConfirmLifecyclePreview(
                    new GitSourceIdentity(owner.TenantId, owner.Id),
                    preview.Id,
                    preview.Revision,
                    Data.UserId),
                TestAuditActors.User,
                default)).Value);
        await Services.GetRequiredService<RepositorySourceJob>()
            .ProcessAsync(new GitSourceIdentity(owner.TenantId, owner.Id), default);
        return (await sources.RunAsync(owner.TenantId, owner.Id, scheduled.RunId, default))!;
    }
}
