using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Aegis.Mcp;

/// <summary>
/// A header mirrored from a tool argument by the <c>x-mcp-header</c> schema extension.
/// </summary>
public sealed record McpHeaderParameter(string HeaderName, IReadOnlyList<string> PropertyPath);

/// <summary>
/// An operator-pinned tool input schema restricted to a JSON Schema subset that Aegis can enforce:
/// <c>type</c>, <c>properties</c>, <c>required</c>, <c>additionalProperties</c>, <c>items</c>,
/// <c>enum</c>, <c>const</c>, string/array/object size bounds, numeric bounds and annotations.
/// Composition, references, conditionals, patterns and other keywords are rejected rather than ignored.
/// </summary>
public sealed class McpInputSchema
{
    public const int MaximumSchemaCharacters = 65_536;
    private const int MaximumSchemaDepth = 16;
    private const int MaximumSchemaNodes = 1_000;
    private const int MaximumHeaderParameters = 16;

    private static readonly HashSet<string> Annotations = new(StringComparer.Ordinal)
    {
        "$schema", "$comment", "title", "description", "examples", "default", "deprecated",
        "readOnly", "writeOnly", "format"
    };

    private static readonly HashSet<string> Types = new(StringComparer.Ordinal)
    {
        "object", "array", "string", "number", "integer", "boolean", "null"
    };

    private readonly SchemaNode _root;

    private McpInputSchema(string json, SchemaNode root, IReadOnlyList<McpHeaderParameter> headerParameters)
    {
        Json = json;
        _root = root;
        HeaderParameters = headerParameters;
    }

    public string Json { get; }

    public IReadOnlyList<McpHeaderParameter> HeaderParameters { get; }

    public static McpInputSchema Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > MaximumSchemaCharacters)
        {
            throw new ArgumentException("A bounded MCP input schema is required.", nameof(json));
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 64, AllowDuplicateProperties = false });
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("The MCP input schema is not valid JSON.", nameof(json), exception);
        }

        using (document)
        {
            var nodes = 0;
            var root = Compile(document.RootElement, depth: 0, ref nodes);
            if (root.Types is not ["object"])
            {
                throw new ArgumentException("MCP input schemas must declare \"type\": \"object\" at the root.", nameof(json));
            }

            var headers = new List<McpHeaderParameter>();
            CollectHeaders(root, [], headers);
            if (headers.Count > MaximumHeaderParameters ||
                headers.Select(header => header.HeaderName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != headers.Count)
            {
                throw new ArgumentException("x-mcp-header names must be unique and bounded.", nameof(json));
            }

            return new McpInputSchema(json, root, headers.AsReadOnly());
        }
    }

    /// <summary>
    /// Validates arguments without echoing their values; the result is only a fixed reason code.
    /// </summary>
    public bool TryValidate(JsonElement arguments, out string? reasonCode)
    {
        reasonCode = Validate(_root, arguments);
        return reasonCode is null;
    }

    private static SchemaNode Compile(JsonElement element, int depth, ref int nodes)
    {
        if (++nodes > MaximumSchemaNodes || depth > MaximumSchemaDepth)
        {
            throw new ArgumentException("The MCP input schema is too large or too deeply nested.");
        }

        if (element.ValueKind == JsonValueKind.True)
        {
            return SchemaNode.Any;
        }

        if (element.ValueKind != JsonValueKind.Object)
        {
            throw new ArgumentException("MCP input schema nodes must be objects or true.");
        }

        var node = new SchemaNode();
        foreach (var property in element.EnumerateObject())
        {
            switch (property.Name)
            {
                case "type":
                    node.Types = property.Value.ValueKind switch
                    {
                        JsonValueKind.String => [TypeName(property.Value)],
                        JsonValueKind.Array when property.Value.GetArrayLength() is > 0 and <= 7 =>
                            property.Value.EnumerateArray().Select(TypeName).Distinct(StringComparer.Ordinal).ToArray(),
                        _ => throw new ArgumentException("Schema type must be a type name or a non-empty array of names.")
                    };
                    break;
                case "properties":
                    if (property.Value.ValueKind != JsonValueKind.Object)
                    {
                        throw new ArgumentException("Schema properties must be an object.");
                    }

                    foreach (var child in property.Value.EnumerateObject())
                    {
                        node.Properties.Add(child.Name, Compile(child.Value, depth + 1, ref nodes));
                    }

                    break;
                case "required":
                    if (property.Value.ValueKind != JsonValueKind.Array ||
                        property.Value.EnumerateArray().Any(item => item.ValueKind != JsonValueKind.String))
                    {
                        throw new ArgumentException("Schema required must be an array of property names.");
                    }

                    node.Required = property.Value.EnumerateArray().Select(item => item.GetString()!).ToArray();
                    if (node.Required.Distinct(StringComparer.Ordinal).Count() != node.Required.Length)
                    {
                        throw new ArgumentException("Schema required names must be unique.");
                    }

                    break;
                case "additionalProperties":
                    node.AdditionalProperties = property.Value.ValueKind == JsonValueKind.False
                        ? null
                        : Compile(property.Value, depth + 1, ref nodes);
                    node.AdditionalPropertiesDeclared = true;
                    break;
                case "items":
                    node.Items = Compile(property.Value, depth + 1, ref nodes);
                    break;
                case "enum":
                    if (property.Value.ValueKind != JsonValueKind.Array || property.Value.GetArrayLength() is 0 or > 256)
                    {
                        throw new ArgumentException("Schema enum must be a non-empty, bounded array.");
                    }

                    node.Enum = property.Value.EnumerateArray().Select(item => item.Clone()).ToArray();
                    break;
                case "const":
                    node.Const = property.Value.Clone();
                    break;
                case "minLength":
                    node.MinLength = Count(property.Value);
                    break;
                case "maxLength":
                    node.MaxLength = Count(property.Value);
                    break;
                case "minItems":
                    node.MinItems = Count(property.Value);
                    break;
                case "maxItems":
                    node.MaxItems = Count(property.Value);
                    break;
                case "minProperties":
                    node.MinProperties = Count(property.Value);
                    break;
                case "maxProperties":
                    node.MaxProperties = Count(property.Value);
                    break;
                case "minimum":
                    node.Minimum = Number(property.Value);
                    break;
                case "maximum":
                    node.Maximum = Number(property.Value);
                    break;
                case "exclusiveMinimum":
                    node.ExclusiveMinimum = Number(property.Value);
                    break;
                case "exclusiveMaximum":
                    node.ExclusiveMaximum = Number(property.Value);
                    break;
                case "x-mcp-header":
                    node.HeaderName = HeaderName(property.Value);
                    break;
                default:
                    if (!Annotations.Contains(property.Name))
                    {
                        throw new ArgumentException(
                            "The MCP input schema uses a keyword that Aegis cannot enforce; use the supported subset.");
                    }

                    break;
            }
        }

        if (node.Required.Any(name => node.AdditionalPropertiesDeclared && node.AdditionalProperties is null &&
                                      !node.Properties.ContainsKey(name)))
        {
            throw new ArgumentException("A required property is forbidden by additionalProperties: false.");
        }

        return node;
    }

    private static void CollectHeaders(SchemaNode node, List<string> path, List<McpHeaderParameter> headers)
    {
        // Header annotations are valid only on primitive properties reachable through 'properties' keys.
        foreach (var (name, child) in node.Properties)
        {
            path.Add(name);
            if (child.HeaderName is { } headerName)
            {
                if (child.Types is not { Length: 1 } || child.Types[0] is not ("string" or "integer" or "boolean"))
                {
                    throw new ArgumentException("x-mcp-header is permitted only on string, integer or boolean properties.");
                }

                headers.Add(new McpHeaderParameter(headerName, path.ToArray()));
            }

            CollectHeaders(child, path, headers);
            path.RemoveAt(path.Count - 1);
        }

        if (node.Items is not null && ContainsHeader(node.Items) ||
            node.AdditionalProperties is not null && ContainsHeader(node.AdditionalProperties))
        {
            throw new ArgumentException("x-mcp-header must be statically reachable through properties only.");
        }
    }

    private static bool ContainsHeader(SchemaNode node) =>
        node.HeaderName is not null ||
        node.Properties.Values.Any(ContainsHeader) ||
        node.Items is not null && ContainsHeader(node.Items) ||
        node.AdditionalProperties is not null && ContainsHeader(node.AdditionalProperties);

    private static string? Validate(SchemaNode node, JsonElement value)
    {
        if (ReferenceEquals(node, SchemaNode.Any))
        {
            return null;
        }

        if (node.Types is { } types && !types.Any(type => Matches(type, value)))
        {
            return "TypeMismatch";
        }

        if (node.Const is { } constant && !JsonElement.DeepEquals(constant, value))
        {
            return "ConstMismatch";
        }

        if (node.Enum is { } values && !values.Any(candidate => JsonElement.DeepEquals(candidate, value)))
        {
            return "EnumMismatch";
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                // JSON Schema lengths count Unicode code points, not UTF-16 code units.
                var length = value.GetString()!.EnumerateRunes().Count();
                if (length < (node.MinLength ?? 0) || length > (node.MaxLength ?? int.MaxValue))
                {
                    return "LengthOutOfRange";
                }

                break;
            case JsonValueKind.Number:
                if (!value.TryGetDouble(out var number) || !double.IsFinite(number))
                {
                    return "NumberOutOfRange";
                }

                if (number < (node.Minimum ?? double.NegativeInfinity) ||
                    number > (node.Maximum ?? double.PositiveInfinity) ||
                    node.ExclusiveMinimum is { } exclusiveMinimum && number <= exclusiveMinimum ||
                    node.ExclusiveMaximum is { } exclusiveMaximum && number >= exclusiveMaximum)
                {
                    return "NumberOutOfRange";
                }

                break;
            case JsonValueKind.Array:
                var count = value.GetArrayLength();
                if (count < (node.MinItems ?? 0) || count > (node.MaxItems ?? int.MaxValue))
                {
                    return "ItemCountOutOfRange";
                }

                if (node.Items is { } items)
                {
                    foreach (var item in value.EnumerateArray())
                    {
                        if (Validate(items, item) is { } itemFailure)
                        {
                            return itemFailure;
                        }
                    }
                }

                break;
            case JsonValueKind.Object:
                var propertyCount = 0;
                foreach (var property in value.EnumerateObject())
                {
                    propertyCount++;
                    if (node.Properties.TryGetValue(property.Name, out var propertySchema))
                    {
                        if (Validate(propertySchema, property.Value) is { } propertyFailure)
                        {
                            return propertyFailure;
                        }
                    }
                    else if (node.AdditionalPropertiesDeclared)
                    {
                        if (node.AdditionalProperties is null)
                        {
                            return "AdditionalPropertyRejected";
                        }

                        if (Validate(node.AdditionalProperties, property.Value) is { } additionalFailure)
                        {
                            return additionalFailure;
                        }
                    }
                }

                if (propertyCount < (node.MinProperties ?? 0) || propertyCount > (node.MaxProperties ?? int.MaxValue))
                {
                    return "PropertyCountOutOfRange";
                }

                foreach (var required in node.Required)
                {
                    if (!value.TryGetProperty(required, out _))
                    {
                        return "RequiredPropertyMissing";
                    }
                }

                break;
        }

        return null;
    }

    private static bool Matches(string type, JsonValueKind kind) => type switch
    {
        "object" => kind == JsonValueKind.Object,
        "array" => kind == JsonValueKind.Array,
        "string" => kind == JsonValueKind.String,
        "number" => kind == JsonValueKind.Number,
        "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
        "null" => kind == JsonValueKind.Null,
        _ => false
    };

    private static bool Matches(string type, JsonElement value) =>
        type == "integer"
            ? value.ValueKind == JsonValueKind.Number &&
              (value.TryGetInt64(out _) || value.TryGetDecimal(out var number) && decimal.Truncate(number) == number)
            : Matches(type, value.ValueKind);

    private static string TypeName(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && Types.Contains(value.GetString()!)
            ? value.GetString()!
            : throw new ArgumentException("Schema type names must be JSON Schema primitive types.");

    private static int Count(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var count) && count >= 0
            ? count
            : throw new ArgumentException("Schema size bounds must be non-negative integers.");

    private static double Number(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number
            : throw new ArgumentException("Schema numeric bounds must be finite numbers.");

    private static string HeaderName(JsonElement value)
    {
        // RFC 9110 token characters only, so the derived Mcp-Param-{name} header cannot be injected.
        var name = value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (string.IsNullOrEmpty(name) || name.Length > 64 || name.AsSpan().ContainsAnyExcept(HeaderTokenCharacters))
        {
            throw new ArgumentException("x-mcp-header values must be bounded HTTP token names.");
        }

        return name;
    }

    internal static readonly SearchValues<char> HeaderTokenCharacters = SearchValues.Create(
        "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789!#$%&'*+-.^_`|~");

    private sealed class SchemaNode
    {
        public static readonly SchemaNode Any = new();

        public string[]? Types { get; set; }
        public Dictionary<string, SchemaNode> Properties { get; } = new(StringComparer.Ordinal);
        public string[] Required { get; set; } = [];
        public bool AdditionalPropertiesDeclared { get; set; }
        public SchemaNode? AdditionalProperties { get; set; }
        public SchemaNode? Items { get; set; }
        public JsonElement[]? Enum { get; set; }
        public JsonElement? Const { get; set; }
        public int? MinLength { get; set; }
        public int? MaxLength { get; set; }
        public int? MinItems { get; set; }
        public int? MaxItems { get; set; }
        public int? MinProperties { get; set; }
        public int? MaxProperties { get; set; }
        public double? Minimum { get; set; }
        public double? Maximum { get; set; }
        public double? ExclusiveMinimum { get; set; }
        public double? ExclusiveMaximum { get; set; }
        public string? HeaderName { get; set; }
    }
}

internal static class McpHeaderValue
{
    private const string Prefix = "=?base64?";
    private const string Suffix = "?=";

    /// <summary>
    /// Encodes a header value as plain visible ASCII or, when unsafe or ambiguous, with the
    /// <c>=?base64?...?=</c> sentinel defined by the MCP Streamable HTTP transport.
    /// </summary>
    public static string Encode(string value)
    {
        var plain = value.Length > 0 &&
                    value[0] != ' ' &&
                    value[^1] != ' ' &&
                    value.All(character => character is >= ' ' and <= '~') &&
                    !(value.StartsWith(Prefix, StringComparison.Ordinal) && value.EndsWith(Suffix, StringComparison.Ordinal));
        return plain ? value : Prefix + Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) + Suffix;
    }
}
