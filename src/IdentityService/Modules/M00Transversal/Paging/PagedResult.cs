using System.Text.Json.Serialization;

namespace IdentityService.Modules.M00Transversal.Paging;

/// <summary>
/// Resposta comum das consultas paginadas (C5, ADR-23): <c>{items, page, page_size, total_items, total_pages}</c>.
/// <c>total_pages</c> = <c>ceil(total_items / page_size)</c>, 0 quando vazio. Página além do fim é <c>200</c> com
/// <c>items</c> vazio, não erro.
/// </summary>
public sealed record PagedResult<T>(
    [property: JsonPropertyName("items")] IReadOnlyList<T> Items,
    [property: JsonPropertyName("page")] int Page,
    [property: JsonPropertyName("page_size")] int PageSize,
    [property: JsonPropertyName("total_items")] long TotalItems,
    [property: JsonPropertyName("total_pages")] long TotalPages)
{
    public static PagedResult<T> Create(IReadOnlyList<T> items, PageRequest request, long totalItems)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegative(totalItems);
        return new(items, request.Page, request.PageSize, totalItems, TotalPagesFor(totalItems, request.PageSize));
    }

    public static long TotalPagesFor(long totalItems, int pageSize) =>
        totalItems == 0 ? 0 : (totalItems + pageSize - 1) / pageSize;
}
