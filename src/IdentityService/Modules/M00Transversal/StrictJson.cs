using System.Globalization;
using System.Text;
using System.Text.Json;
using IdentityService.Modules.M00Transversal.Errors;
using Microsoft.AspNetCore.Http;

namespace IdentityService.Modules.M00Transversal;

/// <summary>Leitura estrita de corpo JSON, comum às rotas de escrita.</summary>
public static class StrictJson
{
    /// <summary>
    /// Lê o corpo como objeto JSON estrito: não vazio, objeto, sem chave duplicada, desconhecida ou nula,
    /// sem NUL em textos, e com as chaves obrigatórias. Sem <paramref name="requiredKeys"/>, todas as permitidas são
    /// obrigatórias. Com <paramref name="optional"/>, corpo vazio vale como <c>{}</c>.
    /// </summary>
    public static async Task<JsonElement> ReadObjectAsync(
        HttpRequest request, HashSet<string> allowedKeys, IReadOnlyCollection<string>? requiredKeys = null, bool optional = false)
    {
        request.EnableBuffering();
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var jsonText = await reader.ReadToEndAsync();
        request.Body.Position = 0;

        if (string.IsNullOrWhiteSpace(jsonText))
        {
            jsonText = optional ? "{}" : throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        JsonDocument doc;
        try
        {
            doc = Parse(jsonText);
        }
        catch (JsonException)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var prop in root.EnumerateObject())
        {
            if (!seenKeys.Add(prop.Name))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }

            if (!allowedKeys.Contains(prop.Name))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }

            if (prop.Value.ValueKind == JsonValueKind.Null)
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }

            if (prop.Value.ValueKind == JsonValueKind.String && prop.Value.GetString()!.Contains('\0'))
            {
                throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
            }
        }

        if (!(requiredKeys ?? allowedKeys).All(seenKeys.Contains))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        return root;
    }

    /// <summary>
    /// <see cref="JsonDocument.Parse(string, JsonDocumentOptions)"/> que também recusa, com a mesma <see cref="JsonException"/>,
    /// nome ou valor que não é texto Unicode, como <c>"\ud800"</c> sozinho. Sem isto ele passa aqui e estoura
    /// <see cref="InvalidOperationException"/> (500) em quem lê. Toda rota que lê texto do corpo usa esta.
    /// </summary>
    public static JsonDocument Parse(string json)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType is JsonTokenType.PropertyName or JsonTokenType.String)
                {
                    reader.GetString();
                }
            }
        }
        catch (InvalidOperationException ex)
        {
            throw new JsonException("Texto Unicode inválido.", ex);
        }

        return JsonDocument.Parse(json);
    }

    public static string ReadString(JsonElement root, string name)
    {
        var prop = root.GetProperty(name);
        if (prop.ValueKind != JsonValueKind.String)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        return prop.GetString()!;
    }

    /// <summary>Chave <c>name</c> de conta e de projeto: aparada, 2 a 160 caracteres e <see cref="IsClean"/>; senão, 400.</summary>
    public static string ReadName(JsonElement root)
    {
        var name = ReadString(root, "name").Trim();
        return Length(name) is >= 2 and <= 160 && IsClean(name)
            ? name
            : throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
    }

    // Sem controle (Cc) nem formatação invisível (Cf). Exceção: o U+200D que une emoji composto, entre dois visíveis.
    public static bool IsClean(string text)
    {
        var runes = text.EnumerateRunes().ToArray();
        static bool Hidden(Rune r) => Rune.GetUnicodeCategory(r) is UnicodeCategory.Control or UnicodeCategory.Format;
        static bool Visible(Rune r) => !Hidden(r) && !Rune.IsWhiteSpace(r);
        return !runes.Where((r, i) => Hidden(r) &&
            !(r.Value == 0x200D && i > 0 && i < runes.Length - 1 && Visible(runes[i - 1]) && Visible(runes[i + 1]))).Any();
    }

    /// <summary>Tamanho em caracteres Unicode, como o <c>char_length</c> do banco.</summary>
    public static int Length(string text) => text.EnumerateRunes().Count();
}
