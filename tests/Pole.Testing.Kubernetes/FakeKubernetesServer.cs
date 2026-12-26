// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using k8s;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Pole.Testing.Kubernetes;

/// <summary>
/// Serves a <see cref="FakeKubernetesApi"/> over HTTPS on a loopback port, so another process can use it
/// as a cluster through an ordinary kubeconfig.
/// </summary>
/// <remarks>
/// The server presents a certificate for <c>127.0.0.1</c> from its own certificate authority and requires
/// its bearer token, as a cluster reached with a service-account kubeconfig does. Requests share the
/// fake's state with the test, which can inspect or change it directly.
/// </remarks>
public sealed class FakeKubernetesServer : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly X509Certificate2 _authority;
    private readonly X509Certificate2 _certificate;
    private volatile bool _unreachable;

    private FakeKubernetesServer(
        FakeKubernetesApi api,
        WebApplication app,
        X509Certificate2 authority,
        X509Certificate2 certificate)
    {
        Api = api;
        _app = app;
        _authority = authority;
        _certificate = certificate;
    }

    /// <summary>The API whose state this server serves.</summary>
    public FakeKubernetesApi Api { get; }

    /// <summary>The HTTPS address of the API.</summary>
    public Uri Endpoint { get; private set; } = null!;

    /// <summary>The bearer token the server accepts.</summary>
    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();

    /// <summary>The PEM certificate of the authority that issued the server certificate.</summary>
    public string CertificateAuthorityPem => _authority.ExportCertificatePem();

    /// <summary>Starts serving <paramref name="api"/> on a free loopback port.</summary>
    public static async Task<FakeKubernetesServer> StartAsync(
        FakeKubernetesApi api,
        CancellationToken cancellationToken = default)
    {
        var (authority, certificate) = CreateCertificates();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(
            IPAddress.Loopback,
            0,
            listen => listen.UseHttps(certificate)));
        var app = builder.Build();
        var server = new FakeKubernetesServer(api, app, authority, certificate);
        app.Run(server.ServeAsync);
        await app.StartAsync(cancellationToken);
        var address = app.Services
            .GetRequiredService<IServer>()
            .Features
            .GetRequiredFeature<IServerAddressesFeature>()
            .Addresses
            .Single();
        server.Endpoint = new Uri($"https://127.0.0.1:{new Uri(address).Port.ToString(CultureInfo.InvariantCulture)}");
        return server;
    }

    /// <summary>Makes the server refuse every request and drop open watches until <see cref="Reconnect"/>.</summary>
    public void Disconnect()
    {
        _unreachable = true;
        Api.CloseWatches();
    }

    /// <summary>Serves requests again after <see cref="Disconnect"/>.</summary>
    public void Reconnect() => _unreachable = false;

    /// <summary>A kubeconfig with one context that reaches this server.</summary>
    public string Kubeconfig(string context) => $"""
                                                 apiVersion: v1
                                                 kind: Config
                                                 clusters:
                                                 - name: {context}
                                                   cluster:
                                                     server: {Endpoint.ToString().TrimEnd('/')}
                                                     certificate-authority-data: {Convert.ToBase64String(Encoding.ASCII.GetBytes(CertificateAuthorityPem))}
                                                 users:
                                                 - name: {context}
                                                   user:
                                                     token: {Token}
                                                 contexts:
                                                 - name: {context}
                                                   context:
                                                     cluster: {context}
                                                     user: {context}
                                                 current-context: {context}
                                                 """;

    /// <summary>A client configuration that trusts this server's authority.</summary>
    public KubernetesClientConfiguration CreateConfiguration()
    {
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(Kubeconfig("fake")));
        return KubernetesClientConfiguration.BuildConfigFromConfigFile(stream);
    }

    /// <summary>Creates a client whose calls pass <paramref name="handlers"/> and then a real connection.</summary>
    public k8s.Kubernetes CreateClient(bool http2, params DelegatingHandler[] handlers)
    {
        var configuration = CreateConfiguration();
        configuration.DisableHttp2 = !http2;
        configuration.HttpClientTimeout = Timeout.InfiniteTimeSpan;
        return new k8s.Kubernetes(configuration, handlers);
    }

    public async ValueTask DisposeAsync()
    {
        _unreachable = true;
        Api.CloseWatches();
        await _app.StopAsync();
        await _app.DisposeAsync();
        _certificate.Dispose();
        _authority.Dispose();
    }

    private async Task ServeAsync(HttpContext context)
    {
        if (_unreachable)
        {
            context.Abort();
            return;
        }

        if (context.Request.Headers.Authorization.ToString() != $"Bearer {Token}")
        {
            await WriteAsync(
                context,
                HttpStatusCode.Unauthorized,
                """{"kind":"Status","apiVersion":"v1","metadata":{},"status":"Failure","message":"Unauthorized","reason":"Unauthorized","code":401}""");
            return;
        }

        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
        var body = await reader.ReadToEndAsync(context.RequestAborted);
        var contentType = MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var media)
            ? media.MediaType
            : null;
        var target = context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget;
        FakeKubernetesResponse response;
        try
        {
            response = await Api.HandleAsync(
                context.Request.Method,
                target,
                contentType,
                body.Length == 0 ? null : body,
                context.RequestAborted);
        }
        catch (HttpRequestException)
        {
            context.Abort();
            return;
        }

        if (response.Stream is not { } stream)
        {
            await WriteAsync(context, response.Status, response.Body ?? "", response.ContentType);
            return;
        }

        await using (stream)
        {
            context.Response.StatusCode = (int)response.Status;
            context.Response.ContentType = response.ContentType;
            await context.Response.StartAsync(context.RequestAborted);
            // A quiet watch must still deliver its headers: clients treat them as the watch opening.
            await context.Response.Body.FlushAsync(context.RequestAborted);
            var buffer = new byte[16 * 1024];
            try
            {
                int read;
                while ((read = await stream.ReadAsync(buffer, context.RequestAborted)) > 0)
                {
                    await context.Response.Body.WriteAsync(buffer.AsMemory(0, read), context.RequestAborted);
                    await context.Response.Body.FlushAsync(context.RequestAborted);
                }
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
            {
            }
        }
    }

    private static async Task WriteAsync(
        HttpContext context,
        HttpStatusCode status,
        string body,
        string contentType = "application/json")
    {
        context.Response.StatusCode = (int)status;
        context.Response.ContentType = contentType;
        await context.Response.WriteAsync(body, context.RequestAborted);
    }

    private static (X509Certificate2 Authority, X509Certificate2 Certificate) CreateCertificates()
    {
        var now = DateTimeOffset.UtcNow;
        using var authorityKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var authorityRequest = new CertificateRequest("CN=fake-kubernetes-ca", authorityKey, HashAlgorithmName.SHA256);
        authorityRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        authorityRequest.CertificateExtensions.Add(
            new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        authorityRequest.CertificateExtensions.Add(
            new X509SubjectKeyIdentifierExtension(authorityRequest.PublicKey, false));
        using var authority = authorityRequest.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));

        using var serverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var serverRequest = new CertificateRequest("CN=fake-kubernetes", serverKey, HashAlgorithmName.SHA256);
        serverRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        serverRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        serverRequest.CertificateExtensions.Add(
            new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        names.AddDnsName("localhost");
        serverRequest.CertificateExtensions.Add(names.Build());
        serverRequest.CertificateExtensions.Add(
            X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));
        using var issued = serverRequest.Create(
            authority,
            now.AddMinutes(-5),
            now.AddDays(1),
            RandomNumberGenerator.GetBytes(16));
        using var withKey = issued.CopyWithPrivateKey(serverKey);
        // Kestrel on Linux needs a certificate whose key can be exported to the TLS stack.
        var certificate = X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
        return (X509CertificateLoader.LoadCertificate(authority.RawData), certificate);
    }
}
