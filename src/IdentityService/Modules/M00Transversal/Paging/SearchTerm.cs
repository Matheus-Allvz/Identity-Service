using System.Text;

namespace IdentityService.Modules.M00Transversal.Paging;

/// <summary>
/// Termo de busca para <c>ILIKE</c> (C5, ADR-23): <c>%</c>, <c>_</c> e <c>\</c> do usuário viram literais, com
/// <c>\</c> como caractere de escape (o padrão do PostgreSQL e de <c>EF.Functions.ILike(..., "\\")</c>).
/// </summary>
public static class SearchTerm
{
    public const char EscapeChar = '\\';

    /// <summary>Escapa <c>%</c>, <c>_</c> e <c>\</c> do termo.</summary>
    public static string EscapeLike(string term)
    {
        ArgumentNullException.ThrowIfNull(term);
        var sb = new StringBuilder(term.Length);
        foreach (var c in term)
        {
            if (c is '%' or '_' or EscapeChar)
                sb.Append(EscapeChar);
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>Padrão "contém" (<c>%termo%</c>) com o termo escapado.</summary>
    public static string ContainsPattern(string term) => "%" + EscapeLike(term) + "%";
}
