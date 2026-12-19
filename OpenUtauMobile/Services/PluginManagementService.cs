using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using OpenUtau.Core;
using OpenUtau.Core.Util;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Projects;
using OpenUtauMobile.ViewModels;
using Serilog;

namespace OpenUtauMobile.Services;

public sealed record PluginFileEntry(string RelativePath, long Size, bool IsPendingDeletion)
{
    public string FileName => Path.GetFileName(RelativePath);
    public string SizeText => $"{Size / 1024d:N1} KB";
    public string? PendingVersion { get; init; }
    public bool IsPendingRestore { get; init; }
    public string? Conflict { get; init; }
}

/// <summary>确认页展示的安装决定及两个文件的摘要。</summary>
internal sealed record PluginInstallPlan(string RelativePath, string PackageId, string Version,
    string NewHash, string? CurrentVersion = null, string? CurrentHash = null, string? PluginId = null)
{
    internal bool IsUpdate => CurrentHash != null;
    internal bool AlreadyInstalled => CurrentHash == NewHash;
}

/// <summary>管理插件文件，不在安装或刷新时加载程序集。</summary>
public static partial class PluginManagementService
{
    private const string BuiltinFileName = "OpenUtau.Plugin.Builtin.dll";
    private static readonly SemaphoreSlim OperationGate = new(1, 1);
    internal static string Root => Path.GetFullPath(PathManager.Inst.PluginsPath);
    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public static IReadOnlyList<PluginFileEntry> ListFiles()
    {
        Directory.CreateDirectory(Root);
        HashSet<string> pending = ReadPendingDeletions();
        var updates = ReadUpdates().ToLookup(item => item.Update.RelativePath, PathComparer);
        EnumerationOptions options = new()
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = false,
            AttributesToSkip = 0,
        };
        return Directory.EnumerateFiles(Root, "*", options)
            .Where(path => string.Equals(Path.GetExtension(path), ".dll", StringComparison.OrdinalIgnoreCase))
            .Select(path =>
            {
                string relative = Path.GetRelativePath(Root, path);
                var update = updates[relative].FirstOrDefault().Update;
                return new PluginFileEntry(relative, new FileInfo(path).Length, pending.Contains(relative))
                {
                    PendingVersion = update?.Version,
                    IsPendingRestore = update?.RestorePrevious == true,
                    Conflict = startupConflicts.TryGetValue(relative, out string? conflict) ? conflict : null,
                };
            })
            .OrderBy(entry => entry.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>在询问信任前检查安装条件，仅读取元数据，不加载程序集。</summary>
    internal static PluginInstallPlan ValidateForInstall(string sourcePath)
    {
        using FileStream source = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return ValidateForInstall(sourcePath, source);
    }

    /// <summary>校验安装条件并返回目标路径，不写入插件目录。</summary>
    private static PluginInstallPlan ValidateForInstall(string sourcePath, Stream source)
    {
        string fileName = Path.GetFileName(sourcePath);
        if (!string.Equals(Path.GetExtension(fileName), ".dll", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L.S("PluginManager.InvalidAssembly"));
        if (string.Equals(fileName, BuiltinFileName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L.S("PluginManager.BuiltinNotAllowed"));

        PluginAssemblyIdentity incoming;
        try { incoming = PluginAssemblyIdentity.Read(source); }
        catch (BadImageFormatException exception) { throw new InvalidDataException(L.S("PluginManager.InvalidAssembly"), exception); }
        incoming.ValidateForInstall();
        if (string.Equals(incoming.AssemblyName, Path.GetFileNameWithoutExtension(BuiltinFileName), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(L.S("PluginManager.BuiltinNotAllowed"));
        var installed = ReadInstalled();
        (string Path, PluginAssemblyIdentity Identity)[] matches =
            [.. installed.Where(item => PackageComparer.Equals(item.Identity.PackageId, incoming.PackageId))];
        if (matches.Length > 1)
            throw new IOException(string.Format(L.S("PluginManager.PackageConflict"), incoming.PackageId,
                string.Join(", ", matches.Select(item => item.Path))));
        string relative = matches.Length == 1 ? matches[0].Path : fileName;
        string destination = ResolvePluginPath(relative);
        if (ReadPendingDeletions().Contains(relative))
            throw new IOException(L.S("PluginManager.UpdatePendingDeletion"));
        if (ReadUpdates().Any(item => PathComparer.Equals(item.Update.RelativePath, relative)))
            throw new IOException(L.S("PluginManager.UpdateAlreadyPending"));
        if (matches.Length == 0 && File.Exists(destination))
            throw new IOException(L.S("PluginManager.AlreadyExists"));
        RequireNoConflict(incoming, relative, installed);
        source.Position = 0;
        string newHash = Convert.ToHexString(SHA256.HashData(source));
        if (matches.Length == 0) return new(relative, incoming.PackageId, incoming.Version.ToFullString(), newHash);

        PluginAssemblyIdentity current = matches[0].Identity;
        string? pluginId = current.PluginId
            ?? (current.ContractVersion.HasValue ? PluginInformationService.KnownPluginId(relative, current.ModuleId) : null);
        if (incoming.Version < current.Version)
            throw new InvalidDataException(string.Format(L.S("PluginManager.Downgrade"), current.Version, incoming.Version));
        if (incoming.ContractVersion.HasValue != current.ContractVersion.HasValue ||
            pluginId != null && incoming.PluginId != null && pluginId != incoming.PluginId)
            throw new InvalidDataException(string.Format(L.S("PluginManager.PackageConflict"), incoming.PackageId, relative));
        return new(relative, incoming.PackageId, incoming.Version.ToFullString(), newHash,
            current.Version.ToFullString(), FileHash(destination), pluginId ?? incoming.PluginId);
    }

    /// <summary>重新校验并复制已获用户信任的插件，不加载程序集。</summary>
    internal static async Task InstallAsync(string sourcePath, PluginInstallPlan confirmed, LoadingPopupViewModel loading)
    {
        await OperationGate.WaitAsync();
        try { await InstallLockedAsync(sourcePath, confirmed, loading); }
        finally { OperationGate.Release(); }
    }

    private static async Task InstallLockedAsync(string sourcePath, PluginInstallPlan confirmed, LoadingPopupViewModel loading)
    {
        // TODO：补充 iOS 外部程序集执行能力和 Web 导入、加载链路的专门适配。
        await using FileStream source = new(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        loading.UpdateProgress(0, L.S("PluginManager.Checking"));
        // 确认期间源文件或安装状态可能变化，复制前再次检查。
        PluginInstallPlan plan = ValidateForInstall(sourcePath, source);
        if (plan != confirmed) throw new IOException(L.S("PluginManager.InstallChanged"));
        if (plan.AlreadyInstalled) return;
        string destination = ResolvePluginPath(plan.RelativePath);
        source.Position = 0;
        Directory.CreateDirectory(Root);

        // 临时文件不使用 DLL 扩展名，只有完整复制后才进入插件列表。
        string temporaryPath = Path.Combine(Root, $".{Guid.NewGuid():N}.installing");
        try
        {
            await using (FileStream target = new(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] buffer = new byte[81920];
                long copied = 0;
                int count;
                loading.UpdateProgress(10, L.S("PluginManager.Copying"));
                while ((count = await source.ReadAsync(buffer)) > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, count));
                    copied += count;
                    loading.UpdateProgress(10 + 85d * copied / source.Length);
                }
                await target.FlushAsync();
                if (!OperatingSystem.IsBrowser()) target.Flush(flushToDisk: true);
            }
            if (FileHash(temporaryPath) != plan.NewHash) throw new IOException(L.S("PluginManager.InstallChanged"));
            if (plan.IsUpdate)
            {
                StageUpdate(plan, temporaryPath);
                loading.UpdateProgress(95, L.S("PluginManager.Completed"));
                return;
            }
            File.Move(temporaryPath, destination);
            try
            {
                await PluginActivationService.SetEnabledAsync(Path.GetRelativePath(Root, destination), true);
            }
            catch
            {
                // 名单保存失败时撤销本次新文件，避免安装失败却残留无法再次安装的文件。
                DeletePluginFile(destination);
                throw;
            }
            loading.UpdateProgress(95, L.S("PluginManager.Completed"));
        }
        finally
        {
            if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
        }
    }

    /// <summary>等待删除任务持久化，插件文件统一在下次启动加载前删除。</summary>
    public static Task ScheduleDeletionAsync(string relativePath)
    {
        return UpdatePendingDeletionAsync(relativePath, delete: true);
    }

    /// <summary>等待取消标记持久化，不修改插件文件。</summary>
    public static Task CancelDeletionAsync(string relativePath)
    {
        return UpdatePendingDeletionAsync(relativePath, delete: false);
    }

    /// <summary>串行读取和修改删除队列，避免并发登记或取消覆盖彼此。</summary>
    private static async Task UpdatePendingDeletionAsync(string relativePath, bool delete)
    {
        await OperationGate.WaitAsync();
        try
        {
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                string path = ResolvePluginPath(relativePath);
                HashSet<string> pending = ReadPendingDeletions();
                string normalized = Path.GetRelativePath(Root, path);
                if (delete && ReadUpdates().Any(item => PathComparer.Equals(item.Update.RelativePath, normalized)))
                    throw new IOException(L.S("PluginManager.UpdateAlreadyPending"));
                if (delete) pending.Add(normalized);
                else pending.Remove(normalized);
                await WritePendingDeletionsAsync(pending);
            });
        }
        finally
        {
            OperationGate.Release();
        }
    }

    private static void DeletePluginFile(string path)
    {
        // 用户已经确认删除；只读属性不应阻止删除，也不修改文件的访问权限。
        if (File.Exists(path))
        {
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
            }
        }
        File.Delete(path);
    }

    /// <summary>在插件扫描前等待队列消费持久化；文件删除只尝试一次，消费保存失败则不删除。</summary>
    public static async Task<int> ApplyPendingDeletionsAsync()
    {
        await OperationGate.WaitAsync();
        try
        {
            HashSet<string> pending = await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                HashSet<string> snapshot = ReadPendingDeletions();
                // 必须先确认队列已消费，再删除文件，避免保存失败后下次启动重复执行。
                if (snapshot.Count > 0)
                {
                    List<string> enabled = [.. Preferences.Default.EnabledPlugins.Where(path => !snapshot.Contains(path))];
                    await PreferencesWriter.Inst.SaveAsync(preferences =>
                    {
                        preferences.PendingPluginDeletions = [];
                        preferences.EnabledPlugins = [.. enabled];
                    });
                }
                return snapshot;
            });
            if (pending.Count == 0) return 0;
            return await Task.Run(() =>
            {
                int failures = 0;
                foreach (string relativePath in pending)
                {
                    try
                    {
                        DeletePluginFile(ResolvePluginPath(relativePath));
                    }
                    catch (Exception exception)
                    {
                        failures++;
                        Log.Warning(exception, "Failed to delete pending plugin {Plugin}", relativePath);
                    }
                }
                return failures;
            });
        }
        catch (Exception exception)
        {
            Log.Error(exception, "Failed to process pending plugin deletions");
            return 1;
        }
        finally
        {
            OperationGate.Release();
        }
    }

    private static HashSet<string> ReadPendingDeletions()
    {
        return [with(Preferences.Default.PendingPluginDeletions ?? [], PathComparer)];
    }

    /// <summary>仅在保存成功后发布新列表，保存失败保留原有状态并传播实际异常。</summary>
    private static Task WritePendingDeletionsAsync(HashSet<string> pending)
    {
        List<string> paths = [.. pending.OrderBy(path => path, PathComparer)];
        return PreferencesWriter.Inst.SaveAsync(preferences => preferences.PendingPluginDeletions = [.. paths]);
    }

    internal static string ResolvePluginPath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        string path = Path.GetFullPath(Path.Combine(Root, relativePath));
        string prefix = Path.TrimEndingDirectorySeparator(Root) + Path.DirectorySeparatorChar;
        if (Path.IsPathRooted(relativePath) || !path.StartsWith(prefix,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            || !string.Equals(Path.GetExtension(path), ".dll", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Invalid plugin path.");
        return path;
    }
}
