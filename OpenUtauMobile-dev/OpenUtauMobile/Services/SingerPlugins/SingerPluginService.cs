using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.IO;
using OpenUtau.Core;
using OpenUtauMobile.Plugin.Abstractions;
using Serilog;

namespace OpenUtauMobile.Services.SingerPlugins
{
    /// <summary>加载版本化歌手入口，隔离失败插件，不执行发现、安装或设置操作。</summary>
    public static class SingerPluginService
    {
        private static readonly object gate = new();
        private static readonly HashSet<Assembly> attempted = [];
        private static ImmutableArray<PluginDiagnostic> diagnostics = [];

        /// <summary>供 Mobile 各子系统读取的统一能力目录。</summary>
        public static SingerPluginRegistry Registry { get; } = new();

        /// <summary>登记失败的诊断快照，保留程序集位置与原始错误消息。</summary>
        public static ImmutableArray<PluginDiagnostic> Diagnostics
        {
            get
            {
                lock (gate)
                {
                    return diagnostics;
                }
            }
        }

        /// <summary>在 Core 扫描外部 DLL 前固定契约依赖的程序集身份。</summary>
        public static void EnsureContractsLoaded()
        {
            _ = typeof(ISingerPlugin).Assembly.GetName();
        }

        /// <summary>在 Core 加载 DLL 前校验歌手插件声明，传统插件沿用 Core 的扫描规则。</summary>
        internal static bool ShouldLoadFile(string path)
        {
            using FileStream stream = File.OpenRead(path);
            using PEReader pe = new(stream);
            MetadataReader reader;
            try
            {
                if (!pe.HasMetadata) return true;
                reader = pe.GetMetadataReader();
            }
            catch (BadImageFormatException)
            {
                // 由 Core 处理不具备可读 .NET 元数据的文件。
                return true;
            }
            if (!reader.IsAssembly || ReadContractVersion(reader) is not int version
                || GetVersionError(version) is not { } error) return true;

            AddLoadDiagnostic(path, error);
            return false;
        }

        /// <summary>在歌手首次发现及工程恢复之前调用；重复调用不会重新实例化入口。</summary>
        public static void Initialize()
        {
            EnsureContractsLoaded();
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (!PluginActivationService.ShouldInitialize(assembly))
                {
                    continue;
                }
                lock (gate)
                {
                    if (!attempted.Add(assembly))
                    {
                        continue;
                    }
                }
                try
                {
                    SingerPluginAttribute? attribute = assembly.GetCustomAttribute<SingerPluginAttribute>();
                    if (attribute == null)
                    {
                        if (assembly.GetCustomAttributesData().Any(data => data.AttributeType.FullName == typeof(SingerPluginAttribute).FullName))
                        {
                            throw new InvalidOperationException("插件使用了另一份契约程序集，请引用宿主提供的 OpenUtauMobile.Plugin.Abstractions。");
                        }
                        continue;
                    }
                    // 对已通过其他路径载入的程序集，在创建入口之前也要检查版本。
                    if (GetVersionError(attribute.ContractVersion) is { } versionError)
                    {
                        throw new NotSupportedException(versionError);
                    }
                    Type entry = attribute.EntryPoint;
                    if (entry.Assembly != assembly || !entry.IsVisible || entry.IsAbstract || entry.ContainsGenericParameters
                        || !typeof(ISingerPlugin).IsAssignableFrom(entry) || entry.GetConstructor(Type.EmptyTypes) == null)
                    {
                        throw new InvalidOperationException("歌手插件入口必须是当前程序集内实现 ISingerPlugin 的公开非抽象类型，并有公开无参构造函数。");
                    }
                    ISingerPlugin plugin = (ISingerPlugin)Activator.CreateInstance(entry)!;
                    if (PluginManagementService.ExpectedStartupPluginId(assembly.ManifestModule.ModuleVersionId) is { } expected
                        && plugin.Descriptor?.Id != expected)
                        throw new InvalidOperationException($"歌手插件 ID 与已安装的身份不符。预期 ID 为 {expected}。");
                    Registry.Register(plugin, assembly);
                }
                catch (Exception exception)
                {
                    Exception error = exception is TargetInvocationException { InnerException: { } inner } ? inner : exception;
                    string location = assembly.Location;
                    PluginDiagnostic diagnostic = new("plugin.registration.failed", error.Message,
                        Location: string.IsNullOrEmpty(location) ? assembly.FullName : location);
                    lock (gate)
                    {
                        diagnostics = diagnostics.Add(diagnostic);
                    }
                    Log.Error(error, "Failed to initialize singer plugin {Assembly}", diagnostic.Location);
                }
            }
            InspectUnloadedEntries();
        }

        /// <summary>只读检查未载入的声明入口，补充启动错误通知中的依赖及位数诊断。</summary>
        private static void InspectUnloadedEntries()
        {
            string root = PathManager.Inst.PluginsPath;
            if (!Directory.Exists(root)) return;
            HashSet<string> loaded = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            HashSet<Guid> loadedModules = [];
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (assembly.IsDynamic) continue;
                if (!string.IsNullOrEmpty(assembly.Location)) loaded.Add(Path.GetFullPath(assembly.Location));
                // Android 运行时可能返回映射后的 Location，模块标识仍能对应磁盘上的同一份程序集。
                loadedModules.Add(assembly.ManifestModule.ModuleVersionId);
            }
            try
            {
                EnumerationOptions options = new() { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = false };
                foreach (string path in Directory.EnumerateFiles(root, "*", options).Where(path => Path.GetExtension(path).Equals(".dll", StringComparison.OrdinalIgnoreCase)))
                {
                    if (!PluginActivationService.ShouldLoadFile(path)) continue;
                    if (loaded.Contains(Path.GetFullPath(path))) continue;
                    try
                    {
                        using FileStream stream = File.OpenRead(path);
                        using PEReader pe = new(stream);
                        if (!pe.HasMetadata) continue;
                        MetadataReader reader = pe.GetMetadataReader();
                        if (!reader.IsAssembly) continue;
                        if (loadedModules.Contains(reader.GetGuid(reader.GetModuleDefinition().Mvid))) continue;
                        if (ReadContractVersion(reader) is not int version) continue;
                        AddLoadDiagnostic(path, GetVersionError(version)
                            ?? $"插件程序集未能载入，请检查依赖及进程架构（{RuntimeInformation.ProcessArchitecture}）。");
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException or BadImageFormatException)
                    { AddLoadDiagnostic(path, error.Message); }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { AddLoadDiagnostic(root, error.Message); }
        }

        /// <summary>直接从声明读取版本，跳过以序列化类型名存储的入口参数。</summary>
        private static int? ReadContractVersion(MetadataReader reader)
        {
            foreach (CustomAttributeHandle handle in reader.GetAssemblyDefinition().GetCustomAttributes())
            {
                CustomAttribute attribute = reader.GetCustomAttribute(handle);
                if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
                MemberReference constructor = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
                if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
                TypeReference type = reader.GetTypeReference((TypeReferenceHandle)constructor.Parent);
                if (reader.GetString(type.Namespace) != typeof(SingerPluginAttribute).Namespace
                    || reader.GetString(type.Name) != nameof(SingerPluginAttribute)) continue;

                BlobReader value = reader.GetBlobReader(attribute.Value);
                if (value.ReadUInt16() != 1)
                {
                    throw new BadImageFormatException("歌手插件的入口声明格式无效。");
                }
                _ = value.ReadSerializedString();
                return value.ReadInt32();
            }
            return null;
        }

        /// <summary>检查宿主支持的闭区间，并为不兼容版本生成诊断。</summary>
        private static string? GetVersionError(int version) =>
            version is < SingerPluginContract.MinimumCompatibleVersion or > SingerPluginContract.Version
                ? $"歌手插件契约版本 {version} 不受支持，宿主支持范围为 [{SingerPluginContract.MinimumCompatibleVersion}, {SingerPluginContract.Version}]。"
                : null;

        private static void AddLoadDiagnostic(string path, string message)
        {
            lock (gate)
            {
                if (diagnostics.Any(item => item.Location == path)) return;
                diagnostics = diagnostics.Add(new("plugin.load.failed", message, Location: path));
            }
            Log.Error("Plugin assembly unavailable: {Location}: {Message}", path, message);
        }
    }
}
