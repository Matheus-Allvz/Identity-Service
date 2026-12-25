using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace AuthGateway.Pages;

/// <summary>O que o administrador faz com a conta de outra pessoa.</summary>
/// <param name="Titulo">A pergunta da confirmação.</param>
/// <param name="Resumo">Uma linha, para a ficha.</param>
/// <param name="Consequencia">O que acontece com a conta, dito antes de confirmar.</param>
/// <param name="PedeSenha">A de quem age, se a conta é de administrador: devolve ou facilita o acesso, ou não tem volta (ADR-27 §2.4).</param>
/// <param name="Direta">Sem senha a pedir, vale no botão da ficha, sem confirmação.</param>
/// <param name="Feita">O aviso depois de fazer.</param>
/// <param name="Cabe">Vale para a conta nesta situação?</param>
public sealed record AcaoDaConta(string Titulo, string Botao, string Resumo, string Consequencia, bool PedeSenha, bool Direta, string Feita, Func<Person, bool> Cabe);

/// <summary>
/// A confirmação de cada ação sobre a conta de uma pessoa (EP-30, 31, 34, 37, 42, 47, 54, 57 e a situação). A senha de quem age
/// segue o papel que a conta tem agora, e não o da tela que a pessoa abriu; se ele mudou, a ação espera outra confirmação.
/// </summary>
public class AdminPessoaAcaoModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity) : AdminPageModel(antiforgery, settings, verifier, changes, identity)
{
    public const string Deleted = People + "/excluidas";
    public const string Temporary = "senha-temporaria", ChangeEmail = "email", Unlock = "destravar", EndSessions = "encerrar-sessoes",
        Restore = "restaurar", Anonymize = "anonimizar";
    private const string ResetMfa = "segundo-fator", Suspend = "suspender", Reactivate = "reativar", Delete = "excluir";
    private const string Reissued = "TEMP_PASSWORD_REISSUED";

    /// <summary>O Identity invalida o código da troca ao encerrar todas as sessões da conta.</summary>
    private const string CancelsEmailChange = " Uma troca de e-mail ainda não confirmada é cancelada: peça de novo depois.";

    /// <summary>A exclusão apaga os códigos, e a tela dela avisa. A conta comum volta direto da lista, sem a tela que confirma: a lista e o aviso final também dizem.</summary>
    public const string PendingIsLost = " Um convite ou uma troca de e-mail que estava pendente também não volta: peça de novo.";

    // Na ordem da ficha, da que ajuda a pessoa à que não tem volta.
    private static readonly OrderedDictionary<string, AcaoDaConta> Acoes = new()
    {
        [Temporary] = new("Gerar uma senha temporária?", "Gerar senha temporária", "Para entregar à pessoa quando o convite não chega.",
            "A senha aparece uma vez, na próxima tela, para você entregar à pessoa. Ela só serve para criar a senha definitiva. O código do convite e a senha temporária anterior, se houver, deixam de valer.",
            true, false, "", p => p is { Pending: true, Status: not PersonStatus.Suspended }),
        [ResetMfa] = new("Zerar o segundo fator?", "Zerar o segundo fator", "Para quem perdeu o celular e os códigos de recuperação.",
            "O aplicativo cadastrado e os códigos de recuperação param de valer, e todas as sessões da pessoa terminam. Confirme antes que é ela mesma quem pede, por telefone ou pessoalmente." + CancelsEmailChange,
            true, false, "Segundo fator zerado, e as sessões da pessoa terminaram.", p => p.MfaEnabled),
        [ChangeEmail] = new("Trocar o e-mail", "Trocar o e-mail", "Um código vai para o endereço novo, e a pessoa confirma.",
            "Um código vai para o endereço novo e vale por 30 minutos. O e-mail só muda quando a pessoa entrar com o atual e digitar esse código em Minha conta.",
            true, false, "Código enviado ao endereço novo. O e-mail muda quando a pessoa entrar com o atual e digitar o código em Minha conta, na página /conta/email/codigo.",
            p => p is { Pending: false, Status: not PersonStatus.Suspended }),
        ["sessoes"] = new("", "Ver as sessões abertas", "De onde a pessoa está conectada, para encerrar uma ou todas.", "", false, false, "",
            p => p is { Pending: false, Status: not PersonStatus.Suspended }),
        [Unlock] = new("Destravar a conta?", "Destravar", "Zera a contagem de senhas erradas, também a de um lugar só, que não aparece aqui.",
            "A contagem de senhas erradas volta a zero em todos os lugares, e a pessoa pode tentar entrar de novo agora.",
            true, true, "Conta destravada. A pessoa já pode tentar entrar de novo.", p => p is { Status: PersonStatus.Locked } or { Status: PersonStatus.Active, Pending: false }),
        [Reactivate] = new("Reativar a conta?", "Reativar", "A conta volta a funcionar com os acessos que estavam guardados.",
            "A conta volta a ser como antes, com a mesma senha e os projetos que estavam liberados.",
            true, true, "Conta reativada. Os acessos que estavam guardados voltaram a valer.", p => p.Status == PersonStatus.Suspended),
        [Suspend] = new("Suspender a conta?", "Suspender", "A pessoa deixa de entrar até alguém reativar.",
            "A pessoa sai do portal e dos projetos em até um minuto e não entra de novo até alguém reativar a conta. Os acessos liberados ficam guardados." + CancelsEmailChange,
            false, false, "Conta suspensa. A pessoa sai de tudo em até um minuto.", p => p.Status != PersonStatus.Suspended),
        [EndSessions] = new("Encerrar todas as sessões?", "Encerrar todas", "",
            "A pessoa sai do portal e dos projetos em todos os aparelhos, em até um minuto, e pode entrar de novo com a senha." + CancelsEmailChange,
            false, false, "Sessões encerradas. A pessoa sai de tudo em até um minuto e pode entrar de novo.", _ => true),
        [Delete] = new("Excluir a conta?", "Excluir", "Dá para restaurar depois, sem os acessos aos projetos.",
            "A pessoa sai de tudo em até um minuto e perde os acessos aos projetos. A conta vai para as excluídas, e dá para restaurá-la, sem esses acessos." + PendingIsLost,
            false, false, "Conta excluída. Ela fica nesta lista até alguém restaurar.", _ => true),
        [Anonymize] = new("Anonimizar a conta?", "Anonimizar", "Apaga o nome e o e-mail para sempre.",
            "Isto não tem volta. O nome e o e-mail são apagados, a pessoa perde a conta e os acessos, e ninguém consegue restaurá-los.",
            true, false, "", _ => true),
        [Restore] = new("Restaurar a conta?", "Restaurar", "",
            "A conta volta para a lista de pessoas como estava antes da exclusão, com a mesma senha. Os acessos aos projetos não voltam: libere de novo os que ela deve abrir." + PendingIsLost,
            true, true, "Conta restaurada. Os acessos aos projetos não voltam: libere de novo os que ela deve abrir." + PendingIsLost, _ => false)
    };

    private static readonly Dictionary<string, string> Avisos = new()
    {
        ["fator-zerado"] = Acoes[ResetMfa].Feita,
        // Pela própria pessoa, talvez: só o pedido ao Identity encerra as sessões.
        ["fator-desligado"] = "O segundo fator já estava desligado. Para tirar a pessoa do portal, encerre as sessões dela.",
        ["email-pedido"] = Acoes[ChangeEmail].Feita,
        ["destravada"] = Acoes[Unlock].Feita,
        ["reativada"] = Acoes[Reactivate].Feita,
        ["suspensa"] = Acoes[Suspend].Feita,
        ["sessoes-encerradas"] = Acoes[EndSessions].Feita,
        ["restaurada"] = Acoes[Restore].Feita,
        ["propria"] = "Esta é a sua conta. O que dá para mudar nela fica em Minha conta.",
        ["nao-cabe"] = "O que você pediu não vale para a conta na situação de agora, mostrada abaixo."
    };

    /// <summary>O texto do aviso pedido na ficha; nulo se não é um destes.</summary>
    public static string? AvisoDaAcao(string? aviso) => Avisos.GetValueOrDefault(aviso ?? "");

    /// <summary>O que vale para a conta como está agora.</summary>
    public static IEnumerable<KeyValuePair<string, AcaoDaConta>> ParaOferecer(Person person) =>
        Acoes.Where(a => a.Key != EndSessions && a.Value.Cabe(person));

    /// <summary>O que muda a confirmação: de quem é a conta e o papel dela.</summary>
    public static string ContaVista(Person person) => ContaVista(person.Email, person.IsAdmin);

    public static string ContaVista(DeletedPerson person) => ContaVista(person.Email, person.IsAdmin);

    private static string ContaVista(string email, bool admin) => VersionOf(new { email, admin });

    [FromRoute]
    public Guid Id { get; set; }

    [FromRoute(Name = "acao")]
    public string Endereco { get; set; } = "";

    public string Nome => Endereco.ToLowerInvariant();
    public AcaoDaConta Acao => Acoes[Nome];

    /// <summary>A conta, se não está excluída.</summary>
    private Person? Pessoa { get; set; }

    /// <summary>A conta excluída. Só procurada para restaurar, ou para saber se a exclusão pedida já aconteceu.</summary>
    private DeletedPerson? Excluida { get; set; }

    /// <summary>De quem é a conta; nulo se ela não existe mais, ou se o Identity não respondeu.</summary>
    public (string Nome, string Email, bool Administra)? Alvo =>
        Nome == Restore ? Excluida is { } e ? (e.Name, e.Email, e.IsAdmin) : null : Pessoa is { } p ? (p.Name, p.Email, p.IsAdmin) : null;

    /// <summary>A conta não está em situação de receber esta ação: não há o que enviar de novo.</summary>
    public bool Encerrada { get; private set; }

    /// <summary>A tela mostra que a conta mudou.</summary>
    private bool Mudou { get; set; }

    /// <summary>A última senha temporária gerada para a conta: o identificador do registro dela na auditoria.</summary>
    private string Ultima { get; set; } = "";

    private bool JaGerada { get; set; }

    /// <summary>Sem saber de quem é a conta, vale o que a tela anterior pediu.</summary>
    public bool PedeSenha => Acao.PedeSenha && (Alvo?.Administra ?? Digitou("Senha"));

    /// <summary>O que a pessoa viu ao abrir. Depois de um erro continua o de antes, e só avança quando a tela mostra o que mudou.</summary>
    public string? Conta => Alvo is { } alvo && (Mudou || !Digitou("Conta")) ? ContaVista(alvo.Email, alvo.Administra) : Valor("Conta", null);

    /// <summary>Como <see cref="Conta"/>, para a senha temporária não ser trocada sem querer por um envio repetido.</summary>
    public string? Visto => JaGerada ? Ultima : Valor("Visto", Ultima);

    public string Ficha => $"{People}/{Id:D}";
    public string Volta => Nome == Restore ? Deleted : Pessoa == null && Encerrada ? People : Nome == EndSessions ? Ficha + "/sessoes" : Ficha;

    public string EnderecoDaTroca => Settings.PublicOrigin + "/trocar-senha";

    protected override string LimitReached => Nome == ChangeEmail
        ? "Já foram pedidas trocas de e-mail demais para esta conta. Espere uma hora e tente de novo."
        : "Muitos envios seguidos. Espere 15 minutos e tente de novo.";

    protected override async Task<IActionResult?> EnterAsync()
    {
        if (await base.EnterAsync() is { } elsewhere)
        {
            return elsewhere;
        }

        if (!Acoes.TryGetValue(Nome, out var action) || action.Titulo == "")
        {
            return NotFound();
        }

        if (await LoadPeopleAsync() is { } failed)
        {
            return failed;
        }

        (Pessoa, Excluida) = (Pessoas.FirstOrDefault(p => p.Id == Id), null);
        if (Pessoa == null && Nome is Restore or Delete)
        {
            if (await LoadDeletedAsync() is { } unknown)
            {
                return unknown;
            }

            Excluida = Excluidas.FirstOrDefault(p => p.Id == Id);
        }

        return null;
    }

    public async Task<IActionResult> OnGetAsync() => await EnterAsync() is { } elsewhere ? elsewhere
        : Id == Sessao.UserId ? Redirect(Ficha + "?aviso=propria")
        : Pessoa == null && Excluida == null ? NotFound()
        : Nome == Delete && Pessoa == null ? Redirect(Deleted)
        : Pessoa != null && !Acao.Cabe(Pessoa) ? Redirect(Ficha + "?aviso=nao-cabe")
        : await LoadLastAsync() ?? Page();

    public Task<IActionResult> OnPostAsync() => SubmitAsync(Nome == Temporary ? AccountSubject.TemporaryPassword : AccountSubject.Panel,
        ["Conta", "Visto", "Email", "Senha"], async (form, change, print) =>
        {
            if (Settle(form, change, print) is { } settled)
            {
                return settled;
            }

            if (RefuseEmail() is { } wrongEmail)
            {
                return wrongEmail;
            }

            if (PedeSenha && RejectBlank(form, "Senha") is { } blank)
            {
                return blank;
            }

            var password = PedeSenha ? form["Senha"].ToString() : null;
            if (Nome != Temporary)
            {
                var answer = await ActAsync(password);
                return answer.Status == IdentityStatus.Ok ? Accept(change, print, new(Destination)) : await RefuseActionAsync(answer, form, change, print);
            }

            // Outra foi gerada desde que a tela abriu: por outra pessoa, ou por um envio daqui cuja resposta se perdeu. Gerar mais uma
            // tiraria o valor da que já pode ter sido entregue.
            // ponytail: entre esta leitura e a geração cabe outra, por milissegundos; se incomodar, a última vista no pedido ao Identity.
            if (await LoadLastAsync() is { } failed)
            {
                return failed;
            }

            if (form["Visto"] != Ultima)
            {
                JaGerada = true;
                return Reject(StatusCodes.Status409Conflict,
                    "Uma senha temporária desta conta já foi gerada depois que você abriu esta tela, e ela não aparece de novo. Se ninguém a entregou à pessoa, gere outra: a anterior deixa de valer.");
            }

            var created = await Identity.CreateTemporaryPasswordAsync(Sessao, Id, password, ClientIp);
            return created.Value is { } value ? Accept(change, print, new(null, Password: value)) : await RefuseActionAsync(created, form, change, print);
        });

    /// <summary>Para onde vai depois de feita, e também quando já estava feita.</summary>
    private string Destination => Nome switch
    {
        ResetMfa => Ficha + "?aviso=fator-zerado",
        ChangeEmail => Ficha + "?aviso=email-pedido",
        Unlock => Ficha + "?aviso=destravada",
        Suspend => Ficha + "?aviso=suspensa",
        Reactivate => Ficha + "?aviso=reativada",
        EndSessions => Ficha + "?aviso=sessoes-encerradas",
        Restore => Ficha + "?aviso=restaurada",
        Delete => Deleted + "?aviso=excluida",
        _ => People + "?aviso=anonimizada"
    };

    private Task<IdentityResult<string>> ActAsync(string? password) => Nome switch
    {
        ResetMfa => Identity.ResetMfaAsync(Sessao, Id, password, ClientIp),
        ChangeEmail => Identity.RequestPersonEmailChangeAsync(Sessao, Id, Email!.Trim(), password, ClientIp),
        Unlock => Identity.UnlockPersonAsync(Sessao, Id, password, ClientIp),
        Suspend or Reactivate => Identity.SetPersonStatusAsync(Sessao, Id, active: Nome == Reactivate, password, ClientIp),
        EndSessions => Identity.RevokePersonSessionsAsync(Sessao, Id, sessionId: null, ClientIp),
        Restore => Identity.RestorePersonAsync(Sessao, Id, password, ClientIp),
        Delete => Identity.DeletePersonAsync(Sessao, Id, ClientIp),
        Anonymize => Identity.AnonymizePersonAsync(Sessao, Id, password, ClientIp),
        _ => throw new InvalidOperationException()
    };

    /// <summary>A resposta que a situação de agora já dá, sem chamar o Identity; nula se a ação segue.</summary>
    private IActionResult? Settle(IFormCollection form, AccountChange change, byte[] print)
    {
        if (Id == Sessao.UserId)
        {
            return Close(StatusCodes.Status409Conflict, "Esta é a sua própria conta, e pelo painel nada foi feito com ela. Use Minha conta.");
        }

        if (Nome == ResetMfa && Pessoa is { MfaEnabled: false })
        {
            return Accept(change, print, new(Ficha + "?aviso=fator-desligado"));
        }

        // Já está assim: outra pessoa fez, ou a resposta de um envio anterior se perdeu.
        if (Nome switch
        {
            Suspend => Pessoa is { Status: PersonStatus.Suspended },
            Reactivate => Pessoa is { Status: not PersonStatus.Suspended },
            Delete => Excluida != null,
            Restore => Pessoa != null,
            _ => false
        })
        {
            return Accept(change, print, new(Destination));
        }

        if (Alvo is not { } target)
        {
            return Close(StatusCodes.Status404NotFound, "Esta conta não está mais aqui: já foi excluída ou anonimizada, talvez por um envio anterior seu. Este envio não mudou nada.");
        }

        if (form["Conta"] != ContaVista(target.Email, target.Administra))
        {
            Mudou = true;
            return Reject(StatusCodes.Status409Conflict,
                $"Esta conta mudou depois que você abriu a tela, e este envio não mudou nada. Ela agora {(target.Administra ? "administra o portal" : "é uma conta comum")} e usa o e-mail {target.Email}. Confira e, se ainda for o caso, confirme de novo.");
        }

        return Pessoa == null || Acao.Cabe(Pessoa) ? null : Close(StatusCodes.Status409Conflict,
            (Pessoa.Status == PersonStatus.Suspended ? "Esta conta está suspensa"
                : Pessoa.Pending ? "Esta pessoa ainda não criou a própria senha"
                : "Esta pessoa já criou a própria senha") + ", e este envio não mudou nada.");
    }

    private PageResult Close(int status, string error)
    {
        Encerrada = true;
        return Reject(status, error);
    }

    /// <summary>O e-mail digitado: o novo, na troca, ou o da própria conta, para confirmar a anonimização. Nula se serve.</summary>
    private IActionResult? RefuseEmail()
    {
        var typed = Email?.Trim() ?? "";
        var same = typed.Equals(Alvo!.Value.Email, StringComparison.OrdinalIgnoreCase);
        var error = Nome switch
        {
            ChangeEmail => typed == "" ? "Digite o e-mail." : same ? "Este já é o e-mail da conta." : IsNewEmail(typed) ? null : InvalidNewEmail,
            Anonymize => same ? null : "Digite o e-mail desta conta, como aparece acima.",
            _ => null
        };
        return error == null ? null : Reject(StatusCodes.Status422UnprocessableEntity, error, "Email");
    }

    /// <summary>Só para a senha temporária. Nulo: a última está em <see cref="Ultima"/>. Senão, a resposta a dar.</summary>
    private async Task<IActionResult?> LoadLastAsync()
    {
        if (Nome != Temporary)
        {
            return null;
        }

        var history = await Identity.GetHistoryAsync(Sessao, Id, Reissued, from: null, ClientIp, HttpContext.RequestAborted);
        Ultima = history.Value?.Events.FirstOrDefault()?.Id.ToString() ?? "";
        return history.Value == null ? await WithoutListAsync(history.Status) : null;
    }

    private async Task<IActionResult> RefuseActionAsync<T>(IdentityResult<T> answer, IFormCollection form, AccountChange change, byte[] print) where T : class
    {
        switch (answer.Code, answer.Field)
        {
            // O papel ou a situação da conta mudou entre a leitura e o envio.
            case (IdentityClient.InvalidRequest, "current_password"):
            case (IdentityClient.NotFound or IdentityClient.NotAllowed, _):
            case (IdentityClient.ProtectedAccount, _) when Nome == Restore:
                return await EnterAsync() ?? Settle(form, change, print) ?? Reject(StatusCodes.Status503ServiceUnavailable, Unavailable);
            case (IdentityClient.ProtectedAccount, _):
                return Reject(StatusCodes.Status409Conflict, "O portal ficaria sem nenhum administrador ativo, e nada foi feito. Antes, passe a administração para outra conta.");
            case (IdentityClient.AlreadyInUse, _):
                return Reject(StatusCodes.Status409Conflict, "Este e-mail já é de outra conta, que pode estar entre as excluídas. Nada foi enviado.", "Email");
            case (IdentityClient.InvalidFormat, _) when Nome == ChangeEmail && !PedeSenha:
                return Reject(StatusCodes.Status422UnprocessableEntity, InvalidNewEmail, "Email");
            case (IdentityClient.DependencyDown, _) when Nome == ChangeEmail:
                return Reject(StatusCodes.Status503ServiceUnavailable,
                    "O Identity não conseguiu enviar o código. O envio de e-mails pode estar desligado, ou o serviço, ocupado. Tente de novo em alguns minutos.");
            default:
                return await RefuseAsync(answer.Status, answer.Code,
                    Nome == Temporary ? " A senha pode já ter sido gerada, e não aparece de novo: envie outra vez para conferir." : CheckFirst);
        }
    }
}
