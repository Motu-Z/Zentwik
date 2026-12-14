using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using Zentwik.Core.Helpers;
using Zentwik.Core.Ipc;

namespace Zentwik.UI.Services;

/// <summary>运行期更换数据位置：停后台服务 → 整体搬移 → 写记录 → 重启界面。</summary>
internal static class DataLocationMover
{
    private const string RestartDelaySwitch = "--restart-delay=";

    /// <summary>重启延时：旧实例还在释放单实例闸门。</summary>
    private const int RestartDelayMs = 1200;

    public static string CurrentRoot => AppDataRoot.Resolve();

    /// <param name="changed">选的就是当前位置时为 false，调用方据此跳过重启。</param>
    /// <param name="error">失败原因，可直接展示。</param>
    public static bool TryApply(DataLocationKind kind, string? root, out bool changed, out string error)
    {
        changed = false;
        error = string.Empty;

        string current = CurrentRoot;

        string target = kind switch
        {
            DataLocationKind.ProgramDirectory => AppDataRoot.ProgramDirectoryRoot,
            DataLocationKind.Custom when !string.IsNullOrWhiteSpace(root) => root.Trim(),
            _ => AppDataRoot.InstallerRoot,
        };

        if (SamePath(current, target))
        {
            return true;
        }

        if (!AppDataRoot.TryPrepareDirectory(target, out error))
        {
            return false;
        }

        // 互相包含时搬移会把自己搬进自己。
        if (IsInside(target, current) || IsInside(current, target))
        {
            error = "新旧位置不能互相包含，请换一个目录。";
            return false;
        }

        if (HasData(target))
        {
            error = "这个目录里已经有数据了，请换一个空目录。";
            return false;
        }

        // 后台服务握着旧目录的日志句柄，先让它退出。
        if (!StopWorker(out error))
        {
            return false;
        }

        bool applied = false;

        try
        {
            if (!TryMoveEntries(current, target, out error))
            {
                return false;
            }

            if (!AppDataRoot.Commit(kind, root))
            {
                error = "位置记录写入失败，改动未生效。";
                return false;
            }

            applied = true;
            changed = true;
            return true;
        }
        finally
        {
            if (applied)
            {
                TryRemoveEmptyDirectory(current, target);
            }
            else
            {
                // 没搬成就把后台服务按旧目录拉回来。
                _ = WorkerLauncher.EnsureRunningAsync();
            }
        }
    }

    public static void Restart()
    {
        string? exe = Environment.ProcessPath;

        if (string.IsNullOrEmpty(exe))
        {
            Debug.WriteLine("[DataLocation] 取不到自身路径，跳过自动重启。");
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = $"{RestartDelaySwitch}{RestartDelayMs}",
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException)
        {
            Debug.WriteLine($"[DataLocation] 重启失败：{ex.Message}");
            return;
        }

        Application.Current.Shutdown();
    }

    private static bool StopWorker(out string error)
    {
        error = string.Empty;

        WorkerLauncher.RequestShutdown(TimeSpan.FromSeconds(3), evenIfNotOwned: true);

        if (WaitWorkerExit(TimeSpan.FromSeconds(5)))
        {
            return true;
        }

        error = "后台服务没有退出，请从托盘退出后重试。";
        return false;
    }

    private static bool WaitWorkerExit(TimeSpan timeout)
    {
        Stopwatch sw = Stopwatch.StartNew();

        while (sw.Elapsed < timeout)
        {
            if (!WorkerAlive())
            {
                return true;
            }

            Thread.Sleep(200);
        }

        return !WorkerAlive();
    }

    private static bool WorkerAlive()
    {
        try
        {
            if (!Mutex.TryOpenExisting(WorkerPipeContract.WorkerMutexName, out Mutex? mutex))
            {
                return false;
            }

            mutex?.Dispose();
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool TryMoveEntries(string source, string destination, out string error)
    {
        error = string.Empty;

        if (!Directory.Exists(source))
        {
            return true;
        }

        try
        {
            Directory.CreateDirectory(destination);

            foreach (string file in Directory.EnumerateFiles(source))
            {
                // 记录与预选提示是引导文件，搬过去会指回旧路径，由 Commit 重写。
                if (IsBootstrapFile(file))
                {
                    continue;
                }

                MoveFile(file, Path.Combine(destination, Path.GetFileName(file)));
            }

            foreach (string directory in Directory.EnumerateDirectories(source))
            {
                MoveDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"搬移数据失败：{ex.Message}";
            return false;
        }
    }

    private static void MoveFile(string source, string destination)
    {
        try
        {
            File.Move(source, destination, overwrite: true);
        }
        catch (IOException)
        {
            // 跨卷：复制成功之后才删源。
            File.Copy(source, destination, overwrite: true);
            File.Delete(source);
        }
    }

    private static void MoveDirectory(string source, string destination)
    {
        try
        {
            Directory.Move(source, destination);
            return;
        }
        catch (IOException)
        {
            // 目标已存在或跨卷：逐层合并搬。
        }

        Directory.CreateDirectory(destination);

        foreach (string file in Directory.EnumerateFiles(source))
        {
            MoveFile(file, Path.Combine(destination, Path.GetFileName(file)));
        }

        foreach (string directory in Directory.EnumerateDirectories(source))
        {
            MoveDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
        }

        Directory.Delete(source, recursive: true);
    }

    private static void TryRemoveEmptyDirectory(string oldRoot, string newRoot)
    {
        try
        {
            if (SamePath(oldRoot, newRoot) || !Directory.Exists(oldRoot))
            {
                return;
            }

            if (Directory.EnumerateFileSystemEntries(oldRoot).Any())
            {
                return;
            }

            Directory.Delete(oldRoot);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine($"[DataLocation] 清理旧目录失败：{ex.Message}");
        }
    }

    private static bool HasData(string directory)
    {
        try
        {
            return Directory.Exists(directory)
                   && Directory.EnumerateFileSystemEntries(directory)
                       .Any(entry => !IsBootstrapFile(entry));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static bool IsBootstrapFile(string path) =>
        AppDataRoot.IsBootstrapFile(Path.GetFileName(path));

    private static bool SamePath(string left, string right) =>
        string.Equals(
            Path.GetFullPath(left).TrimEnd('\\'),
            Path.GetFullPath(right).TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase);

    private static bool IsInside(string candidate, string parent)
    {
        string prefix = Path.GetFullPath(parent).TrimEnd('\\') + "\\";
        string value = Path.GetFullPath(candidate).TrimEnd('\\') + "\\";

        return value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}
