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

    internal bool AllowKey(uint key, bool up, bool hasForeground, bool altDown)
    {
        // Until click-to-activate, only allow Alt+Tab and releases of keys
        // already passed to Windows. Alt may be released before Tab.
        if (!hasForeground && key is not (0xA4 or 0xA5 or 0x12) &&
            !(key == 0x09 && altDown) && !(up && down.Contains(key))) return false;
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
