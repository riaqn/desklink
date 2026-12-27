using System.Windows.Automation;
using DeskLink.Api;
using A = System.Windows.Automation.AutomationElement;

namespace DeskLink;

internal sealed class Accessibility
{
    private readonly Dictionary<string, A> elements = new();
    private readonly Queue<(string Id, long Expires)> expiry = new();
    private readonly CacheRequest cache = new() { TreeScope = TreeScope.Element };
    private static readonly (AutomationProperty Available, string[] Actions)[] Patterns =
    [
        (A.IsInvokePatternAvailableProperty, ["invoke"]),
        (A.IsValuePatternAvailableProperty, ["setValue", "read"]),
        (A.IsTextPatternAvailableProperty, ["read"]),
        (A.IsTogglePatternAvailableProperty, ["toggle"]),
        (A.IsSelectionItemPatternAvailableProperty, ["select"]),
        (A.IsExpandCollapsePatternAvailableProperty, ["expand", "collapse"]),
        (A.IsScrollItemPatternAvailableProperty, ["scrollIntoView"]),
        (A.IsScrollPatternAvailableProperty, ["scroll"])
    ];

    internal Accessibility()
    {
        foreach (var p in new[] { A.NameProperty, A.ControlTypeProperty, A.AutomationIdProperty, A.ProcessIdProperty,
            A.BoundingRectangleProperty, A.IsEnabledProperty, A.IsKeyboardFocusableProperty, A.HasKeyboardFocusProperty,
            A.IsPasswordProperty, A.IsOffscreenProperty, TogglePattern.ToggleStateProperty,
            SelectionItemPattern.IsSelectedProperty, ExpandCollapsePattern.ExpandCollapseStateProperty })
            cache.Add(p);
        foreach (var pattern in Patterns) cache.Add(pattern.Available);
    }

    private void Prune()
    {
        while (expiry.TryPeek(out var item) && (item.Expires <= Environment.TickCount64 || expiry.Count > 4096))
            elements.Remove(expiry.Dequeue().Id);
    }

    private A Find(string id)
    {
        Prune();
        return elements.TryGetValue(id, out var element) ? element :
            throw ApiError.Missing("Unknown or expired element. Refresh the UI tree.");
    }

    internal object Describe(A? element, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        return Node((element ?? throw ApiError.Missing("No element available.")).GetUpdatedCache(cache), []);
    }

    private object Node(A element, List<object> children)
    {
        var info = element.Cached;
        if (info.ProcessId == Environment.ProcessId) throw new ApiError(403, "DeskLink controls are private.");
        var actions = new HashSet<string>();
        if (info.IsKeyboardFocusable) actions.Add("focus");
        foreach (var pattern in Patterns)
            if (element.GetCachedPropertyValue(pattern.Available, true) is true)
                actions.UnionWith(pattern.Actions);
        if (info.IsPassword) actions.Remove("read");
        var rect = info.BoundingRectangle;
        var hasBounds = !rect.IsEmpty && double.IsFinite(rect.X) && double.IsFinite(rect.Y)
            && double.IsFinite(rect.Width) && double.IsFinite(rect.Height);
        var id = Guid.NewGuid().ToString("N");
        elements[id] = element;
        expiry.Enqueue((id, Environment.TickCount64 + 300_000));
        Prune();

        string? State(AutomationProperty p)
        {
            var value = element.GetCachedPropertyValue(p, true);
            return value == A.NotSupported ? null : value?.ToString();
        }
        static string Clip(string? value) => value is null ? "" : value.Length <= 512 ? value : value[..512];
        return new
        {
            element = id, pid = info.ProcessId, type = info.ControlType.ProgrammaticName.Replace("ControlType.", ""),
            name = info.IsPassword ? "" : Clip(info.Name), automationId = Clip(info.AutomationId),
            enabled = info.IsEnabled, focused = info.HasKeyboardFocus, offscreen = info.IsOffscreen,
            password = info.IsPassword, toggle = State(TogglePattern.ToggleStateProperty),
            selected = element.GetCachedPropertyValue(SelectionItemPattern.IsSelectedProperty, true) as bool?,
            expansion = State(ExpandCollapsePattern.ExpandCollapseStateProperty),
            bounds = !hasBounds ? null : new { x = rect.X, y = rect.Y, width = rect.Width, height = rect.Height },
            actions, children
        };
    }

    internal object Tree(Tree query, CancellationToken cancel)
    {
        var root = query.Element is { } id ? Find(id) : A.FromHandle(WindowManager.Require(query.Window));
        var walker = TreeWalker.ControlViewWalker;
        int count = 0;
        bool limitReached = false;
        object Visit(A element, int depth)
        {
            cancel.ThrowIfCancellationRequested();
            count++;
            var children = new List<object>();
            var node = Node(element, children);
            if (depth == query.Depth) return node;
            for (var child = walker.GetFirstChild(element, cache); child != null;
                 child = walker.GetNextSibling(child, cache))
            {
                if (count >= query.Limit) { limitReached = true; break; }
                children.Add(Visit(child, depth + 1));
                cancel.ThrowIfCancellationRequested();
                if (limitReached) break;
            }
            return node;
        }
        cancel.ThrowIfCancellationRequested();
        var tree = Visit(root.GetUpdatedCache(cache), 0);
        return new { root = tree, count, limitReached };
    }

    internal object Apply(UiAction action, CancellationToken cancel)
    {
        var element = Find(action.Element);
        T? Pattern<T>(AutomationPattern pattern) where T : class
        {
            var available = element.TryGetCurrentPattern(pattern, out var obj);
            cancel.ThrowIfCancellationRequested();
            return available ? obj as T : null;
        }
        T Get<T>(AutomationPattern pattern) where T : class => Pattern<T>(pattern) ??
            throw ApiError.Conflict("This element does not support that action.");
        switch (action.Action)
        {
            case "focus":
                cancel.ThrowIfCancellationRequested();
                element.SetFocus();
                break;
            case "invoke": Get<InvokePattern>(InvokePattern.Pattern).Invoke(); break;
            case "toggle": Get<TogglePattern>(TogglePattern.Pattern).Toggle(); break;
            case "select": Get<SelectionItemPattern>(SelectionItemPattern.Pattern).Select(); break;
            case "expand": Get<ExpandCollapsePattern>(ExpandCollapsePattern.Pattern).Expand(); break;
            case "collapse": Get<ExpandCollapsePattern>(ExpandCollapsePattern.Pattern).Collapse(); break;
            case "scrollIntoView": Get<ScrollItemPattern>(ScrollItemPattern.Pattern).ScrollIntoView(); break;
            case "scroll":
                if ((action.Horizontal == null && action.Vertical == null) ||
                    action.Horizontal is < 0 or > 100 || action.Vertical is < 0 or > 100)
                    throw ApiError.Bad("Use horizontal or vertical percentages (0–100).");
                Get<ScrollPattern>(ScrollPattern.Pattern).SetScrollPercent(
                    action.Horizontal ?? ScrollPattern.NoScroll, action.Vertical ?? ScrollPattern.NoScroll);
                break;
            case "setValue":
                if (action.Value is null or { Length: > 8192 }) throw ApiError.Bad("Supply a value up to 8192 characters.");
                var value = Get<ValuePattern>(ValuePattern.Pattern);
                if (value.Current.IsReadOnly) throw ApiError.Conflict("Element is read-only.");
                cancel.ThrowIfCancellationRequested();
                value.SetValue(action.Value);
                break;
            case "read":
                if (element.Current.IsPassword) throw new ApiError(403, "Password fields cannot be read.");
                cancel.ThrowIfCancellationRequested();
                const int max = 16384;
                var range = Pattern<TextPattern>(TextPattern.Pattern)?.DocumentRange;
                cancel.ThrowIfCancellationRequested();
                var text = (range != null ? range.GetText(max + 1)
                    : Get<ValuePattern>(ValuePattern.Pattern).Current.Value) ?? "";
                return new { text = text[..Math.Min(text.Length, max)], truncated = text.Length > max };
            default: throw ApiError.Bad("Unknown UI action.");
        }
        return new { ok = true };
    }
}
