using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AgentHarness.Abstractions.Tools;

/// <summary>
/// 基于反射把普通 C# 方法包装成 <see cref="AIFunction"/>，自动生成 JSON Schema。
/// 这样业务代码只需要写普通方法（类似 Microsoft.Extensions.AI 的 AIFunctionFactory）。
/// </summary>
public static class AIFunctionFactory
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static AIFunction Create(
        Delegate method,
        string? name = null,
        string? description = null,
        bool requiresApproval = false,
        string category = "general",
        bool parallelSafe = false,
        bool isSystem = false)
    {
        ArgumentNullException.ThrowIfNull(method);
        MethodInfo methodInfo = method.Method;
        ParameterInfo[] parameters = methodInfo.GetParameters();

        string toolName = name ?? ToSnakeCase(methodInfo.Name);
        JsonElement schema = BuildSchema(parameters);
        var target = method.Target;

        return new AIFunction(
            toolName,
            description,
            schema,
            (arguments, cancellationToken) => new ValueTask<object?>(InvokeCore(target, methodInfo, parameters, arguments, cancellationToken)),
            requiresApproval,
            category,
            parallelSafe,
            isSystem);
    }

    private static object? InvokeCore(
        object? target,
        MethodInfo methodInfo,
        ParameterInfo[] parameters,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        object?[] values = new object?[parameters.Length];

        for (int i = 0; i < parameters.Length; i++)
        {
            ParameterInfo parameter = parameters[i];
            if (parameter.ParameterType == typeof(CancellationToken))
            {
                values[i] = cancellationToken;
                continue;
            }

            if (parameter.ParameterType == typeof(AIFunctionArguments))
            {
                values[i] = arguments;
                continue;
            }

            if (!TryGetArgument(arguments, parameter.Name!, out JsonElement element))
            {
                if (parameter.HasDefaultValue)
                {
                    values[i] = parameter.DefaultValue;
                    continue;
                }

                throw new ArgumentException($"缺少必填参数 '{parameter.Name}'。");
            }

            values[i] = ConvertElement(element, parameter.ParameterType, parameter.Name!);
        }

        return methodInfo.Invoke(target, values);
    }

    private static bool TryGetArgument(AIFunctionArguments arguments, string name, out JsonElement element)
    {
        if (arguments.TryGetValue(name, out object? raw) && raw is not null)
        {
            if (raw is JsonElement json)
            {
                element = json;
                return true;
            }

            element = JsonSerializer.SerializeToElement(raw, SerializerOptions);
            return true;
        }

        if (arguments.Raw.ValueKind == JsonValueKind.Object)
        {
            foreach (JsonProperty property in arguments.Raw.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    element = property.Value;
                    return true;
                }
            }
        }

        element = default;
        return false;
    }

    private static object? ConvertElement(JsonElement element, Type targetType, string parameterName)
    {
        Type type = Nullable.GetUnderlyingType(targetType) ?? targetType;

        try
        {
            if (type == typeof(JsonElement))
            {
                return element.Clone();
            }

            if (element.ValueKind == JsonValueKind.Null)
            {
                return null;
            }

            if (type == typeof(string))
            {
                return element.ValueKind == JsonValueKind.String ? element.GetString() : element.GetRawText();
            }

            if (type == typeof(bool))
            {
                return element.ValueKind switch
                {
                    JsonValueKind.True => true,
                    JsonValueKind.False => false,
                    JsonValueKind.String => bool.Parse(element.GetString()!),
                    _ => element.GetBoolean(),
                };
            }

            if (type == typeof(int) || type == typeof(long) || type == typeof(double) || type == typeof(float) ||
                type == typeof(decimal) || type == typeof(short) || type == typeof(byte))
            {
                if (element.ValueKind == JsonValueKind.String)
                {
                    return Convert.ChangeType(element.GetString(), type);
                }

                return Convert.ChangeType(element.GetDouble(), type);
            }

            return JsonSerializer.Deserialize(element.GetRawText(), targetType, SerializerOptions);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidCastException or OverflowException)
        {
            throw new ArgumentException($"参数 '{parameterName}' 无法转换为 {targetType.Name}：{ex.Message}", ex);
        }
    }

    private static JsonElement BuildSchema(ParameterInfo[] parameters)
    {
        var properties = new JsonObject();
        var required = new JsonArray();

        foreach (ParameterInfo parameter in parameters)
        {
            if (parameter.ParameterType == typeof(CancellationToken) || parameter.ParameterType == typeof(AIFunctionArguments))
            {
                continue;
            }

            string name = parameter.Name!;
            properties[name] = BuildPropertySchema(parameter.ParameterType);
            if (!parameter.HasDefaultValue && Nullable.GetUnderlyingType(parameter.ParameterType) is null &&
                parameter.ParameterType.IsValueType)
            {
                required.Add(name);
            }
            else if (!parameter.HasDefaultValue)
            {
                required.Add(name);
            }
        }

        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = properties,
        };

        if (required.Count > 0)
        {
            schema["required"] = required;
        }

        return JsonSerializer.SerializeToElement(schema, SerializerOptions);
    }

    private static JsonNode BuildPropertySchema(Type type)
    {
        Type underlying = Nullable.GetUnderlyingType(type) ?? type;

        if (underlying == typeof(string) || underlying == typeof(char) || underlying == typeof(Uri) ||
            underlying == typeof(DateTime) || underlying == typeof(DateTimeOffset) || underlying == typeof(TimeSpan) ||
            underlying == typeof(Guid))
        {
            return new JsonObject { ["type"] = "string" };
        }

        if (underlying == typeof(bool))
        {
            return new JsonObject { ["type"] = "boolean" };
        }

        if (underlying == typeof(int) || underlying == typeof(long) || underlying == typeof(short) || underlying == typeof(byte))
        {
            return new JsonObject { ["type"] = "integer" };
        }

        if (underlying == typeof(double) || underlying == typeof(float) || underlying == typeof(decimal))
        {
            return new JsonObject { ["type"] = "number" };
        }

        if (underlying.IsEnum)
        {
            var values = new JsonArray();
            foreach (string enumName in Enum.GetNames(underlying))
            {
                values.Add(enumName);
            }

            return new JsonObject { ["type"] = "string", ["enum"] = values };
        }

        if (underlying.IsArray)
        {
            return new JsonObject
            {
                ["type"] = "array",
                ["items"] = BuildPropertySchema(underlying.GetElementType()!),
            };
        }

        Type? enumerable = underlying.IsGenericType
            ? underlying.GetGenericTypeDefinition() == typeof(IEnumerable<>) ||
              underlying.GetGenericTypeDefinition() == typeof(IList<>) ||
              underlying.GetGenericTypeDefinition() == typeof(List<>) ||
              underlying.GetGenericTypeDefinition() == typeof(IReadOnlyList<>) ||
              underlying.GetGenericTypeDefinition() == typeof(IReadOnlyCollection<>)
                ? underlying.GetGenericArguments()[0]
                : null
            : null;

        if (enumerable is not null)
        {
            return new JsonObject
            {
                ["type"] = "array",
                ["items"] = BuildPropertySchema(enumerable),
            };
        }

        if (underlying == typeof(JsonElement))
        {
            return new JsonObject { ["type"] = "object" };
        }

        return new JsonObject { ["type"] = "object" };
    }

    private static string ToSnakeCase(string name)
    {
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (char.IsUpper(c))
            {
                if (i > 0)
                {
                    sb.Append('_');
                }

                sb.Append(char.ToLowerInvariant(c));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }
}
