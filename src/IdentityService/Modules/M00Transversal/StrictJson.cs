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
    /// obrigatórias.
    /// </summary>
    public static async Task<JsonElement> ReadObjectAsync(
        HttpRequest request, HashSet<string> allowedKeys, IReadOnlyCollection<string>? requiredKeys = null)
    {
        request.EnableBuffering();
        using var reader = new StreamReader(request.Body, leaveOpen: true);
        var jsonText = await reader.ReadToEndAsync();
        request.Body.Position = 0;

        if (string.IsNullOrWhiteSpace(jsonText))
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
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
}
