// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

namespace Pole.Testing.Kubernetes;

/// <summary>A followed pod log: the current text, then an open stream until the pod goes away.</summary>
internal sealed class FakeKubernetesLogStream(
    string ns,
    string pod,
    byte[] text,
    Action<FakeKubernetesLogStream> closed
) : Stream
{
    private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _position;
    private int _disposed;

    public string Namespace => ns;
    public string Pod => pod;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    /// <summary>Ends the stream after the text already sent, as the kubelet does when the container stops.</summary>
    public void End() => _ended.TrySetResult();

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position < text.Length)
        {
            var count = Math.Min(buffer.Length, text.Length - _position);
            text.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        await _ended.Task.WaitAsync(cancellationToken);
        return 0;
    }

    public override Task<int> ReadAsync(
        byte[] buffer,
        int offset,
        int count,
        CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(
        byte[] buffer,
        int offset,
        int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(
        byte[] buffer,
        int offset,
        int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            End();
            closed(this);
        }

        base.Dispose(disposing);
    }
}
