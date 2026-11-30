using System.Text;

namespace MiniArch.Core;

/// <summary>
/// Shared codec and validation rules for component type schema names.
/// </summary>
internal static class ComponentSchemaCodec
{
    internal const int MaxSchemaNameUtf8Bytes = 16 * 1024;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static string GetSchemaName(Type componentType)
    {
        return componentType.AssemblyQualifiedName ?? componentType.FullName ?? componentType.Name;
    }

    internal static void WriteSchemaName(BinaryWriter writer, Type componentType)
    {
        WriteSchemaName(writer, GetSchemaName(componentType));
    }

    internal static void WriteSchemaName(BinaryWriter writer, string schemaName)
    {
        var bytes = StrictUtf8.GetBytes(schemaName);
        if (bytes.Length > MaxSchemaNameUtf8Bytes)
        {
            throw new InvalidOperationException(
                $"Component schema name is {bytes.Length} UTF-8 bytes, which exceeds " +
                $"the maximum supported length of {MaxSchemaNameUtf8Bytes} bytes.");
        }

        writer.Write7BitEncodedInt(bytes.Length);
        writer.Write(bytes);
    }

    internal static string ReadSchemaName(BinaryReader reader, string context)
    {
        int byteCount;
        try
        {
            byteCount = reader.Read7BitEncodedInt();
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException($"{context} schema name length is malformed.", ex);
        }

        // A five-byte encoding can decode to a negative int.
        if ((uint)byteCount > MaxSchemaNameUtf8Bytes)
        {
            throw new InvalidDataException(
                $"{context} schema name length ({byteCount} UTF-8 bytes) exceeds " +
                $"the maximum supported length of {MaxSchemaNameUtf8Bytes} bytes.");
        }

        var bytes = reader.ReadBytes(byteCount);
        if (bytes.Length != byteCount)
        {
            throw new InvalidDataException(
                $"{context} schema name is truncated: expected {byteCount} byte(s), got {bytes.Length}.");
        }

        try
        {
            return StrictUtf8.GetString(bytes);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException($"{context} schema name is not valid UTF-8.", ex);
        }
    }

    internal static Type ResolveSchemaType(string schemaName, string context)
    {
        var type = Type.GetType(schemaName, throwOnError: false);
        if (type is null)
        {
            throw new InvalidDataException(
                $"{context}: Could not resolve type '{schemaName}'. " +
                "Ensure the defining assembly is loaded and the name is correct.");
        }

        return type;
    }

    internal static void EnsureImportableComponentType(Type componentType, string schemaName, string context)
    {
        if (componentType.ContainsGenericParameters)
        {
            throw new InvalidDataException(
                $"{context}: Type '{schemaName}' contains open generic parameters " +
                "and cannot be used as a component type.");
        }

        if (!componentType.IsValueType)
        {
            throw new InvalidDataException(
                $"{context}: Type '{schemaName}' is not a value type " +
                "and cannot be used as a component type.");
        }

        if (componentType.IsByRefLike)
        {
            throw new InvalidDataException(
                $"{context}: Type '{schemaName}' is by-ref-like " +
                "and cannot be used as a component type.");
        }

        if (componentType == typeof(void) || Nullable.GetUnderlyingType(componentType) is not null)
        {
            throw new InvalidDataException(
                $"{context}: Type '{schemaName}' is not an unmanaged struct " +
                "and cannot be used as a component type.");
        }

        if (ComponentLayout.IsManaged(componentType))
        {
            throw new InvalidDataException(
                $"{context}: Type '{schemaName}' contains managed references " +
                "and cannot be used as a component type.");
        }
    }

    internal static string GetDisplayName(Type type) => type.FullName ?? type.Name;
}
