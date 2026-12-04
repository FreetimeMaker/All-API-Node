using System.Globalization;
using System.Text.Json.Nodes;

namespace AllApi.Infrastructure;

public static class JsonTools
{
    public static string Text(JsonNode? node, string key, string fallback = "")
    {
        var value = node is JsonObject obj ? obj[key] : null;
        return value is null ? fallback
               : value is JsonValue scalar &&
                       scalar.TryGetValue<string>(out var text)
                   ? text
                   : value.ToJsonString();
    }

    public static JsonNode? Clone(JsonNode? node) => node?.DeepClone();
    public static JsonArray Array(JsonNode? node) => node as JsonArray ?? [];
    public static string Scalar(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text)
            ? text
            : node?.ToJsonString() ?? "null";
    public static double Number(JsonNode? node) =>
        double.TryParse(Scalar(node), NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var number)
            ? number
            : 0;
}

public sealed class ApiException(int statusCode, string message,
                                 string? code = null)
    : Exception
(message)
{
    public int StatusCode { get; } = statusCode;
    public string ? Code { get; } = code;
}
