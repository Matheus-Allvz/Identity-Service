using System.Globalization;
using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>
/// A lista de pessoas do painel (EP-54). A busca é um envio, e não um endereço, para o nome ou o e-mail procurado não ficar no
/// histórico nem no log de ninguém.
/// </summary>
public class AdminPessoasModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity) : AdminPageModel(antiforgery, settings, verifier, changes, identity)
{
    private const int PageSize = 50;

    /// <summary>O que a pessoa procurou; vazio, a lista é a de todos, em páginas.</summary>
    public string Busca => Valor("Busca", "")!.Trim();

    /// <summary>O aviso pedido no endereço, se for este: o texto nunca vem de fora.</summary>
    public string? Aviso => Request.Query["aviso"] == "anonimizada" ? "Conta anonimizada. O nome e o e-mail foram apagados, e ela não volta." : null;

    public int Pagina { get; private set; } = 1;
    public int Paginas => Math.Max(1, (Pessoas.Count + PageSize - 1) / PageSize);

    public IEnumerable<Person> Mostradas => Busca.Length > 0
        ? Pessoas.Where(p => Tem(p.Name) || Tem(p.Email))
        : Pessoas.Skip((Pagina - 1) * PageSize).Take(PageSize);

    // ponytail: ignorar acento depende dos dados de idioma do sistema (ICU). Em imagem com globalização invariante, como a alpine,
    // a busca segue ignorando só maiúsculas; se ela for usada, instalar o ICU nela.
    private bool Tem(string texto) =>
        CultureInfo.InvariantCulture.CompareInfo.IndexOf(texto, Busca, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0;

    public static string Situacao(Person person) => person switch
    {
        { Status: PersonStatus.Suspended } => "Suspensa",
        { Status: PersonStatus.Locked } => "Travada",
        { Pending: true } => "Convidada",
        _ => "Ativa"
    };

    protected override async Task<IActionResult?> EnterAsync() => await base.EnterAsync() ?? await LoadPeopleAsync();

    public async Task<IActionResult> OnGetAsync(string? pagina)
    {
        if (await EnterAsync() is { } elsewhere)
        {
            return elsewhere;
        }

        // Página que não existe mostra a mais próxima.
        Pagina = Math.Clamp(int.TryParse(pagina, out var asked) ? asked : 1, 1, Paginas);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await ReadFormAsync();
        return await EnterAsync() ?? Page();
    }
}
