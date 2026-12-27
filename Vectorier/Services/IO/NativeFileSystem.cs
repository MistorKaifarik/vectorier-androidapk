using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Platform.Storage;

namespace Vectorier.Services.IO;

/// <summary>System.IO implementation used by the desktop builds.</summary>
public sealed class NativeFileSystem : IFileSystem
{
    public NativeFileSystem(string root)
    {
        RootDisplayName = Path.GetFullPath(root);
    }
    public string RootDisplayName { get; }
    public bool SupportsNativePaths => true;

    private static readonly bool CaseSensitive = !OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS();

    private string Full(string path)
    {
        string normalized = VPath.Normalize(path);
        string full = normalized.Length == 0 ? RootDisplayName : Path.Combine(RootDisplayName, normalized.Replace('/', Path.DirectorySeparatorChar));
        return CaseSensitive ? ResolveCase(full) : full;
    }

    /// <summary>A move target: its folder is matched ignoring case, its own name is kept exactly (case-only renames).</summary>
    private string FullTarget(string path)
    {
        string normalized = VPath.Normalize(path);
        string dir = Full(VPath.GetDirectory(normalized));
        return normalized.Length == 0 ? RootDisplayName : Path.Combine(dir, VPath.GetFileName(normalized));
    }

    /// <summary>
    /// Linux file systems are case-sensitive, while Vector's XML (made on Windows) may name "Buildings.xml" for
    /// buildings.xml. A path that does not exist as written is matched segment by segment ignoring case; the parts
    /// that do not exist yet (new files and folders) are kept as written.
    /// </summary>
    private string ResolveCase(string full)
    {
        if (File.Exists(full) || Directory.Exists(full) || !full.StartsWith(RootDisplayName, StringComparison.Ordinal))
            return full;
        string current = RootDisplayName;
        var parts = full[RootDisplayName.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < parts.Length; i++)
        {
            string exact = Path.Combine(current, parts[i]);
            if (File.Exists(exact) || Directory.Exists(exact) || !Directory.Exists(current))
            {
                current = exact;
                continue;
            }
            string? match = null;
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(current))
                {
                    if (string.Equals(Path.GetFileName(entry), parts[i], StringComparison.OrdinalIgnoreCase))
                    {
                        match = entry;
                        break;
                    }
                }
            }
            catch
            {
                // unreadable folder: keep the name as written
            }
            current = match ?? exact;
        }
        return current;
    }

    private string Relative(string full) => VPath.Normalize(Path.GetRelativePath(RootDisplayName, full));

    public Task<bool> FileExistsAsync(string path) => Task.FromResult(File.Exists(Full(path)));

    public Task<bool> DirectoryExistsAsync(string path) => Task.FromResult(Directory.Exists(Full(path)));

    public Task<IReadOnlyList<string>> GetFilesAsync(string directory, bool recursive = false)
    {
        string full = Full(directory);
        if (!Directory.Exists(full))
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

        var files = Directory.EnumerateFiles(full, "*", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly)
            .Where(file => !IsSaveTemp(file))
            .Select(Relative)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return Task.FromResult<IReadOnlyList<string>>(files);
    }

    public Task<IReadOnlyList<string>> GetDirectoriesAsync(string directory)
    {
        string full = Full(directory);
        if (!Directory.Exists(full))
            return Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

        var dirs = Directory.EnumerateDirectories(full)
            .Select(Relative)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return Task.FromResult<IReadOnlyList<string>>(dirs);
    }

    private FileStream OpenReader(string path) =>
        new(Full(path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 4096, useAsync: true);

    public async Task<byte[]> ReadAllBytesAsync(string path)
    {
        await using var stream = OpenReader(path);
        byte[] data = new byte[checked((int)stream.Length)];
        await stream.ReadExactlyAsync(data).ConfigureAwait(false);
        return data;
    }

    public async Task<string> ReadAllTextAsync(string path)
    {
        using var reader = new StreamReader(OpenReader(path));
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }

    public Task WriteAllBytesAsync(string path, byte[] data) =>
        WriteFileAsync(path, temp => File.WriteAllBytesAsync(temp, data));

    public Task WriteAllTextAsync(string path, string text) =>
        WriteFileAsync(path, temp => File.WriteAllTextAsync(temp, text));

    internal Task WritePickedFileAsync(string localPath, byte[] data)
    {
        string full = Path.GetFullPath(localPath);
        return QueueFileChangeAsync(full, () => ReplaceFileAsync(full, temp => File.WriteAllBytesAsync(temp, data)));
    }

    internal Task WriteStreamAsync(string path, Stream source) =>
        WriteFileAsync(path, async temp =>
        {
            await using var target = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
            await source.CopyToAsync(target).ConfigureAwait(false);
        });

    private readonly Dictionary<string, Task> _writes = new(CaseSensitive ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);

    private Task WriteFileAsync(string path, Func<string, Task> write)
    {
        string full = Full(path);
        return QueueFileChangeAsync(full, () => ReplaceFileAsync(full, write));
    }

    // Reserve both names at once so a rename can't race a save on either side.
    private async Task QueueFileChangeAsync(string full, Func<Task> change, string? target = null)
    {
        if (target != null && _writes.Comparer.Equals(full, target))
            target = null;

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? previous, other = null;
        lock (_writes)
        {
            _writes.TryGetValue(full, out previous);
            _writes[full] = done.Task;
            if (target != null)
            {
                _writes.TryGetValue(target, out other);
                _writes[target] = done.Task;
            }
        }
        try
        {
            if (previous != null)
                await previous.ConfigureAwait(false);
            if (other != null)
                await other.ConfigureAwait(false);
            await change().ConfigureAwait(false);
        }
        finally
        {
            lock (_writes)
            {
                if (_writes[full] == done.Task)
                    _writes.Remove(full);
                if (target != null && _writes[target] == done.Task)
                    _writes.Remove(target);
            }
            done.SetResult();
        }
    }

    internal static bool IsSaveTemp(string path)
    {
        string name = Path.GetFileName(path);
        return name.Length == 47 && name.StartsWith(".vectorier-", StringComparison.Ordinal) && name.EndsWith(".tmp", StringComparison.Ordinal)
            && Guid.TryParseExact(name.AsSpan(11, 32), "N", out _);
    }

    private static async Task ReplaceFileAsync(string full, Func<string, Task> write)
    {
        string directory = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(directory);
        // Keep the old file until the new one is complete.
        string temp = Path.Combine(directory, $".vectorier-{Guid.NewGuid():N}.tmp");
        try
        {
            await write(temp).ConfigureAwait(false);
            // Windows can replace a file while a preview still has the old version open.
            if (OperatingSystem.IsWindows() && File.Exists(full))
                File.Replace(temp, full, null);
            else
                File.Move(temp, full, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public Task<Stream> OpenReadAsync(string path) => Task.FromResult<Stream>(OpenReader(path));

    public Task CreateDirectoryAsync(string path)
    {
        Directory.CreateDirectory(Full(path));
        return Task.CompletedTask;
    }

    public Task DeleteFileAsync(string path)
    {
        string full = Full(path);
        return QueueFileChangeAsync(full, () =>
        {
            if (File.Exists(full))
                File.Delete(full);
            return Task.CompletedTask;
        });
    }

    public Task DeleteDirectoryAsync(string path)
    {
        string full = Full(path);
        if (Directory.Exists(full))
            Directory.Delete(full, true);
        return Task.CompletedTask;
    }

    public Task MoveFileAsync(string from, string to, bool overwrite = false)
    {
        string source = Full(from);
        string target = FullTarget(to);
        return QueueFileChangeAsync(source, () =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Move(source, target, overwrite);
            return Task.CompletedTask;
        }, target);
    }

    public Task MoveDirectoryAsync(string from, string to)
    {
        string source = Full(from);
        string target = FullTarget(to);

        // Case-only renames need an intermediate step on case-insensitive file systems.
        if (string.Equals(source, target, StringComparison.OrdinalIgnoreCase) && !string.Equals(source, target, StringComparison.Ordinal))
        {
            string temp = source + "_" + Guid.NewGuid().ToString("N")[..8];
            Directory.Move(source, temp);
            try
            {
                Directory.Move(temp, target);
            }
            catch
            {
                Directory.Move(temp, source);
                throw;
            }
        }
        else
        {
            Directory.Move(source, target);
        }
        return Task.CompletedTask;
    }

    public Task CopyFileAsync(string from, string to, bool overwrite = true)
    {
        string source = Full(from);
        string target = Full(to);
        return QueueFileChangeAsync(source, () =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target, overwrite);
            return Task.CompletedTask;
        }, target);
    }

    public Task CopyDirectoryAsync(string from, string to, IProgress<string>? progress = null)
    {
        return Task.Run(() => FastCopy.CopyDirectory(Full(from), Full(to), progress));
    }

    public Task<DateTimeOffset?> GetLastWriteTimeAsync(string path)
    {
        string full = Full(path);
        if (File.Exists(full))
            return Task.FromResult<DateTimeOffset?>(File.GetLastWriteTimeUtc(full));
        if (Directory.Exists(full))
            return Task.FromResult<DateTimeOffset?>(Directory.GetLastWriteTimeUtc(full));
        return Task.FromResult<DateTimeOffset?>(null);
    }

    public string? GetNativePath(string path) => Full(path);

    public string? TryGetRelativePath(string nativePath)
    {
        string full = Path.GetFullPath(nativePath);
        string relative = Path.GetRelativePath(RootDisplayName, full);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
            return null;
        return VPath.Normalize(relative);
    }

    public async Task<IStorageFolder?> GetStorageFolderAsync(string path, IStorageProvider provider)
    {
        string full = Full(path);
        if (!Directory.Exists(full))
            return null;
        try
        {
            return await provider.TryGetFolderFromPathAsync(new Uri(full));
        }
        catch
        {
            return null;
        }
    }
}
