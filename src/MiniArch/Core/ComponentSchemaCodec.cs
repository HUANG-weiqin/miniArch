namespace MiniArch.Core;

/// <summary>
/// Shared rules for component type schema names.
/// </summary>
internal static class ComponentSchemaCodec
{
    internal const int MaxSchemaNameUtf8Bytes = 16 * 1024;

    internal static string GetSchemaName(Type componentType)
    {
        return componentType.AssemblyQualifiedName ?? componentType.FullName ?? componentType.Name;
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

    internal static string GetDisplayName(Type type) => type.FullName ?? type.Name;
}
