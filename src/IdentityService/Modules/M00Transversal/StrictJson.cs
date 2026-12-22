using System.Text.Json;
using IdentityService.Modules.M00Transversal.Errors;
using Microsoft.AspNetCore.Http;

namespace IdentityService.Modules.M00Transversal;

/// <summary>Leitura estrita de corpo JSON, comum às rotas de escrita.</summary>
public static class StrictJson
{
    /// <summary>
    /// Lê o corpo como objeto JSON estrito: não vazio, objeto, sem chave duplicada, desconhecida ou nula,
    /// sem NUL em textos, e com exatamente todas as chaves permitidas (todas obrigatórias).
    /// </summary>
    public static async Task<JsonElement> ReadObjectAsync(HttpRequest request, HashSet<string> allowedKeys, bool requireAll = true)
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
            doc = JsonDocument.Parse(jsonText);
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

        // requireAll falso (PATCH): qualquer subconjunto das chaves permitidas, mas ao menos uma.
        if (requireAll ? seenKeys.Count != allowedKeys.Count : seenKeys.Count == 0)
        {
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        }

        return root;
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
