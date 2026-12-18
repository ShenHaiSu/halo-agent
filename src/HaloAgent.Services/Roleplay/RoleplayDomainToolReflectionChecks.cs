using System.Reflection;

namespace HaloAgent.Services.Roleplay;

/// <summary>
/// 领域工具程序集的静态/反射扫描辅助：断言领域工具类型对
/// WorkspaceHistorySchema / SessionHistoryDb / GetWorkspaceDbPath 零引用。
/// 返回非空即表示发现越权引用，供测试直接断言为空。
/// </summary>
public static class RoleplayDomainToolReflectionChecks
{
    private const string DomainNamespace = "HaloAgent.Services.Roleplay";

    private static readonly string[] ForbiddenNames =
    {
        "WorkspaceHistorySchema",
        "SessionHistoryDb",
        "GetWorkspaceDbPath",
    };

    private const BindingFlags Declared =
        BindingFlags.Public
        | BindingFlags.NonPublic
        | BindingFlags.Instance
        | BindingFlags.Static
        | BindingFlags.DeclaredOnly;

    public static IReadOnlyList<string> ForbiddenReferencesInDomainAssembly()
    {
        var found = new List<string>();
        Assembly assembly = typeof(RoleplayDomainToolSet).Assembly;
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            types = ex.Types.Where(t => t != null).Cast<Type>().ToArray();
        }

        foreach (Type type in types.Where(t => t.Namespace == DomainNamespace))
        {
            string owner = type.FullName ?? type.Name;
            InspectType(type, owner, found);
            foreach (MethodInfo method in type.GetMethods(Declared))
            {
                InspectMethod(method, owner, found);
            }
            foreach (ConstructorInfo ctor in type.GetConstructors(Declared))
            {
                InspectMethod(ctor, owner, found);
            }
        }
        return found;
    }

    private static void InspectType(Type type, string owner, List<string> found)
    {
        CheckType(type.BaseType, owner, found);
        foreach (Type iface in type.GetInterfaces())
        {
            CheckType(iface, owner, found);
        }
        foreach (FieldInfo field in type.GetFields(Declared))
        {
            CheckType(field.FieldType, owner, found);
        }
        foreach (PropertyInfo property in type.GetProperties(Declared))
        {
            CheckType(property.PropertyType, owner, found);
        }
        foreach (EventInfo evt in type.GetEvents(Declared))
        {
            CheckType(evt.EventHandlerType, owner, found);
        }
        foreach (CustomAttributeData attribute in type.GetCustomAttributesData())
        {
            CheckType(attribute.AttributeType, owner, found);
        }
        if (type.IsGenericType)
        {
            foreach (Type arg in type.GetGenericArguments())
            {
                CheckType(arg, owner, found);
            }
        }
    }

    private static void InspectMethod(MethodBase method, string owner, List<string> found)
    {
        if (method is MethodInfo info)
        {
            CheckType(info.ReturnType, owner, found);
        }
        foreach (ParameterInfo parameter in method.GetParameters())
        {
            CheckType(parameter.ParameterType, owner, found);
        }
        if (method.IsGenericMethod)
        {
            foreach (Type arg in method.GetGenericArguments())
            {
                CheckType(arg, owner, found);
            }
        }

        MethodBody? body = null;
        try
        {
            body = method.GetMethodBody();
        }
        catch
        {
            // 无方法体（抽象/接口）跳过
        }
        if (body != null)
        {
            foreach (LocalVariableInfo local in body.LocalVariables)
            {
                CheckType(local.LocalType, owner, found);
            }
            foreach (ExceptionHandlingClause clause in body.ExceptionHandlingClauses)
            {
                // finally/fault/filter 子句没有 CatchType，只有 catch 子句可读，否则抛 InvalidOperationException。
                if (clause.Flags == ExceptionHandlingClauseOptions.Clause)
                {
                    CheckType(clause.CatchType, owner, found);
                }
            }
        }
    }

    private static void CheckType(Type? type, string owner, List<string> found)
    {
        if (type == null)
        {
            return;
        }
        if (
            ForbiddenNames.Any(n => string.Equals(type.Name, n, StringComparison.Ordinal))
            || (
                type.DeclaringType != null
                && ForbiddenNames.Any(n =>
                    string.Equals(type.DeclaringType.Name, n, StringComparison.Ordinal)
                )
            )
        )
        {
            found.Add(owner + " -> " + type.FullName);
        }
        if (type.HasElementType)
        {
            CheckType(type.GetElementType(), owner, found);
        }
        if (type.IsGenericType)
        {
            foreach (Type arg in type.GetGenericArguments())
            {
                CheckType(arg, owner, found);
            }
        }
    }
}
