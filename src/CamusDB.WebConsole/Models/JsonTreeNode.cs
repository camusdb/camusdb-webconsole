using System.Text;
using System.Text.Json;

namespace CamusDB.WebConsole.Models;

/// <summary>
/// One value of a JSON document, for the tree of the JSON dialog.
///
/// <para>A scalar keeps its JSON token as text and is never turned into a C# or a JavaScript number.
/// The server stores all the digits of a number, so a value that the user did not change must go back
/// with the same digits.</para>
/// </summary>
public sealed class JsonTreeNode
{
    private readonly List<JsonTreeNode> _children = [];

    private JsonTreeNode(JsonTreeNode? parent, string? key, int index, JsonElement element)
    {
        Parent = parent;
        Key = key;
        Index = index;
        Depth = parent is null ? 0 : parent.Depth + 1;
        Kind = element.ValueKind;

        switch (Kind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in element.EnumerateObject())
                    _children.Add(new JsonTreeNode(this, property.Name, _children.Count, property.Value));
                break;

            case JsonValueKind.Array:
                foreach (JsonElement item in element.EnumerateArray())
                    _children.Add(new JsonTreeNode(this, null, _children.Count, item));
                break;

            default:
                Token = element.GetRawText();
                break;
        }
    }

    public JsonTreeNode? Parent { get; }

    /// <summary>The key in the parent object. Null for an array item and for the root.</summary>
    public string? Key { get; }

    /// <summary>The position in the parent.</summary>
    public int Index { get; }

    public int Depth { get; }

    public JsonValueKind Kind { get; private set; }

    /// <summary>The JSON text of a scalar, such as <c>"a\nb"</c> or <c>1.50</c>. Empty for an object or an array.</summary>
    public string Token { get; private set; } = "";

    public IReadOnlyList<JsonTreeNode> Children => _children;

    public bool IsContainer => Kind is JsonValueKind.Object or JsonValueKind.Array;

    /// <summary>
    /// Reads <paramref name="text"/> as one document. The rules are those of
    /// <see cref="JsonbText.IsValid"/>, so text that the dialog refuses gets the same error in each view.
    /// </summary>
    public static bool TryParse(string text, out JsonTreeNode? root, out string? error)
    {
        root = null;
        if (!JsonbText.IsValid(text, out error))
            return false;

        try
        {
            using JsonDocument document = JsonDocument.Parse(text, JsonbText.ReadOptions);
            root = new JsonTreeNode(null, null, 0, document.RootElement);
            return true;
        }
        catch (InvalidOperationException)
        {
            // Half of a surrogate pair in a key, such as "\ud800". The server refuses it too.
            error = "Expected a JSON document. A key is not valid Unicode text.";
            return false;
        }
    }

    /// <summary>The document from this node down, with 2-space indents.</summary>
    public string ToIndentedText()
    {
        using MemoryStream buffer = new();
        using (Utf8JsonWriter writer = new(buffer, JsonbText.IndentedOptions))
            Write(writer);

        return Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
    }

    private void Write(Utf8JsonWriter writer)
    {
        switch (Kind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (JsonTreeNode child in _children)
                {
                    writer.WritePropertyName(child.Key!);
                    child.Write(writer);
                }
                writer.WriteEndObject();
                break;

            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (JsonTreeNode child in _children)
                    child.Write(writer);
                writer.WriteEndArray();
                break;

            default:
                writer.WriteRawValue(Token);
                break;
        }
    }

    /// <summary>
    /// The text that the value editor starts with: the text of a string without the quotes and the
    /// escapes, and the token of each other scalar.
    /// </summary>
    public string EditText()
    {
        if (Kind != JsonValueKind.String)
            return Token;

        using JsonDocument document = JsonDocument.Parse(Token);
        try
        {
            return document.RootElement.GetString() ?? "";
        }
        catch (InvalidOperationException)
        {
            // Half of a surrogate pair. The escapes stay as they are.
            return Token[1..^1];
        }
    }

    /// <summary>
    /// Changes a scalar to another scalar. <paramref name="text"/> is the text of the value editor. A
    /// value that does not fit <paramref name="kind"/> changes nothing and gives an error.
    /// </summary>
    public bool TrySetScalar(JsonValueKind kind, string text, out string? error)
    {
        error = null;
        string token;

        switch (kind)
        {
            case JsonValueKind.String:
                token = "\"" + JsonEncodedText.Encode(text, JsonbText.IndentedOptions.Encoder) + "\"";
                break;

            case JsonValueKind.Number:
                token = text.Trim();
                if (!IsNumber(token))
                {
                    error = "Expected a JSON number, for example 12, -0.5 or 1e3.";
                    return false;
                }
                break;

            case JsonValueKind.True:
            case JsonValueKind.False:
                token = kind == JsonValueKind.True ? "true" : "false";
                break;

            case JsonValueKind.Null:
                token = "null";
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(kind), kind, "Only a scalar can be set.");
        }

        Kind = kind;
        Token = token;
        return true;
    }

    private static bool IsNumber(string token)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(token);
            return document.RootElement.ValueKind == JsonValueKind.Number;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>True when the key or the scalar contains <paramref name="term"/>.</summary>
    public bool Matches(string term) =>
        Key?.Contains(term, StringComparison.OrdinalIgnoreCase) == true
        || (!IsContainer && Token.Contains(term, StringComparison.OrdinalIgnoreCase))
        // The token has escapes, such as \" and \\. The user types the text without them.
        || (Kind == JsonValueKind.String && Token.Contains('\\') && EditText().Contains(term, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// The path from the root, such as <c>$.tags[0]</c>, which JSON_EXTRACT and JSON_VALUE take. A key
    /// that is not a plain name is in brackets, <c>$["first name"]</c>, and those functions refuse it.
    /// </summary>
    public string Path()
    {
        Stack<string> steps = new();
        for (JsonTreeNode node = this; node.Parent is not null; node = node.Parent)
        {
            steps.Push(node.Key is null
                ? $"[{node.Index}]"
                : IsPlainName(node.Key)
                    ? "." + node.Key
                    : "[\"" + JsonEncodedText.Encode(node.Key, JsonbText.IndentedOptions.Encoder) + "\"]");
        }

        return "$" + string.Concat(steps);
    }

    /// <summary>The server's rule for a name after a dot.</summary>
    private static bool IsPlainName(string key) =>
        key.Length > 0 && key.All(c => char.IsLetterOrDigit(c) || c == '_');
}
