using DeskLink.Api;

namespace DeskLink;

// Track Escape across dialog creation. A held key that opened the dialog
// must be released before a new press can take over.
internal sealed class DialogEscape
{
    private bool down;

    internal bool Intercept(bool up, ForegroundGate gate, ForegroundGate.Intervention? open)
    {
        bool pressed = !up && !down;
        down = !up;
        if (open is not { IsFinished: false }) return false;
        // Bypass the focused control and never submit the reason field.
        if (pressed) gate.Deny(open);
        return true; // Also swallow repeats and key-up in the dialog.
    }
}

// A button can invoke Continue on key-down. Let Windows finish the press
// before the cooldown starts swallowing input. Each dialog owns one set.
internal sealed class InterventionKeys(Action ready)
{
    private readonly HashSet<uint> down = [];
    private bool requested;

    internal void RequestContinue()
    {
        requested = true;
        if (down.Count == 0) ready();
    }

    // Before activation, yield on Alt so Windows receives the full Alt+Tab
    // chord. In the focused dialog, allow AltGr for typing a reason.
    internal static bool TakesOver(uint key, bool hasForeground) =>
        key is 0x5B or 0x5C or >= 0xA6 and <= 0xB7 ||
        (!hasForeground && key is 0x12 or 0xA4 or 0xA5);

    internal bool AllowKey(uint key, bool up, bool hasForeground)
    {
        if (!hasForeground && !(up && down.Contains(key))) return false;
        Observe(key, up);
        return true;
    }

    private void Observe(uint key, bool up)
    {
        if (!up) down.Add(key);
        else if (down.Remove(key) && requested && down.Count == 0) ready();
    }

    internal void ObserveMouse(uint message, uint data)
    {
        // Track held mouse buttons by virtual key, including XBUTTON1/2.
        switch (message)
        {
            case 0x201 or 0x202: Observe(1, message == 0x202); break;
            case 0x204 or 0x205: Observe(2, message == 0x205); break;
            case 0x207 or 0x208: Observe(4, message == 0x208); break;
            case 0x20B or 0x20C: Observe(4 + (data >> 16), message == 0x20C); break;
        }
    }
}
