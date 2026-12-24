using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace AuthGateway.Pages;

/// <summary>
/// A ficha de uma pessoa: nome, projetos liberados e reenvio do convite (EP-33, EP-53 e EP-54). O resto que se faz com a conta tem
/// tela própria (<see cref="AdminPessoaAcaoModel"/>).
/// </summary>
public class AdminPessoaModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity, TimeProvider time) : AdminAcessoPageModel(antiforgery, settings, verifier, changes, identity)
{
    private const string NowAdministrator = "Esta conta agora é de administrador. Para reenviar o convite dela, confirme com a sua senha.";

    [FromRoute]
    public Guid Id { get; set; }

    /// <summary>A pessoa do endereço, como está salva; nula quando o Identity não respondeu.</summary>
    public Person? Pessoa { get; private set; }

    /// <summary>O nome mudou enquanto esta tela estava aberta: ela mostra o que ficou salvo.</summary>
    private bool NomeMudou { get; set; }

    /// <summary>Como em <see cref="AdminProjetoModel.Versao"/>.</summary>
    public string? Versao => Pessoa == null || !NomeMudou ? Valor("Versao", Pessoa == null ? null : VersionOf(Pessoa.Name)) : VersionOf(Pessoa.Name);

    /// <summary>A conta é de quem está olhando: o que se faz com ela fica em <c>/conta</c>.</summary>
    public bool Propria => Id == Sessao.UserId;

    public bool PodeReenviar => Pessoa is { Pending: true, Status: not PersonStatus.Suspended };

    public override IReadOnlyList<Acesso> Acessos => Pessoa == null ? [] :
        [.. Projetos.Where(p => Pessoa.Access.ContainsKey(p.Slug)).Select(p => new Acesso(p.Id, p.Data.Name, UrlOf(p),
            (p.Active ? "" : "Suspenso · ") + p.Slug, Pessoa.Access[p.Slug], UrlToRemove(Pessoa, p), Pessoa.IsAdmin))];

    public override IReadOnlyList<(string Valor, string Texto)> ParaLiberar => Pessoa == null ? [] :
        [.. Projetos.Where(p => !Pessoa.Access.ContainsKey(p.Slug)).Select(p => (p.Id.ToString(), p.Data.Name + (p.Active ? "" : " (suspenso)")))];

    /// <summary>O aviso pedido no endereço, se for um destes: o texto nunca vem de fora.</summary>
    public string? Aviso => Request.Query["aviso"].ToString() switch
    {
        "convidada" => "Conta criada e convite enviado." + (Pessoa!.IsAdmin ? "" : " Agora libere os projetos que ela pode abrir."),
        "sem-convite" => "Conta criada, mas o convite não saiu: o envio de e-mails está desligado no servidor. Depois de ligá-lo, reenvie o convite nesta tela. Sem ele, gere uma senha temporária, também nesta tela.",
        "ja-criada" => "Esta conta já estava criada com estes dados, e não dá para saber se o convite chegou a sair. Se a pessoa não o recebeu, reenvie nesta tela.",
        "convite" => "Convite enviado. Se havia um código anterior, ele deixou de valer.",
        "salvo" => "Nome salvo. Os projetos o recebem em até um minuto.",
        var aviso => AvisoDeAcesso(aviso) ?? AdminPessoaAcaoModel.AvisoDaAcao(aviso)
    };

    protected override async Task<IActionResult?> EnterAsync() =>
        await base.EnterAsync() ?? await LoadPeopleAsync() ?? await LoadProjectsAsync()
        ?? ((Pessoa = Pessoas.FirstOrDefault(p => p.Id == Id)) == null ? NotFound() : null);

    /// <summary>Os logins que merecem atenção; nulo quando não deu para conferir.</summary>
    public IReadOnlyList<LoginHighlight>? Destaques { get; private set; }

    /// <summary>Havia registros demais para ler todos: os mais antigos ficaram de fora.</summary>
    public bool FaltamAntigos { get; private set; }

    public static (string Titulo, string Explicacao) Descrever(LoginProblem problem) => problem switch
    {
        LoginProblem.StoppedAtSecondFactor => ("Senha certa, sem o código do segundo fator.",
            "Alguém digitou a senha e não passou do código. Se não foi a pessoa, alguém sabe a senha dela: peça para ela trocar a senha hoje."),
        LoginProblem.SuspendedAccount => ("Senha certa, com a conta suspensa.",
            "Ninguém entrou. Se não foi a pessoa, alguém sabe a senha dela: peça para ela trocar a senha assim que a conta for reativada."),
        LoginProblem.ExpiredTemporaryPassword => ("Senha temporária vencida.",
            "Ninguém entrou. Se foi a pessoa, reenvie o convite ou gere outra senha temporária. Se não foi, confira para quem a senha foi mandada."),
        _ => ("Entrou com a senha temporária e não criou a definitiva.",
            "Pergunte à pessoa se foi ela. Se foi, falta criar a senha. Se não foi, gere outra senha temporária agora: a anterior deixa de valer.")
    };

    /// <summary>Só quando a ficha vai ser desenhada: um envio aceito leva a outra página.</summary>
    public override async Task OnPageHandlerExecutionAsync(PageHandlerExecutingContext context, PageHandlerExecutionDelegate next)
    {
        if ((await next()).Result is not PageResult || Pessoa == null)
        {
            return;
        }

        var now = time.GetUtcNow();
        async Task<AccountHistory?> ReadAsync(string types) =>
            (await Identity.GetHistoryAsync(Sessao, Id, types, now - LoginHighlights.Window, ClientIp, HttpContext.RequestAborted)).Value;
        // Sem uma das respostas, a ficha abre assim mesmo e diz que não deu para conferir.
        if (await ReadAsync(LoginHighlights.Types) is { } others && await ReadAsync(LoginHighlights.Failure) is { } failures)
        {
            DateTimeOffset? missingUntil = others.Complete ? null : others.Events.Select(e => e.At).DefaultIfEmpty(now).Min();
            Destaques = LoginHighlights.Find([.. others.Events, .. failures.Events], now, missingUntil);
            FaltamAntigos = !others.Complete || !failures.Complete;
        }
    }

    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? Page();

    public Task<IActionResult> OnPostAsync() => SubmitAsync(AccountSubject.Panel, ["Acao", "Nome", "Versao", .. AccessFields, "Senha"],
        (form, change, print) => form["Acao"].ToString() switch
        {
            Grant or ChangeRole => SetAccessAsync(Pessoa, FindProject(form["Alvo"]), "Escolha um projeto da lista.", UrlOf(Pessoa!), form, change, print),
            "convite" => ResendInviteAsync(form, change, print),
            _ => RenameAsync(form, change, print)
        });

    private async Task<IActionResult> RenameAsync(IFormCollection form, AccountChange change, byte[] print)
    {
        var name = form["Nome"].ToString().Trim();
        // Já está assim: nada mudou, ou a resposta de um envio anterior se perdeu.
        if (name == Pessoa!.Name)
        {
            return Accept(change, print, new(UrlOf(Pessoa, "salvo")));
        }

        // ponytail: entre esta leitura e a gravação cabe outra mudança, por milissegundos; se incomodar, versão no PATCH do Identity.
        if (form["Versao"] != VersionOf(Pessoa.Name))
        {
            NomeMudou = true;
            return Reject(StatusCodes.Status409Conflict,
                $"Este nome mudou para “{Pessoa.Name}” depois que você abriu a tela, e o que você digitou agora não foi salvo. Se salvar de novo, vale o que está no campo.");
        }

        var answer = await Identity.RenamePersonAsync(Sessao, Id, name, ClientIp);
        return answer switch
        {
            { Status: IdentityStatus.Ok } => Accept(change, print, new(UrlOf(Pessoa, "salvo"))),
            { Code: IdentityClient.InvalidRequest } => Reject(StatusCodes.Status422UnprocessableEntity, InvalidName, "Nome"),
            _ => await RefuseAccessAsync(answer)
        };
    }

    /// <summary>O papel sai da conta como está agora, e não da tela que a pessoa abriu.</summary>
    private async Task<IActionResult> ResendInviteAsync(IFormCollection form, AccountChange change, byte[] print)
    {
        if (RefuseInvite() is { } settled)
        {
            return settled;
        }

        if (Pessoa!.IsAdmin && (form.ContainsKey("Senha") ? RejectBlank(form, "Senha") : AskPassword()) is { } missing)
        {
            return missing;
        }

        var answer = await Identity.ResendInviteAsync(Sessao, Id, Pessoa.IsAdmin ? form["Senha"].ToString() : null, ClientIp);
        return (answer.Code, answer.Field) switch
        {
            _ when answer.Status == IdentityStatus.Ok => Accept(change, print, new(UrlOf(Pessoa, "convite"))),
            // O papel mudou entre a leitura e o envio.
            (IdentityClient.InvalidRequest, "current_password") => await EnterAsync() ?? (Pessoa.IsAdmin ? AskPassword()
                : Reject(StatusCodes.Status409Conflict, "Esta conta deixou de ser de administrador agora, e o convite não saiu. Envie de novo: a senha não é mais necessária.")),
            // E a situação.
            (IdentityClient.NotFound or IdentityClient.NotAllowed, _) => await EnterAsync() ?? RefuseInvite() ?? Reject(StatusCodes.Status503ServiceUnavailable, Unavailable),
            (IdentityClient.DependencyDown, _) => Reject(StatusCodes.Status503ServiceUnavailable,
                "O Identity não conseguiu enviar o convite. O envio de e-mails pode estar desligado, ou o serviço, ocupado. Tente de novo em alguns minutos."),
            _ => await RefuseAsync(answer.Status, answer.Code, " O convite pode já ter saído: confirme com a pessoa antes de repetir, porque um novo invalida o anterior.")
        };
    }

    private IActionResult AskPassword() => Reject(StatusCodes.Status422UnprocessableEntity, NowAdministrator, "Senha");

    private IActionResult? RefuseInvite() => Pessoa switch
    {
        { Pending: false } => Reject(StatusCodes.Status409Conflict, "Esta pessoa já criou a própria senha, e o convite não é mais necessário."),
        { Status: PersonStatus.Suspended } => Reject(StatusCodes.Status409Conflict, "Esta conta está suspensa, e o convite não saiu."),
        _ => null
    };
}
