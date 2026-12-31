// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Pole.Testing.Tests;

/// <summary>
///     The part of the Docker Engine API that Testcontainers needs to start a container, with a server error at one chosen
///     request. It also plays its cleanup helper, which answers on a port of its own.
/// </summary>
internal sealed class FakeContainerRuntime : IAsyncDisposable
{
    public const string Canary = "runtime-canary";
    private static readonly JsonSerializerOptions Json = new();
    private readonly WebApplication _app;
    private readonly ConcurrentDictionary<string, Container> _containers = new();
    private readonly TcpListener _helper = new(IPAddress.Loopback, 0);
    private readonly ConcurrentDictionary<string, bool> _images = new();
    private int _failures;

    private FakeContainerRuntime()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        _app = builder.Build();
        _app.Run(HandleAsync);
    }

    /// <summary>The request that fails, such as "helper create". The first word tells whose request it is.</summary>
    public string FailingRequest { get; init; } = "";

    public int Failures
    {
        init => _failures = value;
    }

    /// <summary>Docker removes a helper that failed to start, because it has the auto-remove option. This runtime cannot.</summary>
    public bool KeepsFailedHelper { get; init; }

    public string Endpoint => _app.Urls.Single().Replace("http://", "tcp://", StringComparison.Ordinal);
    public IEnumerable<string> ContainerImages => _containers.Values.Select(container => container.Image);

    public static async Task<FakeContainerRuntime> StartAsync(
        string failingRequest,
        int failures,
        bool keepsFailedHelper = false)
    {
        var runtime = new FakeContainerRuntime
        {
            FailingRequest = failingRequest,
            Failures = failures,
            KeepsFailedHelper = keepsFailedHelper,
        };
        runtime._helper.Start();
        _ = runtime.AnswerAsHelperAsync();
        await runtime._app.StartAsync();
        return runtime;
    }

    public async ValueTask DisposeAsync()
    {
        _helper.Stop();
        await _app.DisposeAsync();
    }

    private async Task HandleAsync(HttpContext context)
    {
        var path = context.Request.Path.Value!.Trim('/')
            .Split('/')
            .SkipWhile(part => part.StartsWith("v1.", StringComparison.Ordinal))
            .ToArray();
        switch (context.Request.Method, path)
        {
            case ("GET", ["info"]):
                await WriteAsync(
                    context,
                    new { ServerVersion = "1", IndexServerAddress = "https://index.docker.io/v1/" });
                return;
            case ("GET", ["version"]):
                if (!await FailsAsync(context, "helper version"))
                    await WriteAsync(context, new { ApiVersion = "1.44", Os = "linux" });
                return;
            case ("GET", ["images", .. var name, "json"]):
                var image = string.Join('/', name);
                if (await FailsAsync(context, $"{Owner(image)} lookup"))
                    return;
                if (_images.ContainsKey(image))
                    await WriteAsync(context, new { Id = "sha256:1" });
                else
                    await AnswerAsync(context, HttpStatusCode.NotFound, "no such image");
                return;
            case ("POST", ["images", "create"]):
                var pulled = context.Request.Query["fromImage"].ToString();
                if (await FailsAsync(context, $"{Owner(pulled)} pull"))
                    return;
                _images[pulled] = true;
                await WriteAsync(context, new { status = "done" });
                return;
            case ("POST", ["containers", "create"]):
                await CreateAsync(context);
                return;
            case (var method, ["containers", var id, .. var action]):
                if (!_containers.TryGetValue(id, out var container))
                    await AnswerAsync(context, HttpStatusCode.NotFound, "no such container");
                else
                    await HandleAsync(context, id, container, $"{method} {string.Join('/', action)}".TrimEnd());
                return;
            default:
                await AnswerAsync(
                    context,
                    HttpStatusCode.NotImplemented,
                    $"{context.Request.Method} {context.Request.Path}");
                return;
        }
    }

    private async Task CreateAsync(HttpContext context)
    {
        var body = (await JsonDocument.ParseAsync(context.Request.Body)).RootElement;
        var container = new Container(body.GetProperty("Image").GetString()!, context.Request.Query["name"].ToString());
        if (await FailsAsync(context, $"{Owner(container.Image)} create"))
            return;
        if (container.Name.Length > 0 && _containers.Values.Any(other => other.Name == container.Name))
        {
            await AnswerAsync(context, HttpStatusCode.Conflict, "the name is taken");
            return;
        }

        var id = Guid.NewGuid().ToString("N");
        _containers[id] = container;
        context.Response.StatusCode = StatusCodes.Status201Created;
        await WriteAsync(context, new { Id = id, Warnings = Array.Empty<string>() });
    }

    private async Task HandleAsync(
        HttpContext context,
        string id,
        Container container,
        string request)
    {
        switch (request)
        {
            case "GET json":
                var port = ((IPEndPoint)_helper.LocalEndpoint).Port.ToString();
                await WriteAsync(
                    context,
                    new
                    {
                        Id = id,
                        Name = "/" + container.Name,
                        Config = new { Tty = false },
                        Created = DateTime.UtcNow.AddMinutes(-1),
                        State = new
                        {
                            Status = container.Running ? "running" : "created", container.Running,
                            StartedAt = DateTime.UtcNow
                        },
                        NetworkSettings = new
                        {
                            Ports = new Dictionary<string, object>
                                { ["8080/tcp"] = new[] { new { HostIp = "0.0.0.0", HostPort = port } } },
                        },
                    });
                return;
            case "POST start":
                if (await FailsAsync(context, $"{Owner(container.Image)} start"))
                {
                    if (Owner(container.Image) == "helper" && !KeepsFailedHelper)
                        _containers.TryRemove(id, out _);
                    return;
                }

                container.Running = true;
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            case "POST stop":
                container.Running = false;
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            case "DELETE":
                if (await FailsAsync(context, $"{Owner(container.Image)} delete"))
                    return;
                _containers.TryRemove(id, out _);
                context.Response.StatusCode = StatusCodes.Status204NoContent;
                return;
            case "GET logs":
                // One frame of standard output: its number, three empty bytes, the length and the text.
                var text = Encoding.UTF8.GetBytes("Started\n");
                var frame = new byte[8 + text.Length];
                frame[0] = 1;
                BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4), text.Length);
                text.CopyTo(frame, 8);
                await context.Response.Body.WriteAsync(frame);
                return;
            default:
                await AnswerAsync(context, HttpStatusCode.NotImplemented, request);
                return;
        }
    }

    private async Task<bool> FailsAsync(HttpContext context, string request)
    {
        if (request != FailingRequest || Interlocked.Decrement(ref _failures) < 0)
            return false;
        await AnswerAsync(context, HttpStatusCode.InternalServerError, Canary);
        return true;
    }

    private static Task AnswerAsync(
        HttpContext context,
        HttpStatusCode status,
        string message)
    {
        context.Response.StatusCode = (int)status;
        return WriteAsync(context, new { message });
    }

    /// <summary>The Docker Engine API writes the names of most fields with a capital letter.</summary>
    private static Task WriteAsync(HttpContext context, object value) => context.Response.WriteAsJsonAsync(value, Json);

    private static string Owner(string image) =>
        image.Contains("ryuk", StringComparison.Ordinal) ? "helper" : "container";

    private async Task AnswerAsHelperAsync()
    {
        try
        {
            while (true)
            {
                var client = await _helper.AcceptTcpClientAsync();
                var stream = client.GetStream();
                _ = await stream.ReadAsync(new byte[1024]);
                await stream.WriteAsync("ACK\n"u8.ToArray());
            }
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException or IOException)
        {
            // The test ended.
        }
    }

    private sealed class Container(
        string image,
        string name
    )
    {
        public string Image { get; } = image;
        public string Name { get; } = name;
        public bool Running { get; set; }
    }
}
