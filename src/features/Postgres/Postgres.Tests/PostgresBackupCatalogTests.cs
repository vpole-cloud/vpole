// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;
using Pole.Features.Backups.Contracts;
using Pole.Features.DeploymentTargets.Contracts;
using Pole.Features.Postgres.Application.Backups;
using Xunit;

namespace Pole.Features.Postgres.Tests;

public sealed class PostgresBackupCatalogTests
{
    private const string TargetId = "507f1f77bcf86cd799439016";
    private const string StorageAddress = "192.0.2.10";
    private const int StoragePort = 9000;

    private readonly ConcurrentQueue<string> _dialed = new();
    private readonly ConcurrentQueue<string> _warnings = new();

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    [InlineData("[::ffff:127.0.0.1]")]
    [InlineData("2130706433")]
    public async Task Loopback_gets_no_connection_even_when_it_is_listed(string host)
    {
        await using var storage = new StorageStub(_ => StorageStub.Page());
        var subject = Subject(
            Listed(["127.0.0.0/8"], storage.Port),
            (name, ct) => Dns.GetHostAddressesAsync(name, ct),
            BackupStorageConnection.dial);

        var outcome = await subject.ReadAsync(Request($"http://{host}:{storage.Port}"), CancellationToken.None);

        Assert.IsType<BackupCatalogUnavailable>(outcome.Value);
        Assert.Equal(0, storage.Connections);
        Assert.Contains(_warnings, warning => warning.Contains("archive-1") && warning.Contains("backup-storage"));
    }

    [Fact]
    public async Task Listed_private_address_is_read()
    {
        await using var storage = new StorageStub(CopyOrPage);
        var subject = Subject(Listed([$"{StorageAddress}/32"]), Resolver(StorageAddress), DialTo(storage));

        var outcome = await subject.ReadAsync(Request(), CancellationToken.None);

        var copy = Assert.Single(Assert.IsType<BackupCatalogContents>(outcome.Value).Entries);
        Assert.Equal("20261112T091100", copy.BackupId);
        Assert.All(_dialed, address => Assert.Equal($"{StorageAddress}:{StoragePort}", address));
        Assert.Empty(_warnings);
    }

    [Theory]
    [InlineData("192.0.2.11", StoragePort)]
    [InlineData(StorageAddress, StoragePort + 1)]
    public async Task Private_address_or_port_that_is_not_listed_gets_no_connection(string address, int port)
    {
        await using var storage = new StorageStub(_ => StorageStub.Page());
        var subject = Subject(Listed([$"{StorageAddress}/32"]), Resolver(address), DialTo(storage));

        var outcome = await subject.ReadAsync(Request($"http://objects.test:{port}"), CancellationToken.None);

        Assert.IsType<BackupCatalogUnavailable>(outcome.Value);
        Assert.Empty(_dialed);
    }

    [Fact]
    public async Task Pod_destination_does_not_open_an_address()
    {
        await using var storage = new StorageStub(_ => StorageStub.Page());
        var subject = Subject(
            new DeploymentTargetPodNetworkDestinationDto(
                "storage",
                ImmutableDictionary<string, string>.Empty.Add("app", "s3"),
                [StoragePort]),
            Resolver(StorageAddress),
            DialTo(storage));

        var outcome = await subject.ReadAsync(Request(), CancellationToken.None);

        Assert.IsType<BackupCatalogUnavailable>(outcome.Value);
        Assert.Empty(_dialed);
    }

    [Fact]
    public async Task Only_the_allowed_addresses_of_a_name_are_used()
    {
        await using var storage = new StorageStub(_ => StorageStub.Page());
        var subject = Subject(
            Listed([$"{StorageAddress}/32"]),
            Resolver("127.0.0.1", StorageAddress, "169.254.169.254"),
            DialTo(storage));

        var outcome = await subject.ReadAsync(Request(), CancellationToken.None);

        Assert.IsType<BackupCatalogContents>(outcome.Value);
        Assert.Equal([$"{StorageAddress}:{StoragePort}"], _dialed);
    }

    [Fact]
    public async Task Name_that_changes_its_address_is_checked_for_every_connection()
    {
        // The stub closes the connection after each answer, so the metadata of the copy needs a new one.
        await using var storage = new StorageStub(CopyOrPage);
        var lookups = 0;
        var subject = Subject(
            Listed([$"{StorageAddress}/32"]),
            (_, _) => Task.FromResult<IPAddress[]>(
                [IPAddress.Parse(Interlocked.Increment(ref lookups) == 1 ? StorageAddress : "127.0.0.1")]),
            DialTo(storage));

        var outcome = await subject.ReadAsync(Request(), CancellationToken.None);

        Assert.IsType<BackupCatalogUnavailable>(outcome.Value);
        Assert.True(lookups > 1);
        Assert.Equal([$"{StorageAddress}:{StoragePort}"], _dialed);
    }

    [Theory]
    [InlineData(StorageAddress, true)]
    [InlineData("127.0.0.1", false)]
    public async Task Retry_with_another_region_is_checked_too(string retryAddress, bool allowed)
    {
        // The storage SDK keeps the body of an error only when it cannot read all of it, so this one ends too early.
        await using var storage = new StorageStub(request => request.Contains("/eu-central-1/s3/")
            ? StorageStub.Page()
            : "HTTP/1.1 400 Bad Request\r\nContent-Type: application/xml\r\nContent-Length: 500\r\n\r\n" +
            "<Error><Code>AuthorizationHeaderMalformed</Code><Region>eu-central-1</Region></Error>");
        var subject = Subject(
            Listed([$"{StorageAddress}/32"]),
            (_, _) => Task.FromResult<IPAddress[]>(
                [IPAddress.Parse(storage.Connections == 0 ? StorageAddress : retryAddress)]),
            DialTo(storage));

        var outcome = await subject.ReadAsync(Request(), CancellationToken.None);

        Assert.IsType(allowed ? typeof(BackupCatalogContents) : typeof(BackupCatalogUnavailable), outcome.Value);
        Assert.Equal(allowed ? 2 : 1, _dialed.Count);
        Assert.Equal(_dialed.Count, storage.Connections);
    }

    [Theory]
    [InlineData("192.0.2.20", true)]
    [InlineData("192.0.2.99", false)]
    public async Task Redirect_is_checked_too(string redirectAddress, bool allowed)
    {
        // The storage SDK follows a redirect only to a name of this form.
        const string movedHost = "s3.eu-central-1.objects.test";
        await using var storage = new StorageStub(request => request.Contains($"Host: {movedHost}")
            ? StorageStub.Page()
            : StorageStub.Answer(
                "307 Temporary Redirect",
                "",
                $"Location: http://{movedHost}:{StoragePort}/bucket\r\n"));
        var subject = Subject(
            Listed([$"{StorageAddress}/32", "192.0.2.20/32"]),
            (host, _) => Task.FromResult<IPAddress[]>(
                [IPAddress.Parse(host == movedHost ? redirectAddress : StorageAddress)]),
            DialTo(storage));

        var outcome = await subject.ReadAsync(Request(), CancellationToken.None);

        Assert.IsType(allowed ? typeof(BackupCatalogContents) : typeof(BackupCatalogUnavailable), outcome.Value);
        string[] first = [$"{StorageAddress}:{StoragePort}"];
        Assert.Equal(allowed ? [.. first, $"{redirectAddress}:{StoragePort}"] : first, _dialed);
        Assert.Equal(_dialed.Count, storage.Connections);
    }

    [Fact]
    public async Task Bucket_name_does_not_start_a_storage_session()
    {
        var sessions = 0;
        await using var storage = new StorageStub(request =>
        {
            if (request.Contains("?session"))
                Interlocked.Increment(ref sessions);
            return StorageStub.Page();
        });
        var subject = Subject(Listed([$"{StorageAddress}/32"]), Resolver(StorageAddress), DialTo(storage));

        var outcome = await subject.ReadAsync(
            Request("http://s3.region.objects.test:9000", "copies--x-s3"),
            CancellationToken.None);

        Assert.IsType<BackupCatalogContents>(outcome.Value);
        Assert.Equal(0, sessions);
    }

    [Fact]
    public async Task Unknown_host_has_the_same_answer_as_an_address_that_is_not_allowed()
    {
        var subject = Subject(
            Listed([$"{StorageAddress}/32"]),
            (_, _) => throw new SocketException((int)SocketError.HostNotFound),
            BackupStorageConnection.dial);

        var outcome = await subject.ReadAsync(Request(), CancellationToken.None);

        Assert.IsType<BackupCatalogUnavailable>(outcome.Value);
    }

    [Fact]
    public void Connections_do_not_use_a_proxy()
    {
        using var handler = BackupStorageConnection.createHandler(null!, null!, null!, null!);
        Assert.False(handler.UseProxy);
        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public async Task Next_address_is_tried_when_the_first_one_refuses()
    {
        await using var storage = new StorageStub(_ => StorageStub.Page());
        await using var stream = await BackupStorageConnection.dial(
            [IPAddress.Parse("127.0.0.2"), IPAddress.Loopback],
            storage.Port,
            CancellationToken.None);
        Assert.True(stream.CanWrite);
    }

    private static string CopyOrPage(string request) => request.Contains("backup.info")
        ? StorageStub.Answer("200 OK", "status=DONE\nend_time=2026-11-12 18:30:00+02:00\n")
        : StorageStub.Page("nested/prefix/origin/base/20261112T091100/");

    private static ListBackupCatalogRequest Request(
        string endpoint = "http://objects.test:9000",
        string bucket = "bucket") => new(
        TargetId,
        new BackupArchiveLocation(
            "archive-1",
            "origin",
            new BackupObjectStorageLocation(endpoint, bucket, "nested/prefix")),
        new BackupCatalogCredentials("access", "secret"));

    private static DeploymentTargetCidrNetworkDestinationDto Listed(
        ImmutableList<string> cidrs,
        int port = StoragePort) => new(cidrs, [port]);

    private static ResolveBackupStorageHost Resolver(params string[] addresses) => (_, _) =>
        Task.FromResult(addresses.Select(IPAddress.Parse).ToArray());

    /// <summary>Records the address that vPole chose and connects to the stub in its place.</summary>
    private DialBackupStorage DialTo(StorageStub storage) => (
        addresses, port,
        ct) =>
    {
        _dialed.Enqueue($"{Assert.Single(addresses)}:{port}");
        return BackupStorageConnection.dial([IPAddress.Loopback], storage.Port, ct);
    };

    private PostgresBackupCatalog Subject(
        DeploymentTargetNetworkDestinationDto listed,
        ResolveBackupStorageHost resolve,
        DialBackupStorage dial)
    {
        LookupDeploymentTarget find = (id, _) =>
        {
            Assert.Equal(TargetId, id);
            return Task.FromResult<LookupDeploymentTargetOutcome>(Target(listed));
        };
        return new PostgresBackupCatalog(find, resolve, dial, new WarningLog(_warnings));
    }

    private static DeploymentTargetLookupDto Target(DeploymentTargetNetworkDestinationDto listed) => new(
        TargetId,
        "Target",
        "cluster",
        "InCluster",
        ConnectionVersion: 1,
        new DeploymentTargetWorkloadConfigurationLookupDto(
            Revision: 1,
            Ingress: null,
            new DeploymentTargetNetworkSourcesDto(ImmutableDictionary<string, DeploymentTargetNetworkSourceDto>.Empty),
            new DeploymentTargetNetworkDestinationsDto(
                ImmutableDictionary<string, DeploymentTargetNetworkDestinationDto>.Empty.Add(
                    DeploymentTargetNetworkDestinationsDto.BackupStorageName,
                    listed))),
        Revision: 1,
        Enabled: true,
        AcceptsWorkloads: true,
        DeletionRequested: false,
        HealthStatus: "Healthy",
        TechnicalName: "test-target",
        NetworkPolicy: new DeploymentTargetNetworkPolicyDto(
            NetworkPolicyEnforcementStatus.Supported,
            NetworkPolicyReadiness.EnforcementAttested,
            NetworkPolicyReason.OperatorAttestedSupported,
            DateTime.UnixEpoch,
            NetworkPolicyEvidenceSource.OperatorAttestation,
            OverrideEnabled: false,
            EnforcedFromPodStart: false));

    private sealed class WarningLog(
        ConcurrentQueue<string> warnings
    ) : ILogger<PostgresBackupCatalog>
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter) => warnings.Enqueue(formatter(state, exception));
    }

    /// <summary>Object storage on a real loopback port. It answers one request per connection.</summary>
    private sealed class StorageStub : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, port: 0);
        private readonly Func<string, string> _answer;
        private readonly Task _serving;
        private int _connections;

        public StorageStub(Func<string, string> answer)
        {
            _answer = answer;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _serving = ServeAsync();
        }

        public int Port { get; }
        public int Connections => Volatile.Read(ref _connections) + (_listener.Pending() ? 1 : 0);

        public static string Answer(
            string status,
            string body,
            string headers = "") =>
            $"HTTP/1.1 {status}\r\n{headers}Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\nConnection: close\r\n\r\n{body}";

        public static string Page(string? folder = null) => Answer(
            "200 OK",
            "<ListBucketResult><IsTruncated>false</IsTruncated>" +
            (folder is null ? "" : $"<CommonPrefixes><Prefix>{folder}</Prefix></CommonPrefixes>") +
            "</ListBucketResult>",
            "Content-Type: application/xml\r\n");

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _serving;
        }

        private async Task ServeAsync()
        {
            while (true)
                try
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    Interlocked.Increment(ref _connections);
                    await using var stream = client.GetStream();
                    var request = new StringBuilder();
                    var buffer = new byte[4096];
                    while (!request.ToString().Contains("\r\n\r\n") &&
                           await stream.ReadAsync(buffer) is var read and > 0)
                        request.Append(Encoding.ASCII.GetString(buffer, 0, read));
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(_answer(request.ToString())));
                }
                catch (Exception error) when (error is SocketException or ObjectDisposedException
                                                  or InvalidOperationException)
                {
                    return;
                }
                catch (IOException)
                {
                    // The client closed this connection; the next one is served as usual.
                }
        }
    }
}
