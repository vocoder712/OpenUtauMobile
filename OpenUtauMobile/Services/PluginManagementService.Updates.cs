using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using OpenUtau.Api;
using OpenUtau.Core;
using OpenUtau.Core.Render;
using OpenUtau.Core.Util;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Services.Projects;
using OpenUtauMobile.Services.SingerPlugins;
using Serilog;

namespace OpenUtauMobile.Services;

public static partial class PluginManagementService
{
    private static StringComparer PackageComparer => StringComparer.OrdinalIgnoreCase;
    private static string UpdatesPath => Path.Combine(Root, ".updates");
    private static Dictionary<string, string> startupConflicts = new(PathComparer);
    private static Dictionary<Guid, string> startupPluginIds = [];
    internal static bool HasPendingUpdates => ReadUpdates().Any();

    private sealed record PendingUpdate(string RelativePath, string Version, string OldHash, string NewHash,
        string? PluginId, bool RestorePrevious = false);

    private static IEnumerable<(string Record, PendingUpdate Update)> ReadUpdates()
    {
        if (!Directory.Exists(UpdatesPath)) yield break;
        foreach (string record in Directory.EnumerateFiles(UpdatesPath, "*.json"))
        {
            PendingUpdate? update = null;
            try { update = Json.Deserialize<PendingUpdate>(File.ReadAllText(record)); }
            catch (Exception exception) { Log.Warning(exception, "Failed to read pending plugin update {Record}", record); }
            if (update != null) yield return (record, update);
        }
    }

    private static string FileHash(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static List<(string Path, PluginAssemblyIdentity Identity)> ReadInstalled()
    {
        List<(string, PluginAssemblyIdentity)> installed = [];
        foreach (PluginFileEntry file in ListFiles())
        {
            if (ReadInstalledIdentity(file.RelativePath) is { } identity)
                installed.Add((file.RelativePath, identity));
        }
        return installed;
    }

    /// <summary>读取已安装 DLL 的显示和升级身份，保留无法读取的文件条目供用户管理。</summary>
    internal static PluginAssemblyIdentity? ReadInstalledIdentity(string relativePath)
    {
        try { return PluginAssemblyIdentity.Read(ResolvePluginPath(relativePath)); }
        catch (Exception exception) when (exception is BadImageFormatException or IOException or UnauthorizedAccessException)
        {
            Log.Debug(exception, "Failed to inspect installed plugin {Plugin}", relativePath);
            return null;
        }
    }

    private static void RequireNoConflict(PluginAssemblyIdentity incoming, string target,
        List<(string Path, PluginAssemblyIdentity Identity)> installed)
    {
        foreach (var other in installed)
        {
            if (PathComparer.Equals(target, other.Path)) continue;
            string? conflict = PackageComparer.Equals(incoming.PackageId, other.Identity.PackageId)
                ? incoming.PackageId : incoming.ConflictWith(other.Identity);
            if (conflict != null)
                throw new InvalidDataException(string.Format(L.S("PluginManager.CapabilityConflict"), conflict, other.Path));
        }
    }

    /// <summary>启动扫描前隔离冲突文件，避免能力归属取决于枚举顺序。</summary>
    internal static void PrepareStartupConflicts()
    {
        var installed = ReadInstalled();
        HashSet<string> enabled = [with(Preferences.Default.EnabledPlugins, PathComparer)];
        Dictionary<string, string> conflicts = new(PathComparer);
        for (int i = 0; i < installed.Count; i++)
        {
            var left = installed[i];
            for (int j = i + 1; j < installed.Count; j++)
            {
                var right = installed[j];
                string? conflict = PackageComparer.Equals(left.Identity.PackageId, right.Identity.PackageId)
                    ? left.Identity.PackageId
                    : enabled.Contains(left.Path) && enabled.Contains(right.Path)
                        ? left.Identity.ConflictWith(right.Identity) : null;
                if (conflict == null) continue;
                conflicts.TryAdd(left.Path, string.Format(L.S("PluginManager.CapabilityConflict"), conflict, right.Path));
                conflicts.TryAdd(right.Path, string.Format(L.S("PluginManager.CapabilityConflict"), conflict, left.Path));
            }
        }
        startupConflicts = conflicts;
        var updates = ReadUpdates().ToLookup(item => item.Update.RelativePath, PathComparer);
        Dictionary<Guid, string> expectedIds = [];
        foreach (var item in installed)
        {
            string? id = updates[item.Path].FirstOrDefault().Update?.PluginId ?? item.Identity.PluginId;
            if (id != null) expectedIds.TryAdd(item.Identity.ModuleId, id);
        }
        startupPluginIds = expectedIds;
    }

    internal static bool HasStartupConflict(string relativePath) => startupConflicts.ContainsKey(relativePath);
    internal static string? ExpectedStartupPluginId(Guid moduleId) =>
        startupPluginIds.TryGetValue(moduleId, out string? id) ? id : null;

    /// <summary>将确认过的 DLL 和提交记录暂存到扫描范围外的文件名。</summary>
    private static void StageUpdate(PluginInstallPlan plan, string temporaryPath)
    {
        Directory.CreateDirectory(UpdatesPath);
        string record = Path.Combine(UpdatesPath, $"{Guid.NewGuid():N}.json");
        string payload = Payload(record);
        File.Move(temporaryPath, payload);
        try
        {
            WriteUpdate(record, new(plan.RelativePath, plan.Version, plan.CurrentHash!, plan.NewHash, plan.PluginId));
        }
        catch
        {
            File.Delete(payload);
            throw;
        }
    }

    private static string Payload(string record) => Path.ChangeExtension(record, ".update");
    private static string Backup(string record) => Path.ChangeExtension(record, ".backup");
    private static void WriteUpdate(string record, PendingUpdate update) =>
        AtomicFileWriter.Write(record, writer => writer.Write(Json.Serialize(update)));

    /// <summary>在 DLL 加载前提交待更新文件或恢复上一版本。</summary>
    internal static async Task<int> ApplyPendingUpdatesAsync()
    {
        await OperationGate.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                int failures = 0;
                foreach (var item in ReadUpdates())
                {
                    try { ApplyUpdate(item.Record, item.Update); }
                    catch (Exception exception)
                    {
                        failures++;
                        Log.Warning(exception, "Failed to update plugin {Plugin}", item.Update.RelativePath);
                    }
                }
                return failures;
            });
        }
        finally { OperationGate.Release(); }
    }

    private static void ApplyUpdate(string record, PendingUpdate update)
    {
        string target = ResolvePluginPath(update.RelativePath);
        // 安装目录可能由用户管理，避免通过目录链接替换根目录之外的文件。
        for (string path = target; !PathComparer.Equals(path, Root); path = Path.GetDirectoryName(path)!)
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException(L.S("PluginManager.InstallChanged"));
        string backup = Backup(record);
        string hash = FileHash(target);
        if (update.RestorePrevious)
        {
            if (hash != update.OldHash)
            {
                if (hash != update.NewHash || FileHash(backup) != update.OldHash)
                    throw new IOException(L.S("PluginManager.InstallChanged"));
                File.Move(backup, target, overwrite: true);
            }
            ClearUpdate(record);
            return;
        }
        if (hash == update.NewHash) return;

        string payload = Payload(record);
        if (hash != update.OldHash || FileHash(payload) != update.NewHash ||
            ReadPendingDeletions().Contains(update.RelativePath))
            throw new IOException(L.S("PluginManager.InstallChanged"));
        PluginAssemblyIdentity incoming = PluginAssemblyIdentity.Read(payload);
        incoming.ValidateForInstall();
        RequireNoConflict(incoming, update.RelativePath, ReadInstalled());
        if (!File.Exists(backup))
        {
            // 保留原版直到新程序集完成启动登记。
            using FileStream original = File.OpenRead(target);
            using FileStream saved = new(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            original.CopyTo(saved);
            saved.Flush(flushToDisk: !OperatingSystem.IsBrowser());
        }
        if (FileHash(backup) != update.OldHash) throw new IOException(L.S("PluginManager.InstallChanged"));
        File.Move(payload, target, overwrite: true);
    }

    /// <summary>确认新程序集已加载，或将失败的升级标记为下次启动恢复。</summary>
    internal static async Task<int> FinishPendingUpdatesAsync()
    {
        await OperationGate.WaitAsync();
        try
        {
            return await Task.Run(() =>
            {
                int failures = 0;
                foreach (var item in ReadUpdates())
                {
                    try
                    {
                        if (item.Update.RestorePrevious) continue;
                        string target = ResolvePluginPath(item.Update.RelativePath);
                        if (!File.Exists(target) || FileHash(target) != item.Update.NewHash)
                        {
                            // 预提交失败，原安装文件仍然可用。
                            ClearUpdate(item.Record);
                            continue;
                        }
                        bool enabled = PluginActivationService.IsEnabled(item.Update.RelativePath);
                        if (!enabled || Loaded(PluginAssemblyIdentity.Read(target), item.Update.PluginId))
                        {
                            ClearUpdate(item.Record);
                            continue;
                        }
                        WriteUpdate(item.Record, item.Update with { RestorePrevious = true });
                        failures++;
                    }
                    catch (Exception exception)
                    {
                        failures++;
                        Log.Warning(exception, "Failed to finish plugin update {Plugin}", item.Update.RelativePath);
                    }
                }
                return failures;
            });
        }
        finally { OperationGate.Release(); }
    }

    private static bool Loaded(PluginAssemblyIdentity identity, string? expectedPluginId)
    {
        Assembly? loaded = identity.ContractVersion.HasValue
            ? SingerPluginService.Registry.Snapshot.Instances.Values.FirstOrDefault(item =>
                item.Assembly.ManifestModule.ModuleVersionId == identity.ModuleId &&
                (expectedPluginId == null || item.PluginId == expectedPluginId))?.Assembly
            : AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(assembly => !assembly.IsDynamic
                && assembly.ManifestModule.ModuleVersionId == identity.ModuleId);
        return loaded != null && identity.Capabilities.All(capability => capability.Kind switch
        {
            "phonemizer" => PhonemizerFactory.Get(capability.Id)?.type?.Assembly == loaded,
            "renderer" => Renderers.GetOrCreate(capability.Id)?.GetType().Assembly == loaded,
            _ => true,
        });
    }

    private static void ClearUpdate(string record)
    {
        File.Delete(Payload(record));
        File.Delete(Backup(record));
        File.Delete(record);
    }
}
