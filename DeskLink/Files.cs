using DeskLink.Api;

namespace DeskLink;

internal static class Files
{
    private static string ValidateLocalDrivePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || (path[2] != '\\' && path[2] != '/'))
            throw ApiError.Bad("Use an absolute local drive file path (e.g. C:\\path\\to\\file).");
        try
        {
            var full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal))
                throw ApiError.Bad("UNC and device paths are not allowed.");
            return full;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw ApiError.Bad("Invalid file path.");
        }
    }

    internal static Task<object> ReadAsync(ReadFileCommand request, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        var full = ValidateLocalDrivePath(request.Path);
        if (!File.Exists(full))
            throw ApiError.Missing("File not found.");
        try
        {
            var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            long? len = stream.CanSeek ? stream.Length : null;
            return Task.FromResult<object>(new StreamResult("application/octet-stream", stream, len));
        }
        catch (ApiError) { throw; }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException) { throw new ApiError(403, "Access to the file was denied."); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw ApiError.Bad("Invalid file path.");
        }
        catch (IOException) { throw ApiError.Conflict("File could not be read."); }
    }

    internal static async Task<object> WriteAsync(WriteFileCommand request, CancellationToken cancel)
    {
        var full = ValidateLocalDrivePath(request.Path);
        var dir = Path.GetDirectoryName(full) ?? throw ApiError.Bad("Invalid file path.");
        try
        {
            Directory.CreateDirectory(dir);
            var tmp = Path.Combine(dir, $".desklink-{Guid.NewGuid():N}.tmp");
            long written;
            try
            {
                await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous))
                {
                    await request.Body.CopyToAsync(fs, 65536, cancel);
                    await fs.FlushAsync(cancel);
                    written = fs.Length;
                }
                cancel.ThrowIfCancellationRequested();
                File.Move(tmp, full, overwrite: true);
            }
            finally
            {
                if (File.Exists(tmp))
                {
                    try { File.Delete(tmp); } catch { }
                }
            }
            return new { path = full, size = written };
        }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException) { throw new ApiError(403, "Access to the destination path was denied."); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw ApiError.Bad("Invalid file path.");
        }
        catch (IOException) { throw ApiError.Conflict("File could not be written."); }
    }
}
