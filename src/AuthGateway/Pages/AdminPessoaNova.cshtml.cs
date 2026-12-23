using AuthGateway.Verificacao;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Mvc;

namespace AuthGateway.Pages;

/// <summary>Cria a conta de uma pessoa e manda o convite (EP-54). Criar administrador pede a senha de quem cria.</summary>
public class AdminPessoaNovaModel(IAntiforgery antiforgery, GatewaySettings settings, SessionVerifier verifier, AccountChanges changes,
    IIdentityClient identity) : AdminPageModel(antiforgery, settings, verifier, changes, identity)
{
    private const string Administrator = "administrador";

    public static readonly IReadOnlyList<(string Valor, string Texto)> Papeis =
        [("comum", "Conta comum"), (Administrator, "Administra o portal")];

    /// <summary>A conta que já tem este e-mail, se ela está na lista.</summary>
    public Person? Existente { get; private set; }

    /// <summary>O e-mail é de uma conta excluída, que dá para restaurar.</summary>
    public bool FoiExcluida { get; private set; }

    /// <summary>Sem JavaScript, o campo aparece depois que a pessoa escolhe criar um administrador e envia.</summary>
    public bool PedeSenha => Valor("Papel", null) == Administrator;

    /// <summary>A tela só está pedindo a senha: não houve erro.</summary>
    public bool FaltaSenha => PedeSenha && !Digitou("Senha");

    public async Task<IActionResult> OnGetAsync() => await EnterAsync() ?? Page();

    public Task<IActionResult> OnPostAsync() => SubmitAsync(AccountSubject.Panel, ["Email", "Nome", "Papel", "Senha"], async (form, change, print) =>
    {
        var (email, name, admin) = (form["Email"].ToString().Trim(), form["Nome"].ToString().Trim(), form["Papel"] == Administrator);
        if (!IsNewEmail(email))
        {
            return Invalid(InvalidNewEmail, "Email");
        }

        if (Papeis.All(p => p.Valor != form["Papel"]))
        {
            return Invalid("Escolha o papel.", "Papel");
        }

        if (FaltaSenha)
        {
            return Page();
        }

        if (admin && RejectBlank(form, "Senha") is { } blank)
        {
            return blank;
        }

        var answer = await Identity.CreatePersonAsync(Sessao, email, name, admin, admin ? form["Senha"].ToString() : null, ClientIp);
        if (answer.Value is { } created)
        {
            return Accept(change, print, new($"{People}/{created.Id:D}?aviso={(created.InviteSent ? "convidada" : "sem-convite")}"));
        }

        return (answer.Code, answer.Field) switch
        {
            (IdentityClient.AlreadyInUse, _) => await RefuseRepeatedAsync(email, name, admin, change, print),
            (IdentityClient.InvalidRequest, "name") => Invalid(InvalidName, "Nome"),
            (IdentityClient.InvalidRequest, "email") => Invalid(InvalidNewEmail, "Email"),
            (IdentityClient.InvalidRequest, "current_password") when admin => Invalid("Digite a sua senha.", "Senha"),
            (IdentityClient.InvalidRequest, _) => Invalid("Os dados não foram aceitos, e nada foi criado. Confira os campos e tente de novo.", null),
            (IdentityClient.InvalidFormat, _) when !admin => Invalid("O Identity não aceitou este e-mail.", "Email"),
            _ => await RefuseAsync(answer.Status, answer.Code, " A conta pode já ter sido criada: confira na lista de pessoas antes de repetir.")
        };
    });

    /// <summary>O Identity só diz que o e-mail está em uso. O resto sai das listas: a das contas e a das excluídas.</summary>
    private async Task<IActionResult> RefuseRepeatedAsync(string email, string name, bool admin, AccountChange change, byte[] print)
    {
        if (await LoadPeopleAsync() is { } elsewhere)
        {
            return elsewhere;
        }

        Existente = Pessoas.FirstOrDefault(p => p.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
        // Igual ao pedido e ainda sem senha: a resposta de um envio anterior se perdeu, e não dá para saber do convite.
        if (Existente is { Pending: true } && (Existente.Name, Existente.IsAdmin) == (name, admin))
        {
            return Accept(change, print, new($"{People}/{Existente.Id:D}?aviso=ja-criada"));
        }

        if (Existente == null && await LoadDeletedAsync() is { } failed)
        {
            return failed;
        }

        FoiExcluida = Existente == null && Excluidas.Any(p => p.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
        return Reject(StatusCodes.Status409Conflict, Existente != null
            ? $"Este e-mail já é da conta de {Existente.Name}. Nada foi criado nem mudado."
            : FoiExcluida
            ? "Este e-mail é de uma conta excluída, que ainda o guarda. Restaure essa conta ou use outro e-mail. Nada foi criado."
            : "Este e-mail já é de uma conta que não aparece na lista de pessoas. Tente de novo em alguns instantes. Nada foi criado.", "Email");
    }

    private IActionResult Invalid(string error, string? field) => Reject(StatusCodes.Status422UnprocessableEntity, error, field);
}
