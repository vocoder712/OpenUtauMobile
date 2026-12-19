using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using NuGet.Versioning;
using OpenUtauMobile.Helpers;
using OpenUtauMobile.Plugin.Abstractions;

namespace OpenUtauMobile.Services;

/// <summary>无须加载 DLL 即可取得的发布身份和宿主能力键。</summary>
internal sealed record PluginAssemblyIdentity(string PackageId, string AssemblyName, NuGetVersion Version,
    Guid ModuleId, int? ContractVersion, string? PluginId, HashSet<(string Kind, string Id)> Capabilities)
{
    internal static PluginAssemblyIdentity Read(Stream source)
    {
        using PEReader pe = new(source, PEStreamOptions.LeaveOpen);
        if (!pe.HasMetadata || pe.PEHeaders.CorHeader == null) throw new BadImageFormatException();
        MetadataReader reader = pe.GetMetadataReader();
        if (!reader.IsAssembly) throw new BadImageFormatException();
        AssemblyDefinition assembly = reader.GetAssemblyDefinition();
        string assemblyName = reader.GetString(assembly.Name);
        string? packageId = null;
        string? version = null;
        string? productVersion = null;
        string? pluginId = null;
        int? contractVersion = null;
        foreach (CustomAttributeHandle handle in assembly.GetCustomAttributes())
        {
            CustomAttribute attribute = reader.GetCustomAttribute(handle);
            switch (AttributeType(reader, attribute))
            {
                case ("System.Reflection", "AssemblyMetadataAttribute"):
                    BlobReader metadata = Arguments(reader, attribute);
                    string? key = metadata.ReadSerializedString();
                    string? value = metadata.ReadSerializedString();
                    switch (key)
                    {
                        case "OpenUtauMobile.PackageId": packageId = value ?? ""; break;
                        case "OpenUtauMobile.PluginVersion": version = value ?? ""; break;
                        case "OpenUtauMobile.PluginId": pluginId = value ?? ""; break;
                    }
                    break;
                case ("OpenUtauMobile.Plugin.Abstractions", "SingerPluginAttribute"):
                    BlobReader entry = Arguments(reader, attribute);
                    _ = entry.ReadSerializedString();
                    contractVersion = entry.ReadInt32();
                    break;
                case ("System.Reflection", "AssemblyInformationalVersionAttribute"):
                    BlobReader information = Arguments(reader, attribute);
                    productVersion = information.ReadSerializedString();
                    break;
            }
        }
        if (version == null && NuGetVersion.TryParse(productVersion, out var product)) version = product.ToFullString();
        if (string.IsNullOrWhiteSpace(assemblyName) || string.IsNullOrWhiteSpace(packageId ?? assemblyName) ||
            !NuGetVersion.TryParse(version ?? assembly.Version.ToString(), out NuGetVersion? parsedVersion) ||
            pluginId is not null && string.IsNullOrWhiteSpace(pluginId))
            throw new BadImageFormatException();

        HashSet<(string Kind, string Id)> capabilities = [];
        if (pluginId is not null) capabilities.Add(("plugin", pluginId));
        foreach (TypeDefinitionHandle handle in reader.TypeDefinitions)
        {
            TypeDefinition type = reader.GetTypeDefinition(handle);
            if ((type.Attributes & TypeAttributes.Abstract) != 0 || !IsExported(reader, type)) continue;
            if (PluginInformationService.DerivesFrom(reader, type.BaseType, "OpenUtau.Api", "Phonemizer"))
                capabilities.Add(("phonemizer", FullName(reader, type)));
            foreach (CustomAttributeHandle attributeHandle in type.GetCustomAttributes())
            {
                CustomAttribute attribute = reader.GetCustomAttribute(attributeHandle);
                if (AttributeType(reader, attribute) != ("OpenUtau.Core.Render", "RendererAttribute")) continue;
                BlobReader arguments = Arguments(reader, attribute);
                if (arguments.ReadSerializedString() is { Length: > 0 } name)
                    capabilities.Add(("renderer", name));
            }
        }
        return new(packageId ?? assemblyName, assemblyName, parsedVersion, reader.GetGuid(reader.GetModuleDefinition().Mvid),
            contractVersion, pluginId, capabilities);
    }

    internal static PluginAssemblyIdentity Read(string path)
    {
        using FileStream stream = File.OpenRead(path);
        return Read(stream);
    }

    internal void ValidateForInstall()
    {
        if (ContractVersion is int version &&
            (version < SingerPluginContract.MinimumCompatibleVersion || version > SingerPluginContract.Version))
            throw new InvalidDataException(string.Format(L.S("PluginManager.UnsupportedContract"),
                version, SingerPluginContract.MinimumCompatibleVersion, SingerPluginContract.Version));
    }

    internal string? ConflictWith(PluginAssemblyIdentity other)
    {
        if (StringComparer.OrdinalIgnoreCase.Equals(AssemblyName, other.AssemblyName)) return AssemblyName;
        foreach (var capability in Capabilities)
            if (other.Capabilities.Contains(capability)) return capability.Id;
        return null;
    }

    private static bool IsExported(MetadataReader reader, TypeDefinition type) =>
        (type.Attributes & TypeAttributes.VisibilityMask) switch
        {
            TypeAttributes.Public => true,
            TypeAttributes.NestedPublic => IsExported(reader, reader.GetTypeDefinition(type.GetDeclaringType())),
            _ => false,
        };

    private static string FullName(MetadataReader reader, TypeDefinition type)
    {
        string name = reader.GetString(type.Name);
        if (!type.GetDeclaringType().IsNil)
            return FullName(reader, reader.GetTypeDefinition(type.GetDeclaringType())) + "+" + name;
        string typeNamespace = reader.GetString(type.Namespace);
        return typeNamespace.Length == 0 ? name : typeNamespace + "." + name;
    }

    private static (string Namespace, string Name) AttributeType(MetadataReader reader, CustomAttribute attribute)
    {
        if (attribute.Constructor.Kind != HandleKind.MemberReference) return default;
        EntityHandle parent = reader.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
        if (parent.Kind != HandleKind.TypeReference) return default;
        TypeReference type = reader.GetTypeReference((TypeReferenceHandle)parent);
        return (reader.GetString(type.Namespace), reader.GetString(type.Name));
    }

    private static BlobReader Arguments(MetadataReader reader, CustomAttribute attribute)
    {
        BlobReader blob = reader.GetBlobReader(attribute.Value);
        if (blob.ReadUInt16() != 1) throw new BadImageFormatException();
        return blob;
    }
}
