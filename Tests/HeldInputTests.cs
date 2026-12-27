using DeskLink.Api;

internal static class HeldInputTests
{
    internal static async Task RunAsync(Action<bool, string> check)
    {
        await CompetingAttempts(check);
        await GrantDuringProbe(check, takeover: false);
        await GrantDuringProbe(check, takeover: true);
        await InputBeforeGrant(check);
        foreach (var duringSetup in new[] { false, true })
        {
            await WaitForRelease(check, duringSetup);
            await CancelOnPress(check, duringSetup);
        }
        await TakeoverWhileWaiting(check);
        await HookFailure(check);
    }

    private static async Task CompetingAttempts(Action<bool, string> check)
    {
        var host = new TestForegroundHost();
        var gate = new ForegroundGate(host);
        Task<ForegroundGate.Acquisition> Try() => gate.AcquireAsync(new("B", "try"), 5, null, default, tryOnly: true);

        // Enter from the host callbacks to exercise both sides of the installation
        // race without depending on the order in which worker threads run.
        Task<ForegroundGate.Acquisition>? competing = null;
        host.Probing = () =>
        {
            host.Probing = null;
            competing = Try();
        };
        host.InputHeld = true;
        var first = await Try();
        check(first is (null, 0, true) && competing is { IsCompletedSuccessfully: true, Result: (null, 0, true) } &&
            host.Acquires == 0, "a competing try_acquire during the input check returns immediately without installing hooks");

        host.InputHeld = false;
        Task<ForegroundGate.Acquisition>? before = null, after = null;
        host.Activating = () =>
        {
            before = Try();
            host.InputHeld = true;
            after = Try();
        };
        var installing = await gate.AcquireAsync(new("A", "installing hooks"), 30, null, default, tryOnly: true);
        check(before is { IsCompletedSuccessfully: true, Result: (null, 0, false) } &&
            after is { IsCompletedSuccessfully: true, Result: (null, 0, true) } && installing is (null, 0, true),
            "a competing try_acquire reports input during setup without exposing a provisional duration");
    }

    private static async Task GrantDuringProbe(Action<bool, string> check, bool takeover)
    {
        var host = new TestForegroundHost();
        var gate = new ForegroundGate(host, new ManualTimeProvider());
        var installing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        host.Activating = () =>
        {
            installing.SetResult();
            if (!resume.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
        };
        var owner = Task.Run(() => gate.AcquireAsync(new("A", "owner"), 30, null, default));
        await installing.Task.WaitAsync(TimeSpan.FromSeconds(5));
        host.Probing = () =>
        {
            resume.Set();
            if (!owner.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException();
            host.InputHeld = true;
            if (takeover) gate.Preempt("keyboard");
        };
        try
        {
            var busy = await gate.AcquireAsync(new("B", "try"), 5, null, default, tryOnly: true);
            check(!takeover && busy is (null, 30, false), "a grant during the competing probe takes priority over held input");
        }
        catch (ApiError e) when (takeover && e.Code == "foreground_preempted")
        {
            check(gate.Capture().Current == null, "a takeover during the competing probe stops acquisition");
        }
        finally { resume.Set(); }
    }

    private static async Task InputBeforeGrant(Action<bool, string> check)
    {
        var host = new TestForegroundHost();
        var gate = new ForegroundGate(host, new ManualTimeProvider());
        foreach (var input in new[] { "keyboard", "mouse" })
        {
            host.Activating = () =>
            {
                check(gate.Intervene(host.LastAcquiredGen, input, pressed: true) == null,
                    $"pass a {input} press through before the grant");
                check(gate.Intervene(host.LastAcquiredGen, input, pressed: false) == null,
                    $"pass a {input} release through before the grant");
            };
            var busy = await gate.AcquireAsync(new("A", "try"), 5, null, default, tryOnly: true);
            check(busy is (null, 0, true) && gate.Capture().Current == null && host.Acquires == host.Releases,
                $"a {input} press after the final input scan prevents the grant");
        }
        host.Activating = () => check(gate.Intervene(host.LastAcquiredGen, "mouse", pressed: false) == null,
            "a mouse move during setup opens no dialog");
        var grant = await gate.AcquireAsync(new("A", "try"), 5, null, default, tryOnly: true);
        check(grant.LeaseId != null && gate.Intervene(host.LastAcquiredGen, "mouse", pressed: false) != null,
            "mouse motion passes through during setup and triggers an intervention after grant");
        await gate.ReleaseAsync(grant.LeaseId, default);
    }

    private static async Task WaitForRelease(Action<bool, string> check, bool duringSetup)
    {
        var time = new ManualTimeProvider();
        var host = new TestForegroundHost { InputHeld = !duringSetup };
        var gate = new ForegroundGate(host, time);
        if (duringSetup) host.Activating = () => host.InputHeld = true;
        var busy = await gate.AcquireAsync(new("A", "probe"), 1, null, default, tryOnly: true);
        check(busy is (null, 0, true) && gate.Capture().Current == null && host.Acquires == host.Releases,
            "try_acquire leaves no hold when input is down before or during activation");
        host.InputHeld = !duringSetup;
        var watch = new ForegroundGate.Watch();
        var waiting = gate.AcquireAsync(new("B", "wait"), 5, watch, default);
        check(!waiting.IsCompleted && gate.Capture().Current == null && host.Acquires == (duringSetup ? 2 : 0) &&
            host.Acquires == host.Releases && watch.Generation == 0, "waiting for local input leaves hooks and stream inactive");
        using var abort = new CancellationTokenSource();
        var canceled = gate.AcquireAsync(new("C", "cancel"), 1, null, abort.Token);
        abort.Cancel();
        await ExpectCancellation(canceled, abort.Token);
        host.Activating = null;
        // Wait for the next poll to be scheduled before releasing the key.
        var attempts = host.Acquires;
        time.TimerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        time.Advance(TimeSpan.FromDays(1));
        await time.TimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(2));
        check(!waiting.IsCompleted && gate.Capture().Current == null && host.Acquires == attempts &&
            watch.Generation == 0, "a key still down on retry keeps the request pending without hooks or lease time");
        host.InputHeld = false;
        time.Advance(TimeSpan.FromSeconds(1));
        var grant = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
        check(grant is (not null, 5, false) && gate.RemainingSeconds(grant.LeaseId) == 5 &&
            host.Acquires == host.Releases + 1 && watch.Generation == host.LastAcquiredGen,
            "releasing input grants the full duration only to the uncanceled waiter");
        await gate.ReleaseAsync(grant.LeaseId, default);
    }

    private static async Task CancelOnPress(Action<bool, string> check, bool duringSetup)
    {
        using var abort = new CancellationTokenSource();
        var host = new TestForegroundHost();
        var gate = new ForegroundGate(host);
        void PressAndCancel()
        {
            host.InputHeld = true;
            abort.Cancel();
        }
        if (duringSetup) host.Activating = PressAndCancel;
        else host.Probing = PressAndCancel;
        var request = gate.AcquireAsync(new("A", "cancel on press"), 1, null, abort.Token, tryOnly: true);
        await ExpectCancellation(request, abort.Token);
        check(host.Acquires == (duringSetup ? 1 : 0) && host.Releases == host.Acquires && gate.Capture().Current == null,
            duringSetup ? "canceled setup tears down the provisional hold exactly once" :
                "a canceled input probe returns no busy result and installs no hooks");
    }

    private static async Task ExpectCancellation(Task request, CancellationToken token)
    {
        try { await request.WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (OperationCanceledException e) when (e.CancellationToken == token) { return; }
        throw new Exception("Canceled acquisition returned a result");
    }

    private static async Task TakeoverWhileWaiting(Action<bool, string> check)
    {
        var time = new ManualTimeProvider();
        var host = new TestForegroundHost { InputHeld = true };
        var gate = new ForegroundGate(host, time);
        var waiting = gate.AcquireAsync(new("A", "pending"), 5, null, default);
        host.InputHeld = false;
        await gate.AcquireAsync(new("B", "other"), 5, null, default, tryOnly: true);
        gate.Preempt("mouse");
        time.Advance(TimeSpan.FromSeconds(1));
        try { await waiting.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("waiter bypassed user takeover"); }
        catch (ApiError e) when (e.Code == "foreground_preempted")
        {
            check(host.Acquires == 1, "a user takeover cancels an acquisition polling for local input");
        }
    }

    private static async Task HookFailure(Action<bool, string> check)
    {
        var host = new TestForegroundHost { Activating = () => throw ApiError.Conflict("Hook installation failed") };
        var gate = new ForegroundGate(host);
        try { await gate.AcquireAsync(new("A", "probe"), 5, null, default, tryOnly: true); throw new Exception("hook failure ignored"); }
        catch (ApiError e) when (e.Status == 409 && e.Message == "Hook installation failed")
        {
            check(gate.Capture().Current == null, "hook installation errors remain conflicts and release the provisional hold");
        }
    }
}
