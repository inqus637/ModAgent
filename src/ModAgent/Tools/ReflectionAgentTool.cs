using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ModAgent.Tools
{
    /// <summary>
    /// Wraps a reflected instance/static method or delegate as an <see cref="IAgentTool"/>.
    /// </summary>
    public sealed class ReflectionAgentTool : IAgentTool
    {
        private readonly object? _target;
        private readonly MethodInfo _method;
        private readonly ParameterInfo[] _parameters;

        public string Name { get; }
        public string Description { get; }
        public JObject ParametersSchema { get; }
        public bool RunOnMainThread { get; }

        public ReflectionAgentTool(
            string name,
            string description,
            object? target,
            MethodInfo method,
            bool runOnMainThread = false)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Tool name must not be empty.", nameof(name));
            }

            _method = method ?? throw new ArgumentNullException(nameof(method));
            if (!method.IsStatic && target == null)
            {
                throw new ArgumentNullException(nameof(target), "Target instance is required for non-static tool methods.");
            }

            ValidateReturnType(method.ReturnType);

            Name = name;
            Description = description ?? string.Empty;
            _target = target;
            _parameters = method.GetParameters();
            RunOnMainThread = runOnMainThread;
            ParametersSchema = JsonSchemaGenerator.GenerateForMethod(method);
        }

        public async Task<string> ExecuteAsync(string argumentsJson, CancellationToken cancellationToken = default)
        {
            JObject argsObj = ParseArgumentsObject(argumentsJson);
            object?[] invokeArgs = BindArguments(argsObj, cancellationToken);

            object? rawResult;
            try
            {
                rawResult = _method.Invoke(_target, invokeArgs);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                throw ex.InnerException;
            }

            if (rawResult == null)
            {
                return string.Empty;
            }

            if (rawResult is Task<string> stringTask)
            {
                return await stringTask.ConfigureAwait(false) ?? string.Empty;
            }

            if (rawResult is Task task)
            {
                await task.ConfigureAwait(false);
                Type taskType = task.GetType();
                if (taskType.IsGenericType)
                {
                    PropertyInfo? resultProp = taskType.GetProperty("Result");
                    object? val = resultProp?.GetValue(task);
                    return FormatReturnValue(val);
                }

                return "OK";
            }

            return FormatReturnValue(rawResult);
        }

        private static void ValidateReturnType(Type returnType)
        {
            // All return types are supported: string, Task<string>, Task, void, or JSON-serializable values.
            // Reject unsupported async types like Task<void> (doesn't exist) or open generic types.
            if (returnType.ContainsGenericParameters)
            {
                throw new ArgumentException($"Tool method cannot have open generic return type '{returnType}'.");
            }
        }

        private static string FormatReturnValue(object? value)
        {
            if (value == null)
            {
                return string.Empty;
            }

            if (value is string s)
            {
                return s;
            }

            return JsonConvert.SerializeObject(value);
        }

        private static JObject ParseArgumentsObject(string argumentsJson)
        {
            if (string.IsNullOrWhiteSpace(argumentsJson))
            {
                return new JObject();
            }

            JToken token;
            try
            {
                token = JToken.Parse(argumentsJson);
            }
            catch (JsonException ex)
            {
                throw new ArgumentException($"Invalid JSON arguments: {ex.Message}", nameof(argumentsJson), ex);
            }

            if (token is JObject obj)
            {
                return obj;
            }

            if (token.Type == JTokenType.Null)
            {
                return new JObject();
            }

            throw new ArgumentException("Tool arguments must be a JSON object.", nameof(argumentsJson));
        }

        private object?[] BindArguments(JObject argsObj, CancellationToken cancellationToken)
        {
            var values = new object?[_parameters.Length];

            for (int i = 0; i < _parameters.Length; i++)
            {
                ParameterInfo param = _parameters[i];
                if (param.ParameterType == typeof(CancellationToken))
                {
                    values[i] = cancellationToken;
                    continue;
                }

                string paramName = param.Name ?? $"arg{param.Position}";
                JToken? token = FindPropertyCaseInsensitive(argsObj, paramName);

                if (token == null || token.Type == JTokenType.Null)
                {
                    if (param.HasDefaultValue)
                    {
                        values[i] = param.DefaultValue is DBNull
                            ? GetDefaultForType(param.ParameterType)
                            : param.DefaultValue;
                        continue;
                    }

                    var paramAttr = param.GetCustomAttribute<ToolParamAttribute>();
                    if (Nullable.GetUnderlyingType(param.ParameterType) != null || (paramAttr != null && !paramAttr.Required))
                    {
                        values[i] = GetDefaultForType(param.ParameterType);
                        continue;
                    }

                    throw new ArgumentException($"Missing required parameter '{paramName}'.");
                }

                values[i] = ConvertToken(token, param.ParameterType, paramName);
            }

            return values;
        }

        private static JToken? FindPropertyCaseInsensitive(JObject obj, string name)
        {
            if (obj.TryGetValue(name, StringComparison.Ordinal, out JToken? exact))
            {
                return exact;
            }

            if (obj.TryGetValue(name, StringComparison.OrdinalIgnoreCase, out JToken? insensitive))
            {
                return insensitive;
            }

            return null;
        }

        private static object? ConvertToken(JToken token, Type targetType, string paramName)
        {
            Type effectiveType = Nullable.GetUnderlyingType(targetType) ?? targetType;

            if (effectiveType == typeof(JToken))
            {
                return token;
            }

            if (effectiveType == typeof(JObject))
            {
                if (token is JObject jo)
                {
                    return jo;
                }

                throw new ArgumentException($"Parameter '{paramName}' must be a JSON object.");
            }

            if (effectiveType == typeof(JArray))
            {
                if (token is JArray ja)
                {
                    return ja;
                }

                throw new ArgumentException($"Parameter '{paramName}' must be a JSON array.");
            }

            if (effectiveType.IsEnum)
            {
                if (token.Type == JTokenType.String)
                {
                    string enumText = token.Value<string>() ?? string.Empty;
                    try
                    {
                        return Enum.Parse(effectiveType, enumText, ignoreCase: true);
                    }
                    catch (Exception ex)
                    {
                        string allowed = string.Join(", ", Enum.GetNames(effectiveType));
                        throw new ArgumentException(
                            $"Invalid value '{enumText}' for enum parameter '{paramName}'. Allowed values: {allowed}.",
                            ex);
                    }
                }

                if (token.Type == JTokenType.Integer)
                {
                    return Enum.ToObject(effectiveType, token.Value<long>());
                }

                throw new ArgumentException($"Parameter '{paramName}' must be one of: {string.Join(", ", Enum.GetNames(effectiveType))}.");
            }

            try
            {
                return token.ToObject(effectiveType);
            }
            catch (Exception ex)
            {
                throw new ArgumentException($"Failed to convert parameter '{paramName}' to {effectiveType.Name}: {ex.Message}", ex);
            }
        }

        private static object? GetDefaultForType(Type type)
        {
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }
    }

    /// <summary>
    /// Simple raw-JSON delegate implementation of <see cref="IAgentTool"/>.
    /// </summary>
    public sealed class DelegateAgentTool : IAgentTool
    {
        private readonly Func<string, CancellationToken, Task<string>> _handler;

        public string Name { get; }
        public string Description { get; }
        public JObject ParametersSchema { get; }
        public bool RunOnMainThread { get; }

        public DelegateAgentTool(
            string name,
            string description,
            JObject parametersSchema,
            Func<string, CancellationToken, Task<string>> handler,
            bool runOnMainThread = false)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Tool name must not be empty.", nameof(name));
            }

            Name = name;
            Description = description ?? string.Empty;
            ParametersSchema = parametersSchema ?? new JObject
            {
                ["type"] = "object",
                ["properties"] = new JObject()
            };
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));
            RunOnMainThread = runOnMainThread;
        }

        public Task<string> ExecuteAsync(string argumentsJson, CancellationToken cancellationToken = default)
        {
            return _handler(string.IsNullOrWhiteSpace(argumentsJson) ? "{}" : argumentsJson, cancellationToken);
        }
    }
}
