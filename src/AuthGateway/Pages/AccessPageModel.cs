using System.Net;
using System.Net.Mail;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Primitives;

namespace AuthGateway.Pages;

/// <summary>Um campo de formulário, para o <c>_Campo.cshtml</c>.</summary>
/// <param name="Dica">A regra do campo, sempre visível.</param>
/// <param name="Erro">O erro deste campo, mostrado ao lado dele.</param>
public sealed record Campo(string Id, string Nome, string Rotulo, string Autocomplete, string Tipo, string Teclado,
    string? Valor, string? Dica, string? Erro, bool Foco)
{
    /// <summary>Quantos caracteres o navegador deixa digitar.</summary>
    public int Maximo { get; init; } = Tipo == "email" ? 320 : 128;

    public bool Obrigatorio { get; init; } = true;

    /// <summary>Se há opções, o campo é uma lista para escolher, sem digitar.</summary>
    public IReadOnlyList<(string Valor, string Texto)>? Opcoes { get; init; }
}

/// <summary>
/// O que as telas de acesso têm em comum: o endereço de volta, que segue de uma para a outra, e a recusa na própria tela. A
/// conferência automática do formulário responderia com uma página de erro; aqui o vencido volta para nova tentativa.
/// </summary>
[IgnoreAntiforgeryToken]
public abstract partial class AccessPageModel(IAntiforgery antiforgery, GatewaySettings settings) : PageModel
{
    public static readonly string[] Paths =
        ["/entrar", "/entrar/codigo", "/entrar/configurar", "/trocar-senha", "/esqueci", "/redefinir", "/convite"];

    /// <summary>As telas de quem já entrou, que também servem de endereço de volta do login. Do painel, só as de endereço fixo.</summary>
    public static readonly string[] AccountPaths =
        ["/conta", "/conta/aparelho", "/conta/aparelho/confirmar", "/conta/codigos", "/conta/desligar", "/conta/email", "/conta/email/codigo",
            AdminPageModel.Projects, AdminPageModel.People];

    protected const string Unavailable = "O login está fora do ar. O problema não é o que você digitou. Tente de novo em alguns minutos.";
    protected const string WrongCode = "Código incorreto, vencido ou já usado. Confira e tente de novo.";

    public string? Erro { get; private set; }

    /// <summary>O campo a que o erro se refere; nulo, o erro é do envio todo.</summary>
    public string? CampoComErro { get; private set; }

    public string? Email { get; private set; }

    protected GatewaySettings Settings => settings;
    protected IPAddress ClientIp => HttpContext.Connection.RemoteIpAddress!;
    private StringValues Voltar => Request.Query["voltar"];

    /// <summary>Outra tela de acesso, com o mesmo endereço de volta.</summary>
    public string To(string path, string? aviso = null)
    {
        var query = new List<string>();
        if (aviso != null)
        {
            query.Add("aviso=" + aviso);
        }

        query.AddRange(Voltar.Select(v => "voltar=" + Uri.EscapeDataString(v ?? "")));
        return query.Count == 0 ? path : $"{path}?{string.Join('&', query)}";
    }

    /// <param name="foco">Onde o cursor começa, se nenhum campo tem erro.</param>
    public Campo Campo(string nome, string rotulo, string autocomplete, string tipo = "text", string teclado = "text",
        string? valor = null, string? dica = null, bool foco = false) =>
        new(nome.ToLowerInvariant(), nome, rotulo, autocomplete, tipo, teclado, valor, dica,
            CampoComErro == nome ? Erro : null, CampoComErro == null ? foco : CampoComErro == nome);

    /// <summary>O formulário enviado, com o e-mail já lido; nulo se venceu, com a recusa pronta.</summary>
    protected async Task<IFormCollection?> ReadFormAsync()
    {
        var valid = await antiforgery.IsRequestValidAsync(HttpContext);
        var form = await Request.ReadFormAsync();
        Email = form["Email"];
        if (valid)
        {
            return form;
        }

        Reject(StatusCodes.Status400BadRequest, "Esta página ficou aberta por tempo demais. Preencha e tente de novo.");
        return null;
    }

    /// <summary>
    /// O destino pedido, se for um só e de um projeto da pessoa ou uma tela da conta; senão, o portal, com aviso se havia um
    /// pedido.
    /// </summary>
    protected RedirectResult Follow(GatewaySession session) =>
        StringValues.IsNullOrEmpty(Voltar)
            ? Redirect("/")
            : Voltar.Count == 1 && AccountPaths.FirstOrDefault(p => p == Voltar[0]) is { } account
            ? Redirect(account)
            : Redirect(ReturnUrl.Resolve(Voltar.Count == 1 ? Voltar[0] : null, session.Projects, settings.CookieDomain)?.AbsoluteUri ?? "/?aviso=endereco");

    /// <summary>A mesma regra do Identity, que recusa o e-mail e a senha fora dela com um código só.</summary>
    protected static bool IsEmail(string typed) =>
        typed.Trim() is { Length: >= 5 and <= 320 } email && MailAddress.TryCreate(email, out var address) && address.Address == email;

    protected const string InvalidNewEmail = "Use um endereço completo, como nome@exemplo.com, sem espaços nem caracteres invisíveis.";

    /// <summary>
    /// A regra do Identity para e-mail que ainda não é da conta: além de válido, sem o que não se vê. Conferida aqui porque ele usa
    /// um código só para o e-mail e a senha fora da regra, e a recusa apareceria como senha errada.
    /// </summary>
    protected static bool IsNewEmail(string typed) => IsEmail(typed) && !Invisible().IsMatch(typed.Trim());

    [GeneratedRegex(@"[\p{C}\p{Z}\u034F\u115F\u1160\u17B4\u17B5\u180B-\u180D\u180F\u2800\u3164\uFE00-\uFE0F\uFFA0]")]
    private static partial Regex Invisible();

    /// <summary>Só letras e números: os aplicativos mostram "123 456", e os códigos de recuperação têm hífen.</summary>
    protected static string CleanCode(string? typed) =>
        string.Concat((typed ?? "").Where(c => !char.IsWhiteSpace(c) && !char.IsPunctuation(c)));

    protected PageResult Reject(int status, string error, string? field = null)
    {
        (Erro, CampoComErro) = (error, field);
        Response.StatusCode = status;
        return Page();
    }
}
