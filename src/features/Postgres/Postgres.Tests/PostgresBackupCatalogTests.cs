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
    [InlineData("http://objects.test:9000", 2)]
    // The host name shows the region, so the first request is signed for it.
    [InlineData("http://s3.eu-central-1.objects.test:9000", 1)]
    public async Task Region_that_the_storage_names_is_used(string endpoint, int requests)
    {
        await using var storage = new StorageStub(request => request.Contains("/eu-central-1/s3/")
            ? StorageStub.Page()
            : StorageStub.WrongRegion("<Region>eu-central-1</Region>"));
        var subject = Subject(Listed([$"{StorageAddress}/32"]), Resolver(StorageAddress), DialTo(storage));

        var outcome = await subject.ReadAsync(Request(endpoint), CancellationToken.None);

        Assert.IsType<BackupCatalogContents>(outcome.Value);
        Assert.Equal(requests, storage.Connections);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<Region/>")]
    [InlineData("<Region>us-east-1</Region>")]
    [InlineData("<Region>EU central</Region>")]
    [InlineData("<Region>eu-central-1/s3</Region>")]
    [InlineData("<Region>eu-central-1\n</Region>")]
    [InlineData("<Region>&region;</Region>")]
    [InlineData("<Region>-eu-central-1</Region>")]
    [InlineData("<Region>eu-central-1-</Region>")]
    [InlineData("<Region>aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa</Region>")]
    [InlineData("<Region>eu-central-1</Region>", "AccessDenied")]
    public async Task Region_that_cannot_be_used_causes_no_second_request(
        string region,
        string code = "AuthorizationHeaderMalformed")
    {
        await using var storage = new StorageStub(_ => StorageStub.WrongRegion(region, code));
        var subject = Subject(Listed([$"{StorageAddress}/32"]), Resolver(StorageAddress), DialTo(storage));

        var outcome = await subject.ReadAsync(Request(), CancellationToken.None);

        Assert.IsType<BackupCatalogUnavailable>(outcome.Value);
        Assert.Equal(1, storage.Connections);
    }

    [Fact]
    public async Task Storage_that_names_another_region_again_gets_no_third_request()
    {
        await using var storage = new StorageStub(request => StorageStub.WrongRegion(
            request.Contains("/eu-central-1/s3/") ? "<Region>eu-west-1</Region>" : "<Region>eu-central-1</Region>"));
        var subject = Subject(Listed([$"{StorageAddress}/32"]), Resolver(StorageAddress), DialTo(storage));

        var outcome = await subject.ReadAsync(Request(), CancellationToken.None);

        Assert.IsType<BackupCatalogUnavailable>(outcome.Value);
        Assert.Equal(2, storage.Connections);
    }

    [Theory]
    [InlineData(StorageAddress, true)]
    [InlineData("127.0.0.1", false)]
    public async Task Retry_with_another_region_is_checked_too(string retryAddress, bool allowed)
    {
        await using var storage = new StorageStub(request => request.Contains("/eu-central-1/s3/")
            ? StorageStub.Page()
            : StorageStub.WrongRegion("<Region>eu-central-1</Region>"));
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task List_over_the_size_limit_is_not_read(bool withLength)
    {
        var body = "<ListBucketResult>" + new string(' ', 8 * 1024 * 1024) + "</ListBucketResult>";
        await AssertUnreadable(
            withLength
                ? StorageStub.Answer("200 OK", body, "Content-Type: application/xml\r\n")
                : $"HTTP/1.1 200 OK\r\nContent-Type: application/xml\r\nConnection: close\r\n\r\n{body}");
    }

    [Fact]
    public async Task List_with_deep_elements_is_not_read() => await AssertUnreadable(
        StorageStub.List(string.Concat(Enumerable.Repeat("<a>", 20)) + string.Concat(Enumerable.Repeat("</a>", 20))));

    [Fact]
    public async Task List_with_many_attributes_is_not_read() => await AssertUnreadable(
        StorageStub.List($"<a {string.Join(' ', Enumerable.Range(0, 20).Select(n => $"b{n}=\"\""))}>x</a>"));

    [Fact]
    public async Task List_with_a_long_element_is_not_read() => await AssertUnreadable(
        StorageStub.List($"<a b=\"{new string('x', 100_000)}\">x</a>"));

    [Theory]
    [InlineData("<{0}>x</{0}>")]
    [InlineData("<a {0}=\"\">x</a>")]
    public async Task List_with_a_long_name_is_not_read(string element) => await AssertUnreadable(
        StorageStub.List(string.Format(element, new string('n', 300))));

    [Fact]
    public async Task List_that_is_not_xml_is_not_read() => await AssertUnreadable(
        StorageStub.Answer("200 OK", "<html><p></html>"));

    [Theory]
    [InlineData("<IsTruncated>maybe</IsTruncated>")]
    [InlineData("<CommonPrefixes/>")]
    [InlineData("<KeyCount>99999999999</KeyCount>")]
    public async Task List_that_the_storage_sdk_cannot_use_is_unreadable(string content) =>
        await AssertUnreadable(StorageStub.List(content));

    [Fact]
    public async Task Long_token_of_the_next_page_is_not_sent_back() => await AssertUnreadable(
        StorageStub.List(
            $"<IsTruncated>true</IsTruncated><NextContinuationToken>{new string('t', 10_000)}</NextContinuationToken>"));

    [Theory]
    [InlineData("403 Forbidden", typeof(BackupCatalogAccessDenied))]
    [InlineData("400 Bad Request", typeof(BackupCatalogUnavailable))]
    public async Task Error_over_the_limits_keeps_the_meaning_of_its_status(string status, Type expected)
    {
        const string code = "<Code>AuthorizationHeaderMalformed</Code><Region>eu-central-1</Region>";
        string[] bodies =
        [
            $"<Error>{code}{new string(' ', 8 * 1024 * 1024)}</Error>",
            $"<Error>{code}{string.Concat(Enumerable.Repeat("<a>", 100_000))}"
        ];
        foreach (var body in bodies)
        {
            await using var storage = new StorageStub(_ => StorageStub.Answer(
                status,
                body,
                "Content-Type: application/xml\r\n"));
            var subject = Subject(Listed([$"{StorageAddress}/32"]), Resolver(StorageAddress), DialTo(storage));

            var outcome = await subject.ReadAsync(Request(), CancellationToken.None);

            Assert.IsType(expected, outcome.Value);
            Assert.Equal(1, storage.Connections);
        }
    }

    [Fact]
    public async Task Full_page_with_the_longest_names_is_accepted()
    {
        // A key of object storage has at most 1024 bytes.
        const string end = "/origin/base/20261112T091100/";
        var prefix = new string('p', 1024 - end.Length - "backup.info".Length);
        await using var storage = new StorageStub(request => request.Contains("backup.info")
            ? StorageStub.Answer("403 Forbidden", "")
            : StorageStub.Page([.. Enumerable.Repeat(prefix + end, 1000)]));
        var subject = Subject(Listed([$"{StorageAddress}/32"]), Resolver(StorageAddress), DialTo(storage));

        var outcome = await subject.ReadAsync(Request(prefix: prefix), CancellationToken.None);

        // The answer to the first copy ends the read, so the page itself was accepted.
        Assert.IsType<BackupCatalogAccessDenied>(outcome.Value);
        Assert.Equal(2, storage.Connections);
    }

    [Fact]
    public async Task Catalog_with_too_many_copies_is_not_read()
    {
        var folders = Enumerable.Repeat("nested/prefix/origin/base/20261112T091100/", 10_001).ToArray();
        await using var storage = new StorageStub(_ => StorageStub.Page(folders));
        var subject = Subject(Listed([$"{StorageAddress}/32"]), Resolver(StorageAddress), DialTo(storage));

        var outcome = await subject.ReadAsync(Request(), CancellationToken.None);

        Assert.IsType<BackupCatalogUnreadable>(outcome.Value);
        Assert.Equal(1, storage.Connections);
    }

    [Fact]
    public async Task Catalog_without_a_last_page_is_not_read()
    {
        var pages = 0;
        await using var storage = new StorageStub(_ => StorageStub.List(
            "<IsTruncated>true</IsTruncated>" +
            $"<NextContinuationToken>{Interlocked.Increment(ref pages)}</NextContinuationToken>"));
        var subject = Subject(Listed([$"{StorageAddress}/32"]), Resolver(StorageAddress), DialTo(storage));

        var outcome = await subject.ReadAsync(Request(), CancellationToken.None);

        Assert.IsType<BackupCatalogUnreadable>(outcome.Value);
        Assert.Equal(100, pages);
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

    private async Task AssertUnreadable(string answer)
    {
        await using var storage = new StorageStub(_ => answer);
        var subject = Subject(Listed([$"{StorageAddress}/32"]), Resolver(StorageAddress), DialTo(storage));

        var outcome = await subject.ReadAsync(Request(), CancellationToken.None);

        Assert.IsType<BackupCatalogUnreadable>(outcome.Value);
        Assert.Equal(1, storage.Connections);
    }

    private static string CopyOrPage(string request) => request.Contains("backup.info")
        ? StorageStub.Answer("200 OK", "status=DONE\nend_time=2026-11-12 18:30:00+02:00\n")
        : StorageStub.Page("nested/prefix/origin/base/20261112T091100/");

    private static ListBackupCatalogRequest Request(
        string endpoint = "http://objects.test:9000",
        string bucket = "bucket",
        string prefix = "nested/prefix") => new(
        TargetId,
        new BackupArchiveLocation("archive-1", "origin", new BackupObjectStorageLocation(endpoint, bucket, prefix)),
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

        public static string List(string content) => Answer(
            "200 OK",
            $"<ListBucketResult>{content}</ListBucketResult>",
            "Content-Type: application/xml\r\n");

        public static string WrongRegion(string region, string code = "AuthorizationHeaderMalformed") => Answer(
            "400 Bad Request",
            $"<Error><Code>{code}</Code>{region}</Error>",
            "Content-Type: application/xml\r\n");

        public static string Page(params string[] folders) => List(
            "<IsTruncated>false</IsTruncated>" + string.Concat(
                folders.Select(folder => $"<CommonPrefixes><Prefix>{folder}</Prefix></CommonPrefixes>")));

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
