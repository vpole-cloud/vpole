using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Pole.Tests.AppHost.Integration;

internal sealed class BootstrapKubernetesFixture(
    WebApplication application,
    X509Certificate2 certificate,
    string kubeconfigPath
) : IAsyncDisposable
{
    public string KubeconfigPath { get; } = kubeconfigPath;

    public static async Task<BootstrapKubernetesFixture> StartAsync(string directory, CancellationToken token)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddHours(1));
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions
            {
                Args = [],
                ApplicationName = typeof(BootstrapKubernetesFixture).Assembly.FullName,
                EnvironmentName = "Development",
            });
        builder.WebHost.ConfigureKestrel(options => options.Listen(
            IPAddress.Loopback,
            0,
            endpoint => endpoint.UseHttps(certificate)));
        var application = builder.Build();
        application.MapGet(
            "/version",
            () => Results.Json(
                new
                {
                    major = "1", minor = "31", gitVersion = "v1.31.4", gitCommit = "fixture", gitTreeState = "clean",
                    buildDate = "2026-11-14T00:00:00Z", goVersion = "go1.24", compiler = "gc", platform = "linux/amd64",
                }));
        application.MapGet(
            "/api/v1/namespaces/kube-system",
            () => Results.Json(
                new
                {
                    apiVersion = "v1", kind = "Namespace",
                    metadata = new { name = "kube-system", uid = "profile-fixture-cluster" },
                }));
        application.MapPost(
            "/apis/authorization.k8s.io/v1/selfsubjectaccessreviews",
            () => Results.Json(
                new
                {
                    apiVersion = "authorization.k8s.io/v1", kind = "SelfSubjectAccessReview",
                    status = new { allowed = true },
                }));
        application.MapGet(
            "/{**path}",
            () => Results.Json(
                new
                {
                    apiVersion = "v1", kind = "List", metadata = new { resourceVersion = "1" },
                    items = Array.Empty<object>(),
                }));
        try
        {
            await application.StartAsync(token);
            var address = application.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!
                .Addresses.Single();
            var kubeconfigPath = Path.Combine(directory, "kubeconfig");
            await File.WriteAllTextAsync(
                kubeconfigPath,
                $$"""
                  apiVersion: v1
                  kind: Config
                  clusters:
                  - name: fixture
                    cluster:
                      server: {{address}}
                      certificate-authority-data: {{Convert.ToBase64String(certificate.RawData)}}
                  users:
                  - name: fixture
                    user:
                      token: isolated-fixture-token
                  contexts:
                  - name: fixture
                    context:
                      cluster: fixture
                      user: fixture
                  current-context: fixture
                  """,
                token);
            return new BootstrapKubernetesFixture(application, certificate, kubeconfigPath);
        }
        catch
        {
            await application.DisposeAsync();
            certificate.Dispose();
            throw;
        }
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            await application.StopAsync(timeout.Token);
        }
        finally
        {
            await application.DisposeAsync();
            certificate.Dispose();
        }
    }
}
