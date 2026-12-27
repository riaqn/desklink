using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using DeskLink.Api;

namespace DeskLink;

// Keep UIA references and all UIA calls on the same MTA thread. Never queue
// additional gestures behind a slow or unresponsive accessibility provider.
internal sealed class Desktop : IDesktop, IDisposable
{
    private sealed record Work(Command Command, CancellationToken Cancel, TaskCompletionSource<object> Result);
    private readonly BlockingCollection<Work> queue = new(1);
    private readonly Thread thread;
    private int busy;

    public Desktop()
    {
        thread = new Thread(Run) { Name = "Desktop automation", IsBackground = true };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    public Task<object> ExecuteAsync(Command command, CancellationToken cancel)
    {
        // Shell and file ports do not touch UIA or foreground GUI state; run off the UIA MTA thread.
        if (command is RunShellCommand shell) return ShellTasks.ExecAsync(shell, cancel);
        if (command is ReadFileCommand read) return Files.ReadAsync(read, cancel);
        if (command is WriteFileCommand write) return Files.WriteAsync(write, cancel);

        if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            throw ApiError.Conflict("A desktop operation is still running.");
        var result = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        queue.Add(new Work(command, cancel, result));
        return result.Task;
    }

    private void Run()
    {
        var ui = new Accessibility();
        foreach (var work in queue.GetConsumingEnumerable())
        {
            object? result = null;
            Exception? failure = null;
            try
            {
                work.Cancel.ThrowIfCancellationRequested();
                result = work.Command switch
                {
                    ListWindows => WindowManager.List(work.Cancel),
                    Displays => WindowManager.Displays(),
                    WindowAction a => WindowManager.Apply(a, work.Cancel),
                    Screenshot shot => Capture.TakeAsync(shot, work.Cancel).GetAwaiter().GetResult(),
                    Tree tree => ui.Tree(tree, work.Cancel),
                    Focused => ui.Describe(AutomationElement.FocusedElement, work.Cancel),
                    AtPoint point => ui.Describe(AutomationElement.FromPoint(new System.Windows.Point(point.X, point.Y)), work.Cancel),
                    UiAction a => ui.Apply(a, work.Cancel),
                    TypeText text => Input.Text(text, work.Cancel),
                    KeyChord keys => Input.Chord(keys, work.Cancel),
                    Mouse mouse => Input.MouseAction(mouse, work.Cancel),
                    _ => throw ApiError.Bad("Unknown command.")
                };
            }
            catch (Exception ex)
            {
                failure = ex switch
                {
                    ElementNotAvailableException => ApiError.Missing("Element no longer exists. Refresh the UI tree."),
                    ElementNotEnabledException => ApiError.Conflict("Element is disabled."),
                    UnauthorizedAccessException => new ApiError(403, "Windows denied desktop access."),
                    InvalidOperationException or COMException => ApiError.Conflict("Windows could not perform the operation."),
                    _ => ex
                };
            }
            Volatile.Write(ref busy, 0);
            if (failure != null) work.Result.SetException(failure);
            else work.Result.SetResult(result!);
        }
    }

    public void Dispose()
    {
        queue.CompleteAdding();
        // Let a canceled drag release its button, without waiting indefinitely for a hung UIA provider.
        if (thread.Join(TimeSpan.FromSeconds(1))) queue.Dispose();
    }
}
