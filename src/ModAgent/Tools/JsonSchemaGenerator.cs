using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ModAgent.Tools
{
    /// <summary>
    /// Generates OpenAI-compatible JSON Schema objects for tool method signatures via reflection.
    /// </summary>
    public static class JsonSchemaGenerator
    {
        public static JObject GenerateForMethod(MethodInfo method)
        {
            if (method == null)
            {
                throw new ArgumentNullException(nameof(method));
            }

            var properties = new JObject();
            var required = new JArray();

            foreach (ParameterInfo param in method.GetParameters())
            {
                if (param.ParameterType == typeof(CancellationToken))
                {
                    continue;
                }

                string paramName = param.Name ?? $"arg{param.Position}";
                var visited = new HashSet<Type>();
                JObject propSchema = GenerateForType(param.ParameterType, visited);

                var paramAttr = param.GetCustomAttribute<ToolParamAttribute>();
                if (paramAttr != null && !string.IsNullOrWhiteSpace(paramAttr.Description))
                {
                    propSchema["description"] = paramAttr.Description;
                }

                bool isNullableType = Nullable.GetUnderlyingType(param.ParameterType) != null;
                bool isOptional = param.HasDefaultValue || param.IsOptional || isNullableType || (paramAttr != null && !paramAttr.Required);

                if (param.HasDefaultValue && param.DefaultValue != null && !(param.DefaultValue is DBNull))
                {
                    Type effectiveType = Nullable.GetUnderlyingType(param.ParameterType) ?? param.ParameterType;
                    if (effectiveType.IsEnum)
                    {
                        propSchema["default"] = param.DefaultValue.ToString();
                    }
                    else
                    {
                        propSchema["default"] = JToken.FromObject(param.DefaultValue);
                    }
                }

                properties[paramName] = propSchema;

                if (!isOptional)
                {
                    required.Add(paramName);
                }
            }

            var root = new JObject
            {
                ["type"] = "object",
                ["properties"] = properties
            };

            if (required.Count > 0)
            {
                root["required"] = required;
            }

            return root;
        }

        public static JObject GenerateForType(Type type)
        {
            if (type == null)
            {
                throw new ArgumentNullException(nameof(type));
            }

            return GenerateForType(type, new HashSet<Type>());
        }

        private static JObject GenerateForType(Type type, HashSet<Type> visited)
        {
            Type effectiveType = Nullable.GetUnderlyingType(type) ?? type;

            if (effectiveType == typeof(string) ||
                effectiveType == typeof(char) ||
                effectiveType == typeof(Guid) ||
                effectiveType == typeof(DateTime) ||
                effectiveType == typeof(DateTimeOffset) ||
                effectiveType == typeof(TimeSpan) ||
                effectiveType == typeof(Uri))
            {
                return new JObject { ["type"] = "string" };
            }

            if (effectiveType == typeof(bool))
            {
                return new JObject { ["type"] = "boolean" };
            }

            if (effectiveType == typeof(byte) ||
                effectiveType == typeof(sbyte) ||
                effectiveType == typeof(short) ||
                effectiveType == typeof(ushort) ||
                effectiveType == typeof(int) ||
                effectiveType == typeof(uint) ||
                effectiveType == typeof(long) ||
                effectiveType == typeof(ulong))
            {
                return new JObject { ["type"] = "integer" };
            }

            if (effectiveType == typeof(float) ||
                effectiveType == typeof(double) ||
                effectiveType == typeof(decimal))
            {
                return new JObject { ["type"] = "number" };
            }

            if (effectiveType.IsEnum)
            {
                var enumValues = new JArray();
                foreach (string name in Enum.GetNames(effectiveType))
                {
                    enumValues.Add(name);
                }

                return new JObject
                {
                    ["type"] = "string",
                    ["enum"] = enumValues
                };
            }

            if (TryGetDictionaryValueType(effectiveType, out Type? dictValueType))
            {
                return new JObject
                {
                    ["type"] = "object",
                    ["additionalProperties"] = dictValueType != null
                        ? GenerateForType(dictValueType, visited)
                        : new JObject()
                };
            }

            if (TryGetEnumerableElementType(effectiveType, out Type? elementType))
            {
                return new JObject
                {
                    ["type"] = "array",
                    ["items"] = elementType != null
                        ? GenerateForType(elementType, visited)
                        : new JObject()
                };
            }

            if (effectiveType == typeof(JObject))
            {
                return new JObject { ["type"] = "object" };
            }

            if (effectiveType == typeof(JArray))
            {
                return new JObject { ["type"] = "array" };
            }

            if (effectiveType == typeof(object) || visited.Contains(effectiveType))
            {
                return new JObject { ["type"] = "object" };
            }

            visited.Add(effectiveType);
            try
            {
                var properties = new JObject();
                var required = new JArray();

                foreach (PropertyInfo prop in effectiveType.GetProperties(BindingFlags.Public | BindingFlags.Instance))
                {
                    if (!prop.CanRead || prop.GetIndexParameters().Length > 0)
                    {
                        continue;
                    }

                    var jsonIgnore = prop.GetCustomAttribute<JsonIgnoreAttribute>();
                    if (jsonIgnore != null)
                    {
                        continue;
                    }

                    var jsonProp = prop.GetCustomAttribute<JsonPropertyAttribute>();
                    string propName = !string.IsNullOrWhiteSpace(jsonProp?.PropertyName)
                        ? jsonProp!.PropertyName!
                        : prop.Name;

                    properties[propName] = GenerateForType(prop.PropertyType, visited);

                    if (Nullable.GetUnderlyingType(prop.PropertyType) == null && !prop.PropertyType.IsClass)
                    {
                        required.Add(propName);
                    }
                    else if (jsonProp != null && jsonProp.Required == Required.Always)
                    {
                        required.Add(propName);
                    }
                }

                var objSchema = new JObject
                {
                    ["type"] = "object",
                    ["properties"] = properties
                };

                if (required.Count > 0)
                {
                    objSchema["required"] = required;
                }

                return objSchema;
            }
            finally
            {
                visited.Remove(effectiveType);
            }
        }

        private static bool TryGetDictionaryValueType(Type type, out Type? valueType)
        {
            valueType = null;
            if (TryFindGenericInterface(type, typeof(IDictionary<,>), out Type? dictInterface) ||
                TryFindGenericInterface(type, typeof(IReadOnlyDictionary<,>), out dictInterface))
            {
                Type[] args = dictInterface!.GetGenericArguments();
                if (args[0] == typeof(string))
                {
                    valueType = args[1];
                    return true;
                }
            }

            return typeof(IDictionary).IsAssignableFrom(type);
        }

        private static bool TryGetEnumerableElementType(Type type, out Type? elementType)
        {
            elementType = null;

            if (type.IsArray)
            {
                elementType = type.GetElementType();
                return true;
            }

            if (TryFindGenericInterface(type, typeof(IEnumerable<>), out Type? enumInterface))
            {
                elementType = enumInterface!.GetGenericArguments()[0];
                return true;
            }

            if (typeof(IEnumerable).IsAssignableFrom(type))
            {
                elementType = typeof(object);
                return true;
            }

            return false;
        }

        private static bool TryFindGenericInterface(Type type, Type genericDefinition, out Type? matchedInterface)
        {
            if (type.IsInterface && type.IsGenericType && type.GetGenericTypeDefinition() == genericDefinition)
            {
                matchedInterface = type;
                return true;
            }

            foreach (Type iface in type.GetInterfaces())
            {
                if (iface.IsGenericType && iface.GetGenericTypeDefinition() == genericDefinition)
                {
                    matchedInterface = iface;
                    return true;
                }
            }

            matchedInterface = null;
            return false;
        }
    }
}
