using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace Dmm;

public static class Metadata
{
    private const string PluginAttributeTypeName = "BepInEx.BepInPlugin";

    public static PluginInfo[] Scan(string dll)
    {
        if (string.IsNullOrWhiteSpace(dll))
            throw new InvalidOperationException("DLL 路径不能为空。");

        try
        {
            using var stream = new FileStream(dll, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var pe = new PEReader(stream, PEStreamOptions.PrefetchMetadata);
            if (!pe.HasMetadata)
                return Array.Empty<PluginInfo>();

            MetadataReader reader;
            try
            {
                reader = pe.GetMetadataReader();
            }
            catch (BadImageFormatException ex)
            {
                throw new InvalidOperationException($"DLL 的托管元数据已损坏：{dll}", ex);
            }

            return ScanMetadata(reader, dll);
        }
        catch (BadImageFormatException ex)
        {
            throw new InvalidOperationException($"DLL 不是有效的 PE 文件或托管元数据已损坏：{dll}", ex);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException($"读取 DLL 失败：{dll}。{ex.Message}", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new InvalidOperationException($"无权读取 DLL：{dll}。{ex.Message}", ex);
        }
    }

    private static PluginInfo[] ScanMetadata(MetadataReader reader, string dll)
    {
        var plugins = new List<PluginInfo>();
        foreach (TypeDefinitionHandle typeHandle in reader.TypeDefinitions)
        {
            TypeDefinition type = reader.GetTypeDefinition(typeHandle);
            foreach (CustomAttributeHandle attributeHandle in type.GetCustomAttributes())
            {
                CustomAttribute attribute = reader.GetCustomAttribute(attributeHandle);
                if (!IsBepInPluginConstructor(reader, attribute.Constructor))
                    continue;

                plugins.Add(ReadPluginInfo(reader, attribute, type, dll));
            }
        }

        return plugins.ToArray();
    }

    private static bool IsBepInPluginConstructor(MetadataReader reader, EntityHandle constructor)
    {
        switch (constructor.Kind)
        {
            case HandleKind.MethodDefinition:
            {
                MethodDefinition method = reader.GetMethodDefinition((MethodDefinitionHandle)constructor);
                if (reader.GetString(method.Name) != ".ctor")
                    return false;
                return IsBepInPluginType(reader, method.GetDeclaringType());
            }
            case HandleKind.MemberReference:
            {
                MemberReference member = reader.GetMemberReference((MemberReferenceHandle)constructor);
                if (member.GetKind() != MemberReferenceKind.Method)
                    return false;
                if (reader.GetString(member.Name) != ".ctor")
                    return false;
                return IsBepInPluginType(reader, member.Parent);
            }
            default:
                return false;
        }
    }

    private static bool IsBepInPluginType(MetadataReader reader, EntityHandle handle)
    {
        switch (handle.Kind)
        {
            case HandleKind.TypeDefinition:
            {
                TypeDefinition type = reader.GetTypeDefinition((TypeDefinitionHandle)handle);
                return GetFullName(reader, type.Namespace, type.Name) == PluginAttributeTypeName;
            }
            case HandleKind.TypeReference:
            {
                TypeReference type = reader.GetTypeReference((TypeReferenceHandle)handle);
                return GetFullName(reader, type.Namespace, type.Name) == PluginAttributeTypeName;
            }
            default:
                return false;
        }
    }

    private static string GetFullName(MetadataReader reader, StringHandle namespaceHandle, StringHandle nameHandle)
    {
        string ns = reader.GetString(namespaceHandle);
        string name = reader.GetString(nameHandle);
        return string.IsNullOrEmpty(ns) ? name : ns + "." + name;
    }

    private static PluginInfo ReadPluginInfo(
        MetadataReader reader,
        CustomAttribute attribute,
        TypeDefinition type,
        string dll)
    {
        string typeName = GetFullName(reader, type.Namespace, type.Name);

        if (attribute.Value.IsNil)
            throw new InvalidOperationException($"DLL {dll} 中类型 {typeName} 的 BepInPlugin 特性缺少元数据 blob，已阻断。");

        BlobReader blob;
        try
        {
            blob = reader.GetBlobReader(attribute.Value);
        }
        catch (BadImageFormatException ex)
        {
            throw new InvalidOperationException($"DLL {dll} 中类型 {typeName} 的 BepInPlugin 特性 blob 无效，已阻断。", ex);
        }

        if (blob.RemainingBytes < sizeof(ushort))
            throw new InvalidOperationException($"DLL {dll} 中类型 {typeName} 的 BepInPlugin 特性 blob 缺少序言，已阻断。");

        ushort prolog = blob.ReadUInt16();
        if (prolog != 0x0001)
            throw new InvalidOperationException(
                $"DLL {dll} 中类型 {typeName} 的 BepInPlugin 特性 blob 序言无效（0x{prolog:X4}），已阻断。");

        string? guid;
        string? name;
        string? version;
        try
        {
            guid = blob.ReadSerializedString();
            name = blob.ReadSerializedString();
            version = blob.ReadSerializedString();
        }
        catch (BadImageFormatException ex)
        {
            throw new InvalidOperationException(
                $"DLL {dll} 中类型 {typeName} 的 BepInPlugin 特性 blob 无法读取三个字符串，已阻断。", ex);
        }

        var missing = new List<string>(3);
        if (string.IsNullOrWhiteSpace(guid))
            missing.Add("Guid");
        if (string.IsNullOrWhiteSpace(name))
            missing.Add("Name");
        if (string.IsNullOrWhiteSpace(version))
            missing.Add("Version");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"DLL {dll} 中类型 {typeName} 的 BepInPlugin 特性包含空属性（{string.Join("、", missing)}），已阻断。");
        }

        return new PluginInfo(guid!, name!, version!);
    }
}
