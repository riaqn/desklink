using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using DeskLink.Api;

namespace DeskLink;

internal static class ShellTasks
{
    internal static async Task<object> ExecAsync(RunShellCommand request, CancellationToken cancel)
    {
        var shell = request.Shell;
        string workDir;
        if (request.WorkingDirectory != null)
        {
            workDir = request.WorkingDirectory;
            if (!Directory.Exists(workDir))
                throw ApiError.Bad("Working directory does not exist.");
        }
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            workDir = !string.IsNullOrEmpty(home) && Directory.Exists(home) ? home : Environment.CurrentDirectory;
        }

        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            WorkingDirectory = workDir,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };

        var script = "$ProgressPreference='SilentlyContinue'\n" +
                     "$utf8 = New-Object Text.UTF8Encoding($false)\n" +
                     "try { [Console]::InputEncoding=$utf8; [Console]::OutputEncoding=$utf8 } catch {}\n" +
                     "$OutputEncoding=$utf8\n" + request.Command;
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        foreach (var arg in new[] { "-NoLogo", "-NonInteractive", "-NoProfile", "-EncodedCommand", encoded })
            start.ArgumentList.Add(arg);

        cancel.ThrowIfCancellationRequested();

        Process job;
        try
        {
            job = Process.Start(start) ?? throw ApiError.Conflict($"{shell} unavailable.");
        }
        catch (Win32Exception)
        {
            throw ApiError.Conflict($"{shell} is not installed or unavailable.");
        }

        using (job)
        {
            job.StandardInput.Close();
            var stdout = new StreamCapture(16384);
            var stderr = new StreamCapture(16384);
            var outTask = stdout.ReadAsync(job.StandardOutput, cancel);
            var errTask = stderr.ReadAsync(job.StandardError, cancel);
            try
            {
                await job.WaitForExitAsync(cancel);
                try { await Task.WhenAll(outTask, errTask).WaitAsync(TimeSpan.FromMilliseconds(500), cancel); }
                catch (TimeoutException) { }
            }
            catch (OperationCanceledException)
            {
                try { if (!job.HasExited) job.Kill(entireProcessTree: true); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException) { }
                try { job.WaitForExit(500); } catch { }
                throw;
            }
            finally
            {
                try { job.StandardOutput.Close(); } catch { }
                try { job.StandardError.Close(); } catch { }
            }
            return new
            {
                shell,
                exitCode = job.ExitCode,
                stdout = stdout.Text(),
                stderr = stderr.Text(),
                truncated = stdout.Truncated || stderr.Truncated
            };
        }
    }

    private sealed class StreamCapture(int cap)
    {
        private readonly Lock sync = new();
        private readonly StringBuilder buffer = new();
        private bool truncated;

        public bool Truncated { get { lock (sync) return truncated; } }
        public string Text() { lock (sync) return buffer.ToString().TrimEnd(); }

        public async Task ReadAsync(StreamReader reader, CancellationToken cancel)
        {
            char[] chunk = new char[1024];
            try
            {
                while (await reader.ReadAsync(chunk.AsMemory(), cancel) is var count && count > 0)
                {
                    lock (sync)
                    {
                        var take = Math.Min(cap - buffer.Length, count);
                        if (take > 0) buffer.Append(chunk, 0, take);
                        truncated |= count != take;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
        }
    }
}
