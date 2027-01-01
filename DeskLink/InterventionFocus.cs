namespace DeskLink;

// TopMost controls stacking order. Ask Windows to protect keyboard focus
// as soon as the dialog owns it. Losing focus permanently ends the choice.
internal sealed class InterventionFocus(nint previous, Func<uint, bool> setLock) : IDisposable
{
    private const uint LsfwLock = 1, LsfwUnlock = 2;
    private bool activated;
    private bool locked;
    internal bool Ended { get; private set; }
    internal bool CanClaim => !activated && !Ended;

    internal bool Observe(nint current, nint dialog)
    {
        // A null foreground during an activation transition is inconclusive.
        if (Ended) return false;
        if (current == 0) return true;
        if (current != dialog)
        {
            if (activated || current != previous) Dispose();
        }
        else if (!activated)
        {
            activated = true;
            locked = setLock(LsfwLock);
        }
        return !Ended;
    }

    internal bool Deactivate()
    {
        if (activated) Dispose();
        return Ended;
    }

    internal bool CanResume(nint current, nint dialog, bool automatic) =>
        current != 0 && Observe(current, dialog) && (automatic || current == dialog);

    public void Dispose()
    {
        if (Ended) return;
        Ended = true;
        if (locked) setLock(LsfwUnlock);
    }
}
