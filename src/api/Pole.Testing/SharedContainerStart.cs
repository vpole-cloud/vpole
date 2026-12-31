// Copyright (C) 2026 Victor Shnaider and vPole contributors
// SPDX-License-Identifier: AGPL-3.0-only

using System.Runtime.ExceptionServices;
using DotNet.Testcontainers.Containers;

namespace Pole.Testing;

/// <summary>
///     Starts one container that all tests of a job share. A server error of the runtime is tried again, up to
///     <see cref="MaximumAttempts" /> times in a round, and one failed round does not decide about the whole job: the next
///     caller starts another one, up to <see cref="MaximumRounds" />. The phase journal has every failed attempt, also when a
///     later one succeeds, so a repeat never hides a failure.
/// </summary>
public sealed class SharedContainerStart(
    string name,
    Func<IContainer> build,
    SharedContainerStartOptions? options = null
) : IAsyncDisposable
{
    public const int MaximumAttempts = 3;
    public const int MaximumRounds = 2;
    private readonly CancellationTokenSource _disposal = new();
    private readonly Lock _lock = new();
    private readonly SharedContainerStartOptions _options = options ?? new SharedContainerStartOptions();
    private int _attempt;
    private TestPhaseJournal? _journal;
    private ExceptionDispatchInfo? _removalFailure;
    private int _rounds;
    private Task<IContainer>? _start;

    /// <param name="cancellationToken">Ends only this wait. The start goes on for the other tests.</param>
    public Task<IContainer> GetAsync(CancellationToken cancellationToken)
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposal.IsCancellationRequested, this);
            // After a container that could not be removed, another round would add one more.
            if (_start is null || (_start.IsCompleted && !_start.IsCompletedSuccessfully && _rounds < MaximumRounds &&
                    _removalFailure is null))
            {
                _rounds++;
                _start = Task.Run(StartRoundAsync, CancellationToken.None);
            }

            return _start.WaitAsync(cancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task<IContainer>? start;
        lock (_lock)
        {
            if (_disposal.IsCancellationRequested)
                return;
            _disposal.Cancel();
            start = _start;
        }

        if (start is not null)
            await ((Task)start).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _disposal.Dispose();
        // The library ignores another disposal of the same container, so the first error is the only report of one that stays.
        _removalFailure?.Throw();
        if (start is { IsCompletedSuccessfully: true })
            await (await start).DisposeAsync();
    }

    private async Task<IContainer> StartRoundAsync()
    {
        using var timing = _options.MeasureRound?.Invoke();
        _journal ??= new TestPhaseJournal(name, _options.EvidenceDirectory);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(_disposal.Token);
        limit.CancelAfter(_options.RoundLimit);
        for (var attempt = 1;; attempt++)
        {
            _attempt++;
            _journal.Record(TestPhase.ContainerStarting, attempt: _attempt);
            var container = build();
            try
            {
                await container.StartAsync(limit.Token);
                _journal.Record(TestPhase.ContainerStarted, attempt: _attempt);
                return container;
            }
            catch (Exception exception)
            {
                _journal.Record(
                    TestPhase.ContainerAttemptFailed,
                    status: ContainerStartFailure.Status(exception),
                    attempt: _attempt,
                    step: ContainerStartFailure.Step(exception),
                    cause: ContainerStartFailure.Cause(exception));
                var removed = await TryRemoveAsync(container);
                if (exception is OperationCanceledException && limit.IsCancellationRequested &&
                    !_disposal.IsCancellationRequested)
                    throw new TimeoutException($"The container did not start within {_options.RoundLimit}.", exception);
                if (!removed || attempt == MaximumAttempts || !ContainerStartFailure.IsServerError(exception) ||
                    !await PauseAsync(attempt * _options.Pause, limit.Token))
                    throw;
            }
        }
    }

    /// <returns>False when the time of the round is over, so that the caller reports why the start failed.</returns>
    private static async Task<bool> PauseAsync(TimeSpan pause, CancellationToken cancellationToken)
    {
        await Task.Delay(pause, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return !cancellationToken.IsCancellationRequested;
    }

    /// <summary>The runtime keeps a container that failed to start. The disposal of the job reports it when this fails.</summary>
    private async Task<bool> TryRemoveAsync(IContainer container)
    {
        try
        {
            await container.DisposeAsync();
            return true;
        }
        catch (Exception exception)
        {
            // This must not replace the reason why the start failed.
            _removalFailure = ExceptionDispatchInfo.Capture(exception);
            Console.WriteLine(
                $"[Pole.Testing] Container start: the failed container could not be removed ({exception.GetType().Name}).");
            return false;
        }
    }
}

public sealed record SharedContainerStartOptions
{
    /// <summary>
    ///     The time of all attempts of a round together. A good first start loads the image, about 40 seconds in CI. The
    ///     library offers no limit for the removal of a failed container, so that can take longer.
    /// </summary>
    public TimeSpan RoundLimit { get; init; } = TimeSpan.FromMinutes(3);

    /// <summary>The pause after the first failed attempt. It is twice as long after the second one.</summary>
    public TimeSpan Pause { get; init; } = TimeSpan.FromSeconds(2);

    public string? EvidenceDirectory { get; init; }
    public Func<IDisposable>? MeasureRound { get; init; }
}
