using System.Globalization;

namespace DeskLink.Api;

// Client-supplied display text. Only the lease ID confers ownership.
public sealed record ForegroundTask(string Name, string Intent);

public interface IForegroundHost
{
    // May be probed concurrently. Do not wait on the guard thread.
    bool IsInputHeld() => false;
    // Return false only for a local press that raced hook installation.
    bool TryAcquire(long generation, ForegroundTask task);
    void OnTaskChanged(long generation, ForegroundTask task);
    // Post teardown without waiting for the UI thread. Called under the gate lock.
    void OnReleased(long generation);
}

public sealed class ForegroundGate(IForegroundHost? host = null, TimeProvider? timeProvider = null)
{
    internal sealed class Hold(long generation, int seconds)
    {
        internal readonly long Generation = generation;
        internal readonly string LeaseId = Settings.GenerateToken();
        internal readonly CancellationTokenSource Lifetime = new();
        internal readonly TaskCompletionSource Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long Started;
        internal TimeSpan Duration = TimeSpan.FromSeconds(seconds);
        internal ITimer? Timer;
        internal bool Expired;
        internal ForegroundTask? Banner;
        internal bool PressedDuringSetup;
        internal bool UpdatingBanner;
        internal Intervention? Pending;
        internal Takeover? EndedBy;
        internal Watch? Listener;
    }

    internal sealed record Takeover(string Reason, string? Comment = null);
    internal sealed class Watch
    {
        internal long Generation;
        internal readonly TaskCompletionSource<(string Event, Takeover? Takeover)> End =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    // Identity belongs to one decision on one hold. Late UI callbacks must
    // never answer a later dialog, even on the same generation.
    public sealed class Intervention
    {
        internal Intervention(string input) => Input = input;
        internal readonly string Input;
        internal readonly TaskCompletionSource Idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Ready => Idle.Task;
        public bool IsFinished => Done.Task.IsCompleted;
    }

    // Capture the tray user's full display language before resource fallback,
    // independently of the HTTP request thread and the client's Accept-Language.
    private readonly string language = CultureInfo.CurrentUICulture.Name is { Length: > 0 } tag ? tag : "und";
    private readonly TimeProvider clock = timeProvider ?? TimeProvider.System;
    private readonly Lock sync = new();
    private readonly SemaphoreSlim transition = new(1, 1);
    private Hold? held;
    // A canceled provider may still be running when a new hold starts.
    private CancellationTokenSource? operation;
    private string? preemptReason;
    private string? lastExpired;
    private long generation;
    private string? lastTakeoverReason;
    private long takeovers;

    // Capture before parsing the body. Only a new, unowned acquire may
    // wait across generations, and it must never undo a user takeover.
    internal readonly record struct Snapshot(Hold? Current, long Takeovers)
    {
        internal Hold? Owner(string? leaseId) => Current?.LeaseId == leaseId ? Current : null;
    }
    internal Snapshot Capture()
    {
        lock (sync)
        {
            RemainingLocked();
            return new(held, takeovers);
        }
    }

    private static int Seconds(TimeSpan duration) => (int)Math.Ceiling(duration.TotalSeconds);

    // The timer releases an idle lease. Every admission and result checks
    // monotonic time too, so a late callback cannot extend a lease.
    private TimeSpan RemainingLocked(long? now = null)
    {
        if (held is not { } current) return TimeSpan.Zero;
        if (current.Banner == null) return current.Duration; // installing hooks
        var left = current.Duration - clock.GetElapsedTime(current.Started, now ?? clock.GetTimestamp());
        if (left > TimeSpan.Zero) return left;
        current.Expired = true;
        lastExpired = current.LeaseId;
        EndLocked(current);
        return TimeSpan.Zero;
    }

    // ITimer has a maximum single due time. Recheck long leases in chunks
    // and re-arm early callbacks against the current deadline, including extensions.
    private static TimeSpan Due(TimeSpan duration) =>
        TimeSpan.FromMilliseconds(Math.Min(uint.MaxValue - 1d, Math.Ceiling(duration.TotalMilliseconds)));

    private void Tick(object? state)
    {
        lock (sync)
        {
            if (state is not Hold current || current != held) return;
            var left = RemainingLocked();
            if (left > TimeSpan.Zero) current.Timer!.Change(Due(left), Timeout.InfiniteTimeSpan);
        }
    }

    private void SetDuration(Hold current, long started, TimeSpan duration)
    {
        current.Started = started;
        current.Duration = duration;
        current.Timer ??= clock.CreateTimer(Tick, current, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        current.Timer.Change(Due(duration), Timeout.InfiniteTimeSpan);
    }

    public int BannerSeconds(long gen)
    {
        lock (sync) return held?.Generation == gen ? Seconds(RemainingLocked()) : 0;
    }

    internal int RemainingSeconds(string? leaseId)
    {
        lock (sync)
        {
            var left = RemainingLocked();
            return held?.LeaseId == leaseId ? Seconds(left) : 0;
        }
    }

    public Task<object> StatusAsync(CancellationToken cancel = default, string? leaseId = null)
    {
        cancel.ThrowIfCancellationRequested();
        lock (sync)
        {
            var left = RemainingLocked();
            bool active = held?.Banner != null;
            return Task.FromResult<object>(new
            {
                language,
                held = active, owned = active && held!.LeaseId == leaseId,
                remainingSeconds = active ? Seconds(left) : 0,
                preempted = preemptReason != null, reason = preemptReason
            });
        }
    }

    private static void ValidateSeconds(int seconds)
    {
        if (seconds <= 0) throw ApiError.Bad("seconds must be a positive integer.");
    }

    private Hold RequireOwner(string? leaseId, Snapshot? start = null)
    {
        if (start?.Current is { } old && old != held && old.LeaseId == leaseId)
            throw Ended(old);
        if (held == null)
        {
            if (leaseId != null && leaseId == lastExpired) throw Expired();
            if (preemptReason != null) throw Preempted(new(preemptReason));
            throw ApiError.Conflict("Call POST /v1/foreground/acquire first.", "foreground_not_held");
        }
        if (held.LeaseId != leaseId || held.Banner == null || (start.HasValue && start.Value.Current != held))
            throw InvalidLease();
        return held;
    }

    internal int Extend(string? leaseId, int seconds, CancellationToken cancel, Snapshot? start = null)
    {
        ValidateSeconds(seconds);
        lock (sync)
        {
            cancel.ThrowIfCancellationRequested();
            var now = clock.GetTimestamp();
            var remaining = RemainingLocked(now);
            var current = RequireOwner(leaseId, start);
            // Add to the exact deadline, never to the rounded display value.
            var left = remaining + TimeSpan.FromSeconds(seconds);
            if (left > TimeSpan.FromSeconds(int.MaxValue)) left = TimeSpan.FromSeconds(int.MaxValue);
            SetDuration(current, now, left);
            return Seconds(left);
        }
    }

    private void SignalIfIdle()
    {
        if (operation == null && held is { UpdatingBanner: false })
            held.Pending?.Idle.TrySetResult();
    }

    // Called synchronously by the hook. Close admission immediately. Let any
    // native command already submitted finish before exposing the dialog.
    public Intervention? Intervene(long gen, string input, bool pressed = false)
    {
        lock (sync)
        {
            RemainingLocked();
            if (held == null || held.Generation != gen || held.Pending != null) return null;
            // Until grant, pass all events through to Windows. Remember a press
            // even if it arrived after the final key scan so its release gets
            // through too. The grant checks this flag under the same lock.
            if (held.Banner == null)
            {
                held.PressedDuringSetup |= pressed;
                return null;
            }
            var decision = held.Pending = new Intervention(input);
            SignalIfIdle();
            return decision;
        }
    }

    public void Continue(Intervention decision)
    {
        lock (sync)
        {
            RemainingLocked();
            if (held?.Pending != decision || !decision.Ready.IsCompletedSuccessfully) return;
            held.Pending = null;
            decision.Done.TrySetResult();
        }
    }

    public void Deny(Intervention decision, string? comment = null) =>
        End(new(decision.Input, string.IsNullOrWhiteSpace(comment) ? null : comment.Trim()), decision: decision);

    internal readonly record struct Acquisition(string? LeaseId, int RemainingSeconds, bool InputHeld = false);

    internal async Task<Acquisition> AcquireAsync(
        ForegroundTask task, int seconds, Watch? watch, CancellationToken cancel,
        string? leaseId = null, bool tryOnly = false, Snapshot? start = null)
    {
        ValidateSeconds(seconds);
        var original = start ?? Capture();
        bool activate = leaseId == null;
        void CheckTakeover()
        {
            if (activate && original.Takeovers != takeovers)
                throw Preempted(new(lastTakeoverReason!));
        }

        while (true)
        {
            bool entered = await transition.WaitAsync(tryOnly ? 0 : Timeout.Infinite, cancel);
            Task? wait;
            try
            {
                Hold? current;
                lock (sync)
                {
                    cancel.ThrowIfCancellationRequested();
                    var left = RemainingLocked();
                    CheckTakeover();
                    // Even during a banner update, reject stale IDs and report
                    // the balance of the hold that made this attempt busy.
                    wait = activate ? held?.Ended.Task : RequireOwner(leaseId, original).Pending?.Done.Task;
                    if (tryOnly && held?.Banner != null && (!entered || wait != null))
                        return new(null, Seconds(left));
                    current = held;
                    if (wait == null && current != null) current.UpdatingBanner = true;
                }
                // Probe outside the lock, even if another request is installing
                // hooks. A provisional hold has no lease time to report.
                if (!entered || current == null)
                {
                    bool inputHeld = host?.IsInputHeld() == true;
                    lock (sync)
                    {
                        cancel.ThrowIfCancellationRequested();
                        if (!entered)
                        {
                            // The competing request may have committed while we
                            // were probing. Its lease or a takeover takes priority.
                            var left = RemainingLocked();
                            CheckTakeover();
                            return held?.Banner == null ? new(null, 0, inputHeld) : new(null, Seconds(left));
                        }
                        if (!inputHeld)
                            current = held = new Hold(++generation, seconds) { UpdatingBanner = true };
                    }
                }
                if (current != null && wait == null)
                {
                    if (TryCommitBanner(current, activate, task, seconds, watch, cancel, out wait))
                        return new(current.LeaseId, seconds);
                    if (tryOnly && wait != null) return new(null, RemainingSeconds(current.LeaseId));
                }
            }
            finally { if (entered) transition.Release(); }
            // Never keep the transition semaphore while waiting for another
            // client or the human at the PC. Both need to be able to finish.
            if (wait != null) await wait.WaitAsync(cancel);
            else if (tryOnly) return new(null, 0, InputHeld: true);
            else
            {
                // Poll without hooks so Windows receives the original release.
                await Task.Delay(TimeSpan.FromMilliseconds(50), clock, cancel);
            }
        }
    }

    // The synchronous UI callbacks can trigger an intervention. Roll back an
    // interrupted refresh before the dialog opens, restoring both name and intent.
    private bool TryCommitBanner(Hold current, bool activate, ForegroundTask task, int seconds, Watch? watch,
        CancellationToken cancel, out Task? wait)
    {
        wait = null;
        Intervention? interrupted;
        try
        {
            bool ready = !activate || host?.TryAcquire(current.Generation, task) != false;
            if (!activate) host?.OnTaskChanged(current.Generation, task);
            lock (sync)
            {
                RemainingLocked();
                if (current != held) throw Ended(current);
                interrupted = current.Pending;
                if (ready && !current.PressedDuringSetup && !cancel.IsCancellationRequested && interrupted == null)
                {
                    SetDuration(current, clock.GetTimestamp(), TimeSpan.FromSeconds(seconds));
                    preemptReason = null;
                    lastExpired = null;
                    current.Banner = task;
                    current.Listener?.End.TrySetResult(("replaced", null));
                    if (watch != null) watch.Generation = current.Generation;
                    current.Listener = watch;
                    return true;
                }
            }
            if (activate) End();
            else host?.OnTaskChanged(current.Generation, current.Banner!);
        }
        catch
        {
            End();
            if (current.EndedBy != null || current.Expired) throw Ended(current);
            throw;
        }
        finally
        {
            lock (sync)
            {
                current.UpdatingBanner = false;
                SignalIfIdle();
            }
        }
        cancel.ThrowIfCancellationRequested();
        wait = interrupted?.Done.Task;
        return false;
    }

    internal Task<object> ReleaseAsync(string? leaseId, CancellationToken cancel)
    {
        lock (sync)
        {
            cancel.ThrowIfCancellationRequested();
            RemainingLocked();
            if (string.IsNullOrEmpty(leaseId)) throw InvalidLease();
            if (held != null) EndLocked(RequireOwner(leaseId));
            return Task.FromResult<object>(new { held = false, remainingSeconds = 0 });
        }
    }

    internal async Task DisconnectedAsync(Watch watch)
    {
        await transition.WaitAsync();
        try { End(watch: watch); }
        finally { transition.Release(); }
    }

    public void Preempt(string reason) => End(new(reason));

    public void Reset()
    {
        transition.Wait();
        try
        {
            End();
            lock (sync) { preemptReason = null; lastExpired = null; }
        }
        finally { transition.Release(); }
    }

    private void End(Takeover? takeover = null, Watch? watch = null, Intervention? decision = null)
    {
        lock (sync)
        {
            RemainingLocked();
            if (held == null || (watch != null && held.Listener != watch) ||
                (decision != null && held.Pending != decision)) return;
            EndLocked(held, takeover);
        }
    }

    private void EndLocked(Hold old, Takeover? takeover = null)
    {
        held = null;
        old.Timer?.Dispose();
        old.EndedBy = takeover;
        if (takeover != null)
        {
            preemptReason = lastTakeoverReason = takeover.Reason;
            takeovers++;
        }
        _ = old.Lifetime.CancelAsync();
        _ = operation?.CancelAsync();
        old.Pending?.Idle.TrySetCanceled();
        old.Pending?.Done.TrySetResult();
        old.Listener?.End.TrySetResult((old.Expired ? "expired" : takeover == null ? "released" : "preempted", takeover));
        old.Ended.TrySetResult();
        host?.OnReleased(old.Generation);
    }

    internal async Task<object> ExecuteAsync(IDesktop desktop, Command command, string? leaseId, CancellationToken cancel,
        Snapshot? start = null)
    {
        var original = start ?? Capture();
        Hold current;
        CancellationTokenSource worker;
        while (true)
        {
            await transition.WaitAsync(cancel);
            Task? wait;
            try
            {
                lock (sync)
                {
                    cancel.ThrowIfCancellationRequested();
                    RemainingLocked();
                    current = RequireOwner(leaseId, original);
                    wait = current.Pending?.Done.Task;
                    if (wait == null)
                    {
                        if (operation != null) throw ApiError.Conflict("A desktop operation is still running.");
                        worker = operation = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                        break;
                    }
                }
            }
            finally { transition.Release(); }
            await wait.WaitAsync(cancel);
        }
        var ct = worker.Token;
        try
        {
            var result = await RunAsync().WaitAsync(ct);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        finally
        {
            // Hold results and errors until the decision, cancellation or end of the lease.
            // A second intervention may have started before we resume.
            while (true)
            {
                Task? resume;
                lock (sync)
                {
                    cancel.ThrowIfCancellationRequested();
                    RemainingLocked();
                    if (current != held) throw Ended(current);
                    resume = current.Pending?.Done.Task;
                }
                if (resume == null) break;
                await resume.WaitAsync(cancel);
            }
        }

        // A provider can ignore cancellation. Only the worker frees its slot.
        async Task<object> RunAsync()
        {
            try
            {
                ct.ThrowIfCancellationRequested();
                return await desktop.ExecuteAsync(command, ct);
            }
            finally
            {
                lock (sync)
                {
                    operation = null;
                    SignalIfIdle();
                }
                worker.Dispose();
            }
        }
    }

    private static ApiError InvalidLease() => ApiError.Conflict("The current foreground lease is required.", "invalid_lease");
    private static ApiError Expired() => ApiError.Conflict("The foreground lease expired.", "lease_expired");

    internal static ApiError Ended(Hold old) =>
        old.Expired ? Expired() :
        old.EndedBy is { } takeover
            ? Preempted(takeover)
            : ApiError.Conflict("The foreground session ended.");

    private static ApiError Preempted(Takeover takeover) =>
        new(409, "The user reclaimed foreground control.", "foreground_preempted", takeover.Reason, takeover.Comment);
}
