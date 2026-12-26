// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Pole.Testing.Kubernetes;

/// <summary>An open watch: a newline-delimited stream of watch events for one resource type.</summary>
internal sealed class FakeKubernetesWatch(
    FakeKubernetesResourceType type,
    string? watchedNamespace,
    Func<JsonObject, bool> labels,
    Func<JsonObject, bool> fields,
    bool bookmarks,
    Action<FakeKubernetesWatch> closed
) : Stream
{
    private readonly Channel<byte[]> _chunks = Channel.CreateUnbounded<byte[]>();
    private byte[]? _current;
    private int _position;
    private int _disposed;

    public FakeKubernetesResourceType Type => type;
    public bool Bookmarks => bookmarks;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public bool Matches(JsonObject item) =>
        (watchedNamespace is null || item["metadata"]?["namespace"]?.GetValue<string>() == watchedNamespace) &&
        labels(item) && fields(item);

    /// <summary>Sends an event as the watch cache would, translating selector transitions.</summary>
    public void Publish(
        string eventType,
        JsonObject current,
        JsonObject? previous)
    {
        var now = Matches(current);
        var before = previous is not null && Matches(previous);
        var translated = (eventType, now, before) switch
        {
            ("MODIFIED", true, false) => "ADDED",
            ("MODIFIED", false, true) => "DELETED",
            ("MODIFIED", false, false) => null,
            (_, true, _) => eventType,
            _ => null,
        };
        if (translated is not null)
            Send(translated, current);
    }

    public void Send(string eventType, JsonNode item)
    {
        var frame = new JsonObject { ["type"] = eventType, ["object"] = item.DeepClone() };
        _chunks.Writer.TryWrite(Encoding.UTF8.GetBytes(frame.ToJsonString() + "\n"));
    }

    public void Complete() => _chunks.Writer.TryComplete();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (_current is null || _position == _current.Length)
        {
            if (!await _chunks.Reader.WaitToReadAsync(cancellationToken))
                return 0;
            if (!_chunks.Reader.TryRead(out _current))
                continue;
            _position = 0;
        }

        var length = Math.Min(buffer.Length, _current.Length - _position);
        _current.AsMemory(_position, length).CopyTo(buffer);
        _position += length;
        return length;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(
        byte[] buffer,
        int offset,
        int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            closed(this);
            Complete();
        }

        base.Dispose(disposing);
    }

    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(
        byte[] buffer,
        int offset,
        int count) => throw new NotSupportedException();
}
