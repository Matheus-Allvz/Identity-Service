using System.Globalization;
using IdentityService.Modules.M00Transversal.Errors;
using Microsoft.AspNetCore.Http;

namespace IdentityService.Modules.M00Transversal.Paging;

/// <summary>
/// Página pedida numa consulta paginada (C5, ADR-23): <c>page</c> inteiro ≥ 1 (padrão 1) e <c>page_size</c> de 1 a 100
/// (padrão 20). Valor fora da faixa, não inteiro, vazio ou repetido → <c>400 ERR-VAL-001</c>.
/// </summary>
public sealed record PageRequest(int Page, int PageSize)
{
    public const int DefaultPage = 1;
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    /// <summary>Quantos itens pular para chegar à página (para <c>OFFSET</c>/<c>Skip</c>).</summary>
    public long Offset => (long)(Page - 1) * PageSize;

    /// <summary>Lê <c>page</c> e <c>page_size</c> da query string.</summary>
    public static PageRequest FromQuery(IQueryCollection query) =>
        new(ParseParameter(query, "page", DefaultPage, int.MaxValue),
            ParseParameter(query, "page_size", DefaultPageSize, MaxPageSize));

    private static int ParseParameter(IQueryCollection query, string name, int defaultValue, int max)
    {
        if (!query.TryGetValue(name, out var values))
            return defaultValue;
        // Só dígitos decimais (sem sinal, espaço, separador ou fração) e um único valor.
        if (values.Count != 1
            || !int.TryParse(values[0], NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            || value < 1 || value > max)
            throw new ApiErrorException("ERR-VAL-001", "Pedido inválido ou malformado");
        return value;
    }
}
