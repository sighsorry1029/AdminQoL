using System;
using System.Linq;
using System.Reflection;

namespace AdminQoL;

internal static class OptionalModReflection
{
    internal const BindingFlags PublicStatic = BindingFlags.Public | BindingFlags.Static;
    internal const BindingFlags NonPublicStatic = BindingFlags.NonPublic | BindingFlags.Static;
    internal const BindingFlags PublicInstance = BindingFlags.Public | BindingFlags.Instance;

    internal static Assembly? FindAssembly(string assemblyName)
    {
        return AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(assembly => string.Equals(assembly.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase));
    }

    internal static Type? GetType(Assembly? assembly, string typeName)
    {
        return assembly?.GetType(typeName);
    }

    internal static MethodInfo? GetPublicStaticMethod(Type? type, string methodName, int parameterCount, Type? firstParameterType = null)
    {
        return GetUniqueMethod(type, methodName, parameterCount, PublicStatic, firstParameterType);
    }

    internal static MethodInfo? GetNonPublicStaticMethod(Type? type, string methodName, int parameterCount)
    {
        return GetUniqueMethod(type, methodName, parameterCount, NonPublicStatic, null);
    }

    internal static FieldInfo? GetPublicStaticField(Type? type, string fieldName)
    {
        return type?.GetField(fieldName, PublicStatic);
    }

    internal static Exception UnwrapInvocation(Exception ex)
    {
        return ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
    }

    private static MethodInfo? GetUniqueMethod(Type? type, string methodName, int parameterCount, BindingFlags bindingFlags, Type? firstParameterType)
    {
        if (type == null)
        {
            return null;
        }

        MethodInfo[] matches = type.GetMethods(bindingFlags)
            .Where(method => string.Equals(method.Name, methodName, StringComparison.Ordinal) &&
                             method.GetParameters().Length == parameterCount &&
                             (firstParameterType == null ||
                              parameterCount > 0 && method.GetParameters()[0].ParameterType == firstParameterType))
            .ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }
}
