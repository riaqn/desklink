namespace DeskLink;

// Windows can leave the previous app in front until the user clicks the
// topmost dialog. Once the dialog has focus, losing it always ends the hold.
internal sealed class InterventionFocus(nint previous)
{
    internal bool WasForeground { get; private set; }

    internal bool Observe(nint current, nint dialog)
    {
        if (current != 0 && current == dialog)
            WasForeground = true;
        else if (WasForeground || current != previous || current == 0)
            return false;
        return true;
    }

    internal bool CanResume(nint current, nint dialog, bool automatic) =>
        Observe(current, dialog) && (WasForeground || automatic);
}
