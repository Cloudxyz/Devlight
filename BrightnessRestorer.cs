using System.Diagnostics;

namespace Devlight;

// One worker and one replaceable pending request, shared by automatic and manual actions.
internal sealed class BrightnessRestorer
{
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(5),
         TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(60)];
    private static readonly TimeSpan AvailabilityInterval = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan EventRetryCooldown = TimeSpan.FromSeconds(2);
    private readonly object _sync = new();
    private readonly Func<AppSettings, CancellationToken, Task> _apply;
    private readonly Func<AppSettings, CancellationToken, Task>? _checkAvailability;
    private readonly TimeSpan[] _delays;
    private Task? _worker;
    private Request? _pending;
    private Request? _active;
    private CancellationTokenSource? _activeCancellation;
    private TaskCompletionSource<string>? _availabilityChanged;
    private bool _stopping;

    private sealed record Request(AppSettings Settings, string Trigger, TaskCompletionSource? Completion);

    internal BrightnessRestorer(Func<AppSettings, CancellationToken, Task> apply, TimeSpan[]? delays = null,
        Func<AppSettings, CancellationToken, Task>? checkAvailability = null)
    {
        _apply = apply;
        _delays = delays ?? RetryDelays;
        _checkAvailability = checkAvailability;
    }

    internal void Restore(AppSettings settings, string trigger = "startup") => Queue(new Request(settings, trigger, null));

    internal Task ApplyManualAsync(AppSettings settings)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Queue(new Request(settings, "manual apply", completion));
        return completion.Task;
    }

    private void Queue(Request request)
    {
        lock (_sync)
        {
            if (_stopping || !request.Settings.IsValid) { request.Completion?.TrySetCanceled(); return; }
            // Coalesce Windows event bursts into a single wake for the current target.
            if (request.Completion is null && (_pending ?? _active) is { } existing
                && SameTarget(existing.Settings, request.Settings))
            {
                if (_pending is null) _availabilityChanged?.TrySetResult(request.Trigger);
                return;
            }
            _pending?.Completion?.TrySetCanceled();
            _pending = request;
            _activeCancellation?.Cancel();
            _worker ??= Task.Run(PumpAsync);
        }
    }

    private static bool SameTarget(AppSettings left, AppSettings right) =>
        MonitorIdentity.Matches(left.MonitorIdentity!, right.MonitorIdentity!) && left.Brightness == right.Brightness;

    private async Task PumpAsync()
    {
        while (true)
        {
            Request request;
            CancellationTokenSource cancellation;
            lock (_sync)
            {
                if (_stopping || _pending is null) { _worker = null; return; }
                request = _pending;
                _pending = null;
                _active = request;
                cancellation = _activeCancellation = new CancellationTokenSource();
                _availabilityChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            try
            {
                await RecoverAsync(request, cancellation.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            { request.Completion?.TrySetCanceled(); }
            catch (Exception exception) { request.Completion?.TrySetException(exception); }
            finally
            {
                lock (_sync)
                {
                    _active = null;
                    _activeCancellation = null;
                    _availabilityChanged = null;
                    cancellation.Dispose();
                }
            }
        }
    }

    private async Task RecoverAsync(Request request, CancellationToken token)
    {
        var completion = request.Completion;
        string trigger = request.Trigger;
        int delayIndex = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (delayIndex == 0) RecoveryLog.Write($"Recovery started by {trigger}.");
            try
            {
                await _apply(request.Settings, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                completion?.TrySetResult();
                completion = null;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                completion?.TrySetException(exception);
                completion = null;
                delayIndex = Math.Min(delayIndex + 1, _delays.Length - 1);
                TimeSpan delay = _delays[delayIndex];
                RecoveryLog.Write($"Restore failed ({exception.GetType().Name}): {exception.Message} Retry in {delay.TotalSeconds:g}s.");
                long failedAt = Stopwatch.GetTimestamp();
                string? wake = await WaitForAvailabilityChangeAsync(delay, token).ConfigureAwait(false);
                if (wake is not null)
                {
                    // Hot-plug bursts can coincide with native failures. Keep a minimum retry interval.
                    var remaining = EventRetryCooldown - Stopwatch.GetElapsedTime(failedAt);
                    if (remaining > TimeSpan.Zero) await Task.Delay(remaining, token).ConfigureAwait(false);
                    RecoveryLog.Write($"Retry prompted by {wake}.");
                }
                ResetAvailabilitySignal();
                continue;
            }

            RecoveryLog.Write($"Restored brightness to {request.Settings.Brightness}%.");
            if (_checkAvailability is null) return;
            trigger = await WatchAvailabilityAsync(request.Settings, token).ConfigureAwait(false);
            ResetAvailabilitySignal();
            delayIndex = 0;
        }
    }

    private async Task<string> WatchAvailabilityAsync(AppSettings settings, CancellationToken token)
    {
        while (true)
        {
            string? wake = await WaitForAvailabilityChangeAsync(AvailabilityInterval, token).ConfigureAwait(false);
            if (wake is not null) return wake;

            try { await _checkAvailability!(settings, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception exception)
            {
                RecoveryLog.Write($"Availability check failed ({exception.GetType().Name}): {exception.Message}");
                return "availability check";
            }
        }
    }

    private async Task<string?> WaitForAvailabilityChangeAsync(TimeSpan delay, CancellationToken token)
    {
        try { return await _availabilityChanged!.Task.WaitAsync(delay, token).ConfigureAwait(false); }
        catch (TimeoutException) { return null; }
    }

    private void ResetAvailabilitySignal()
    {
        lock (_sync)
            _availabilityChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    internal Task StopAsync()
    {
        lock (_sync)
        {
            _stopping = true;
            _pending?.Completion?.TrySetCanceled();
            _pending = null;
            _activeCancellation?.Cancel();
            return _worker ?? Task.CompletedTask;
        }
    }
}
