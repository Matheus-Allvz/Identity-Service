using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace AuthGateway;

public enum IdentityStatus
{
    Ok,

    /// <summary>O Identity respondeu que não (<c>401</c>, <c>403</c>, pedido inválido ou regra da conta): o <c>code</c> diz o motivo.</summary>
    Refused,

    /// <summary>Não houve resposta que sirva: erro de rede, prazo estourado, 5xx ou resposta fora do contrato.</summary>
    Unavailable
}

/// <param name="Value">Preenchido se e só se <c>Ok</c>.</param>
/// <param name="Code">O <c>code</c> do erro, quando o Identity mandou um.</param>
/// <param name="CorrelationId">O identificador da chamada, o mesmo do log e da auditoria do Identity.</param>
/// <param name="Field">O campo do corpo que falhou, quando o Identity o diz. Só para comparar com os nomes conhecidos.</param>
public sealed record IdentityResult<T>(IdentityStatus Status, T? Value = null, string? Code = null, Guid CorrelationId = default, string? Field = null)
    where T : class;

public sealed record SessionTokens(string AccessToken, DateTimeOffset AccessExpiresAt, string RefreshToken);

/// <summary>A senha está certa, mas falta o segundo fator. <paramref name="Enroll"/>: a conta ainda vai cadastrá-lo.</summary>
public sealed record MfaChallenge(string Token, bool Enroll);

/// <summary>Um ou outro: a sessão, ou o que falta para ela.</summary>
public sealed record LoginAnswer(SessionTokens? Tokens, MfaChallenge? Challenge);

/// <param name="Secret">Em base32, para digitar no aplicativo.</param>
/// <param name="Uri">O endereço <c>otpauth</c>, para o QR.</param>
public sealed record MfaEnrollment(string Secret, string Uri);

/// <param name="RecoveryCodes">Só quando o código confirmou um cadastro; o Identity os mostra uma vez.</param>
public sealed record MfaAnswer(SessionTokens Tokens, IReadOnlyList<string>? RecoveryCodes);

public sealed record Account(Guid UserId, string Email, string Name, bool IsAdmin, IReadOnlyList<ProjectView> Projects, bool MfaEnabled);

/// <summary>Uma sessão aberta no Identity.</summary>
/// <param name="LastUsedAt">A última renovação do token de acesso, que dura 15 minutos.</param>
/// <param name="OriginIp">De onde a pessoa entrou.</param>
public sealed record OpenSession(Guid Id, DateTimeOffset CreatedAt, DateTimeOffset LastUsedAt, string? OriginIp, bool Current);

/// <summary>O que se edita em um projeto.</summary>
public sealed record ProjectData(string Name, string Url, string Icon, int SortOrder);

/// <summary>Um projeto como o painel o vê, ativo ou suspenso.</summary>
public sealed record AdminProject(Guid Id, string Slug, ProjectData Data, bool Active);

public enum PersonStatus
{
    Active,

    /// <summary>Muitas senhas erradas: ninguém entra nela até o prazo da trava acabar.</summary>
    Locked,
    Suspended
}

/// <summary>Uma conta como o painel a vê. O Identity não lista as excluídas.</summary>
/// <param name="Pending">Ainda não criou a própria senha: espera o convite ou a senha temporária.</param>
/// <param name="Access">O papel em cada projeto liberado, pelo <c>slug</c>, inclusive nos suspensos.</param>
public sealed record Person(Guid Id, string Email, string Name, bool IsAdmin, PersonStatus Status, bool Pending, bool MfaEnabled,
    IReadOnlyDictionary<string, string> Access);

/// <summary>Uma conta excluída que ainda dá para restaurar.</summary>
public sealed record DeletedPerson(Guid Id, string Email, string Name, bool IsAdmin, DateTimeOffset DeletedAt);

/// <summary>A senha que o administrador entrega à pessoa. O Identity só a mostra uma vez.</summary>
public sealed record TemporaryPassword(string Value, DateTimeOffset ExpiresAt);

/// <summary>Um registro da auditoria sobre a conta. Os tipos e os motivos são os do Identity.</summary>
public sealed record AccountEvent(Guid Id, string Type, DateTimeOffset At, string? Ip, string? Reason);

/// <param name="Complete">Falso: havia mais do que <see cref="MaxPages"/> páginas, e os mais antigos ficaram de fora.</param>
public sealed record AccountHistory(IReadOnlyList<AccountEvent> Events, bool Complete)
{
    public const int MaxPages = 10;
}

/// <param name="InviteSent">Falso: o envio de e-mails está desligado no Identity.</param>
public sealed record CreatedPerson(Guid Id, bool InviteSent);

/// <summary>As rotas do Identity que o gateway usa. O IP do cliente é obrigatório: é por ele que o Identity conta as tentativas.</summary>
public interface IIdentityClient
{
    Task<IdentityResult<LoginAnswer>> LoginAsync(string email, string password, IPAddress clientIp, CancellationToken ct);

    /// <summary>EP-55: o segredo do aparelho. Repetir com o mesmo token dá o mesmo segredo.</summary>
    Task<IdentityResult<MfaEnrollment>> EnrollAsync(MfaChallenge challenge, IPAddress clientIp, CancellationToken ct);

    /// <summary>EP-55 ou EP-56: conclui o login com o código, cadastrando o aparelho se for o caso.</summary>
    Task<IdentityResult<MfaAnswer>> SendCodeAsync(MfaChallenge challenge, string code, IPAddress clientIp, CancellationToken ct);

    /// <summary>EP-16: só para quem tem senha temporária.</summary>
    Task<IdentityResult<string>> ChangePasswordAsync(string email, string current, string password, IPAddress clientIp, CancellationToken ct);

    /// <summary>EP-24: a resposta é a mesma, exista a conta ou não.</summary>
    Task<IdentityResult<string>> RequestPasswordResetAsync(string email, IPAddress clientIp, CancellationToken ct);

    /// <summary>EP-25.</summary>
    Task<IdentityResult<string>> ResetPasswordAsync(string email, string code, string password, IPAddress clientIp, CancellationToken ct);

    /// <summary>EP-44.</summary>
    Task<IdentityResult<string>> AcceptInviteAsync(string email, string code, string password, IPAddress clientIp, CancellationToken ct);

    /// <summary>EP-51: a conta e os projetos que ela abre agora.</summary>
    Task<IdentityResult<Account>> GetProjectsAsync(string accessToken, IPAddress clientIp, CancellationToken ct);

    Task<IdentityResult<SessionTokens>> RefreshAsync(string refreshToken, IPAddress clientIp, CancellationToken ct);

    Task<IdentityStatus> LogoutAsync(string accessToken, IPAddress clientIp, CancellationToken ct);

    // As da própria conta: quem age e sobre quem saem da sessão, nunca do que a pessoa enviou. As que mudam algo não têm
    // cancelamento: a mudança pode já ter valido, e a resposta traz o que não se repete.

    /// <summary>EP-40.</summary>
    Task<IdentityResult<IReadOnlyList<OpenSession>>> GetSessionsAsync(GatewaySession session, IPAddress clientIp, CancellationToken ct);

    /// <summary>EP-41.</summary>
    Task<IdentityResult<string>> RevokeSessionAsync(GatewaySession session, Guid sessionId, IPAddress clientIp);

    /// <summary>EP-55: o segredo do aparelho novo. <paramref name="code"/>: do segundo fator atual, se a conta tem um.</summary>
    Task<IdentityResult<MfaEnrollment>> EnrollDeviceAsync(GatewaySession session, string password, string? code, IPAddress clientIp);

    /// <summary>EP-55: o aparelho novo passa a valer. Devolve os códigos de recuperação.</summary>
    Task<IdentityResult<IReadOnlyList<string>>> ConfirmDeviceAsync(GatewaySession session, string code, IPAddress clientIp);

    /// <summary>EP-58.</summary>
    Task<IdentityResult<IReadOnlyList<string>>> RenewRecoveryCodesAsync(GatewaySession session, string password, string code, IPAddress clientIp);

    /// <summary>EP-58.</summary>
    Task<IdentityResult<string>> DisableMfaAsync(GatewaySession session, string password, string code, IPAddress clientIp);

    /// <summary>EP-34: o código vai para o endereço novo.</summary>
    Task<IdentityResult<string>> RequestEmailChangeAsync(GatewaySession session, string email, string password, IPAddress clientIp);

    /// <summary>EP-35: troca o e-mail e encerra todas as sessões da conta.</summary>
    Task<IdentityResult<string>> ConfirmEmailChangeAsync(GatewaySession session, string code, IPAddress clientIp);

    // As do painel: o Identity só atende administrador.

    /// <summary>EP-52: todos os projetos, inclusive os suspensos.</summary>
    Task<IdentityResult<IReadOnlyList<AdminProject>>> ListProjectsAsync(GatewaySession session, IPAddress clientIp, CancellationToken ct);

    /// <summary>EP-52.</summary>
    Task<IdentityResult<AdminProject>> CreateProjectAsync(GatewaySession session, string slug, ProjectData data, IPAddress clientIp);

    /// <summary>EP-52: manda só o que difere de <paramref name="current"/>, para não desfazer o que outra pessoa mudou no resto.</summary>
    Task<IdentityResult<AdminProject>> UpdateProjectAsync(GatewaySession session, AdminProject current, ProjectData data, IPAddress clientIp);

    /// <summary>EP-52: suspende ou reativa.</summary>
    Task<IdentityResult<AdminProject>> SetProjectStatusAsync(GatewaySession session, Guid projectId, bool active, IPAddress clientIp);

    /// <summary>EP-54: todas as contas, em ordem de nome.</summary>
    Task<IdentityResult<IReadOnlyList<Person>>> ListPeopleAsync(GatewaySession session, IPAddress clientIp, CancellationToken ct);

    /// <summary>EP-54: cria a conta e manda o convite.</summary>
    /// <param name="ownPassword">A de quem está criando, só para criar administrador; em conta comum, o Identity recusa o pedido com ela.</param>
    Task<IdentityResult<CreatedPerson>> CreatePersonAsync(GatewaySession session, string email, string name, bool admin, string? ownPassword, IPAddress clientIp);

    /// <summary>EP-33.</summary>
    Task<IdentityResult<string>> RenamePersonAsync(GatewaySession session, Guid personId, string name, IPAddress clientIp);

    /// <summary>EP-54: outro código, que substitui o anterior.</summary>
    /// <param name="ownPassword">A de quem está reenviando, só se a conta é de administrador.</param>
    Task<IdentityResult<string>> ResendInviteAsync(GatewaySession session, Guid personId, string? ownPassword, IPAddress clientIp);

    // Sobre a conta de outra pessoa. ownPassword: a de quem age, só se a conta é de administrador; nas outras o Identity recusa o
    // pedido com ela.

    /// <summary>EP-54: as contas excluídas que dá para restaurar, em ordem de nome.</summary>
    Task<IdentityResult<IReadOnlyList<DeletedPerson>>> ListDeletedPeopleAsync(GatewaySession session, IPAddress clientIp, CancellationToken ct);

    /// <summary>EP-54: só para quem ainda não criou a própria senha.</summary>
    Task<IdentityResult<TemporaryPassword>> CreateTemporaryPasswordAsync(GatewaySession session, Guid personId, string? ownPassword, IPAddress clientIp);

    /// <summary>EP-57: tira o segundo fator e encerra as sessões da conta.</summary>
    Task<IdentityResult<string>> ResetMfaAsync(GatewaySession session, Guid personId, string? ownPassword, IPAddress clientIp);

    /// <summary>EP-34: o código vai para o endereço novo, e só a pessoa o confirma.</summary>
    Task<IdentityResult<string>> RequestPersonEmailChangeAsync(GatewaySession session, Guid personId, string email, string? ownPassword, IPAddress clientIp);

    /// <summary>EP-37.</summary>
    Task<IdentityResult<string>> UnlockPersonAsync(GatewaySession session, Guid personId, string? ownPassword, IPAddress clientIp);

    /// <summary>Suspende ou reativa a conta.</summary>
    Task<IdentityResult<string>> SetPersonStatusAsync(GatewaySession session, Guid personId, bool active, string? ownPassword, IPAddress clientIp);

    /// <summary>EP-40. Fica na auditoria quem olhou.</summary>
    Task<IdentityResult<IReadOnlyList<OpenSession>>> GetPersonSessionsAsync(GatewaySession session, Guid personId, IPAddress clientIp, CancellationToken ct);

    /// <summary>EP-41, uma sessão, ou EP-42, todas.</summary>
    /// <param name="sessionId">Nulo: todas.</param>
    Task<IdentityResult<string>> RevokePersonSessionsAsync(GatewaySession session, Guid personId, Guid? sessionId, IPAddress clientIp);

    /// <summary>EP-30.</summary>
    Task<IdentityResult<string>> DeletePersonAsync(GatewaySession session, Guid personId, IPAddress clientIp);

    /// <summary>EP-31.</summary>
    Task<IdentityResult<string>> RestorePersonAsync(GatewaySession session, Guid personId, string? ownPassword, IPAddress clientIp);

    /// <summary>EP-47.</summary>
    Task<IdentityResult<string>> AnonymizePersonAsync(GatewaySession session, Guid personId, string? ownPassword, IPAddress clientIp);

    /// <summary>EP-39: o que aconteceu com a conta, do mais novo ao mais antigo.</summary>
    /// <param name="types">Os tipos do Identity, separados por vírgula.</param>
    Task<IdentityResult<AccountHistory>> GetHistoryAsync(GatewaySession session, Guid personId, string types, DateTimeOffset? from, IPAddress clientIp, CancellationToken ct);

    /// <summary>EP-53: libera o projeto ou troca o papel nele.</summary>
    Task<IdentityResult<string>> SetAccessAsync(GatewaySession session, Guid projectId, Guid personId, string role, IPAddress clientIp);

    /// <summary>EP-53.</summary>
    Task<IdentityResult<string>> RemoveAccessAsync(GatewaySession session, Guid projectId, Guid personId, IPAddress clientIp);
}

public sealed class IdentityClient(HttpClient http, GatewaySettings settings, TimeProvider time, ILogger<IdentityClient> logger) : IIdentityClient
{
    public const string InvalidFormat = "ERR-VAL-003";
    public const string LimitReached = "ERR-REQ-005";
    public const string InvalidRequest = "ERR-VAL-001";
    public const string WrongPassword = "ERR-AUTH-001";
    public const string PasswordChangeRequired = "ERR-AUTH-011";
    public const string WrongCode = "ERR-AUTH-012";
    public const string AlreadyInUse = "ERR-CTX-005";
    public const string NotFound = "ERR-CTX-008";
    public const string NotAllowed = "ERR-CTX-007";
    public const string ProtectedAccount = "ERR-CTX-009";
    public const string DependencyDown = "ERR-SYS-002";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true
    };

    private sealed record TokenBody(string AccessToken, int ExpiresIn, string RefreshToken);
    private sealed record MfaBody(bool MfaRequired = false, string? MfaToken = null, bool Enroll = false);
    private sealed record EnrollmentBody(string SecretBase32, string OtpauthUri);
    private sealed record RecoveryBody(List<string>? RecoveryCodes = null);
    private sealed record UserBody(Guid Id, string Email, string Name, string PlatformRole, bool MfaEnabled = false);
    private sealed record ProjectsBody(UserBody User, List<ProjectBody> Projects);
    private sealed record ProjectBody(string Slug, string Name, string Icon, string Role, string? Url = null);
    private sealed record SessionsBody(List<SessionBody> Items);
    private sealed record SessionBody(Guid SessionId, DateTimeOffset CreatedAt, DateTimeOffset LastUsedAt, bool Current, string? OriginIp = null);
    private sealed record AdminProjectBody(Guid Id, string Slug, string Name, string Url, string Icon, int SortOrder, string Status);
    private sealed record PeopleBody(List<PersonBody> Items, int TotalPages);
    private sealed record PersonBody(Guid Id, string Email, string Name, string PlatformRole, string Status, bool PendingPasswordChange, bool MfaEnabled, List<AccessBody> Projects);
    private sealed record AccessBody(string Slug, string Role);
    private sealed record DeletedPeopleBody(List<DeletedPersonBody> Items, int TotalPages);
    private sealed record DeletedPersonBody(Guid Id, string Email, string Name, string PlatformRole, DateTimeOffset DeletedAt);
    private sealed record TemporaryPasswordBody(string TemporaryPassword, DateTimeOffset TemporaryPasswordExpiresAt);
    private sealed record HistoryBody(List<EventBody> Items, int TotalPages);
    private sealed record EventBody(Guid EventId, string EventType, DateTimeOffset CreatedAt, Guid? UserId = null, string? IpAddress = null, JsonElement? Metadata = null);
    private sealed record CreatedBody(Guid Id, bool InviteSent);
    private sealed record ProblemBody(string? Code = null, string? Field = null);

    public Task<IdentityResult<LoginAnswer>> LoginAsync(string email, string password, IPAddress clientIp, CancellationToken ct)
    {
        var start = time.GetUtcNow();
        return SendAsync(HttpMethod.Post, "/api/v1/auth/login", new { email, password }, null, clientIp, 10,
            json => Read<MfaBody>(json) is { MfaRequired: true } mfa
                ? new LoginAnswer(null, new MfaChallenge(mfa.MfaToken ?? throw new JsonException(), mfa.Enroll))
                : new LoginAnswer(ReadTokens(json, start), null), ct);
    }

    public Task<IdentityResult<MfaEnrollment>> EnrollAsync(MfaChallenge challenge, IPAddress clientIp, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "/api/v1/auth/mfa/enroll", new { mfa_token = challenge.Token }, null, clientIp, 5, ReadEnrollment, ct);

    public Task<IdentityResult<MfaAnswer>> SendCodeAsync(MfaChallenge challenge, string code, IPAddress clientIp, CancellationToken ct)
    {
        var start = time.GetUtcNow();
        return SendAsync(HttpMethod.Post, "/api/v1/auth/mfa/" + (challenge.Enroll ? "confirm" : "verify"),
            new { mfa_token = challenge.Token, code }, null, clientIp, 10,
            json => new MfaAnswer(ReadTokens(json, start), Read<RecoveryBody>(json).RecoveryCodes), ct);
    }

    public Task<IdentityResult<string>> ChangePasswordAsync(string email, string current, string password, IPAddress clientIp, CancellationToken ct) =>
        PostAsync("/api/v1/auth/change-password", new { email, current_password = current, new_password = password }, clientIp, ct);

    public Task<IdentityResult<string>> RequestPasswordResetAsync(string email, IPAddress clientIp, CancellationToken ct) =>
        PostAsync("/api/v1/auth/password-reset/request", new { email }, clientIp, ct);

    public Task<IdentityResult<string>> ResetPasswordAsync(string email, string code, string password, IPAddress clientIp, CancellationToken ct) =>
        PostAsync("/api/v1/auth/password-reset/confirm", new { email, code, new_password = password }, clientIp, ct);

    public Task<IdentityResult<string>> AcceptInviteAsync(string email, string code, string password, IPAddress clientIp, CancellationToken ct) =>
        PostAsync("/api/v1/auth/invite/accept", new { email, code, new_password = password }, clientIp, ct);

    /// <summary>Rota anônima de senha: o que interessa é o status e o <c>code</c>.</summary>
    private Task<IdentityResult<string>> PostAsync(string path, object body, IPAddress clientIp, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, path, body, null, clientIp, 10, _ => "", ct);

    public Task<IdentityResult<Account>> GetProjectsAsync(string accessToken, IPAddress clientIp, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, "/api/v1/auth/me/projects", null, accessToken, clientIp, 2, json =>
        {
            var (user, projects) = Read<ProjectsBody>(json);
            var valid = new List<ProjectView>();
            foreach (var project in projects)
            {
                if (Uri.TryCreate(project.Url, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps && ReturnUrl.IsInDomain(url, settings.CookieDomain))
                {
                    valid.Add(new(project.Slug, project.Name, url, project.Icon, project.Role));
                }
                else
                {
                    logger.LogWarning("Projeto {Slug} fora da lista: o endereço cadastrado não é https absoluto, dentro do domínio do cookie.", project.Slug);
                }
            }

            return new Account(user.Id, user.Email, user.Name, user.PlatformRole == Administrator, valid, user.MfaEnabled);
        }, ct);

    public Task<IdentityResult<SessionTokens>> RefreshAsync(string refreshToken, IPAddress clientIp, CancellationToken ct)
    {
        var start = time.GetUtcNow();
        return SendAsync(HttpMethod.Post, "/api/v1/auth/refresh", new { refresh_token = refreshToken }, null, clientIp, 5,
            json => ReadTokens(json, start), ct);
    }

    public async Task<IdentityStatus> LogoutAsync(string accessToken, IPAddress clientIp, CancellationToken ct) =>
        (await SendAsync(HttpMethod.Post, "/api/v1/auth/logout", null, accessToken, clientIp, 5, _ => "", ct)).Status;

    public Task<IdentityResult<IReadOnlyList<OpenSession>>> GetSessionsAsync(GatewaySession session, IPAddress clientIp, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, Own(session, "sessions"), null, session.AccessToken, clientIp, 5, ReadSessions, ct);

    public Task<IdentityResult<string>> RevokeSessionAsync(GatewaySession session, Guid sessionId, IPAddress clientIp) =>
        ActAsync(HttpMethod.Delete, Own(session, $"sessions/{sessionId:D}"), null, session, clientIp, _ => "");

    public Task<IdentityResult<MfaEnrollment>> EnrollDeviceAsync(GatewaySession session, string password, string? code, IPAddress clientIp) =>
        ActAsync(HttpMethod.Post, OwnMfa + "/enroll", code == null ? new { password } : new { password, code }, session, clientIp, ReadEnrollment);

    public Task<IdentityResult<IReadOnlyList<string>>> ConfirmDeviceAsync(GatewaySession session, string code, IPAddress clientIp) =>
        ActAsync(HttpMethod.Post, OwnMfa + "/confirm", new { code }, session, clientIp, ReadRecoveryCodes);

    public Task<IdentityResult<IReadOnlyList<string>>> RenewRecoveryCodesAsync(GatewaySession session, string password, string code, IPAddress clientIp) =>
        ActAsync(HttpMethod.Post, OwnMfa + "/recovery-codes", new { password, code }, session, clientIp, ReadRecoveryCodes);

    public Task<IdentityResult<string>> DisableMfaAsync(GatewaySession session, string password, string code, IPAddress clientIp) =>
        ActAsync(HttpMethod.Delete, OwnMfa, new { password, code }, session, clientIp, _ => "");

    public Task<IdentityResult<string>> RequestEmailChangeAsync(GatewaySession session, string email, string password, IPAddress clientIp) =>
        ActAsync(HttpMethod.Post, Own(session, "email-change"), new { new_email = email, current_password = password }, session, clientIp, _ => "");

    public Task<IdentityResult<string>> ConfirmEmailChangeAsync(GatewaySession session, string code, IPAddress clientIp) =>
        ActAsync(HttpMethod.Post, Own(session, "email-change/confirm"), new { code }, session, clientIp, _ => "");

    public Task<IdentityResult<IReadOnlyList<AdminProject>>> ListProjectsAsync(GatewaySession session, IPAddress clientIp, CancellationToken ct) =>
        SendAsync<IReadOnlyList<AdminProject>>(HttpMethod.Get, Projects, null, session.AccessToken, clientIp, 5,
            json => [.. Read<List<AdminProjectBody>>(json).Select(ToProject)], ct);

    public Task<IdentityResult<AdminProject>> CreateProjectAsync(GatewaySession session, string slug, ProjectData data, IPAddress clientIp) =>
        ActAsync(HttpMethod.Post, Projects, new { slug, name = data.Name, url = data.Url, icon = data.Icon, sort_order = data.SortOrder }, session, clientIp, ReadProject);

    public Task<IdentityResult<AdminProject>> UpdateProjectAsync(GatewaySession session, AdminProject current, ProjectData data, IPAddress clientIp)
    {
        var changes = new Dictionary<string, object>();
        void Add<TValue>(string name, TValue before, TValue after) where TValue : notnull
        {
            if (!before.Equals(after))
            {
                changes[name] = after;
            }
        }

        Add("name", current.Data.Name, data.Name);
        Add("url", current.Data.Url, data.Url);
        Add("icon", current.Data.Icon, data.Icon);
        Add("sort_order", current.Data.SortOrder, data.SortOrder);
        return ActAsync(HttpMethod.Patch, $"{Projects}/{current.Id:D}", changes, session, clientIp, ReadProject);
    }

    public Task<IdentityResult<AdminProject>> SetProjectStatusAsync(GatewaySession session, Guid projectId, bool active, IPAddress clientIp) =>
        ActAsync(HttpMethod.Patch, $"{Projects}/{projectId:D}", new { status = active ? Active : "SUSPENDED" }, session, clientIp, ReadProject);

    // ponytail: lê a lista inteira, de 100 em 100, também para a ficha de uma pessoa, porque o Identity não tem rota por id. Com
    // centenas de contas, criá-la. A busca é feita aqui, e não no ?q=: o nome ou o e-mail iria para o log de pedidos do Identity.
    public async Task<IdentityResult<IReadOnlyList<Person>>> ListPeopleAsync(GatewaySession session, IPAddress clientIp, CancellationToken ct) =>
        Only(await ReadPagesAsync(Users + "?", session, clientIp, ReadPeople, int.MaxValue, ct));

    public async Task<IdentityResult<IReadOnlyList<DeletedPerson>>> ListDeletedPeopleAsync(GatewaySession session, IPAddress clientIp, CancellationToken ct) =>
        Only(await ReadPagesAsync(Users + "?deleted=true&", session, clientIp, json =>
        {
            var body = Read<DeletedPeopleBody>(json);
            return new Slice<DeletedPerson>([.. body.Items.Select(p => new DeletedPerson(p.Id, p.Email, p.Name, p.PlatformRole == Administrator, p.DeletedAt))], body.TotalPages);
        }, int.MaxValue, ct));

    /// <summary>Uma página do Identity, ou várias já juntas, e quantas ele tem ao todo.</summary>
    private sealed record Slice<T>(IReadOnlyList<T> Items, int Pages);

    private static IdentityResult<IReadOnlyList<T>> Only<T>(IdentityResult<Slice<T>> answer) =>
        new(answer.Status, answer.Value?.Items, answer.Code, answer.CorrelationId);

    /// <param name="path">Já com o <c>?</c> ou o <c>&amp;</c> no fim.</param>
    private async Task<IdentityResult<Slice<T>>> ReadPagesAsync<T>(
        string path, GatewaySession session, IPAddress clientIp, Func<string, Slice<T>> read, int limit, CancellationToken ct)
    {
        var all = new List<T>();
        for (var page = 1; ; page++)
        {
            var answer = await SendAsync(HttpMethod.Get, $"{path}page_size=100&page={page}", null, session.AccessToken, clientIp, 5, read, ct);
            if (answer.Value is not { } found)
            {
                return answer;
            }

            all.AddRange(found.Items);
            if (page >= found.Pages || page == limit)
            {
                return new(IdentityStatus.Ok, new(all, found.Pages));
            }
        }
    }

    public async Task<IdentityResult<AccountHistory>> GetHistoryAsync(
        GatewaySession session, Guid personId, string types, DateTimeOffset? from, IPAddress clientIp, CancellationToken ct)
    {
        var since = from == null ? "" : $"from={from.Value.UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}&";
        var answer = await ReadPagesAsync($"{Users}/{personId:D}/audit-events?event_type={types}&{since}", session, clientIp, json =>
        {
            var body = Read<HistoryBody>(json);
            // A rota traz também o que a pessoa fez em outras contas.
            return new Slice<AccountEvent>([.. body.Items.Where(e => e.UserId == personId)
                .Select(e => new AccountEvent(e.EventId, e.EventType, e.CreatedAt, e.IpAddress, ReadReason(e.Metadata)))], body.TotalPages);
        }, AccountHistory.MaxPages, ct);
        // Um evento novo entre duas páginas repete na seguinte o último da anterior.
        return new(answer.Status, answer.Value is not { } found ? null : new AccountHistory([.. found.Items.DistinctBy(e => e.Id)], found.Pages <= AccountHistory.MaxPages),
            answer.Code, answer.CorrelationId);
    }

    private static string? ReadReason(JsonElement? metadata) =>
        metadata is { ValueKind: JsonValueKind.Object } values && values.TryGetProperty("reason", out var reason) ? reason.GetString() : null;

    public Task<IdentityResult<CreatedPerson>> CreatePersonAsync(
        GatewaySession session, string email, string name, bool admin, string? ownPassword, IPAddress clientIp)
    {
        var body = WithPassword(ownPassword);
        (body["email"], body["name"], body["platform_role"]) = (email, name, admin ? Administrator : "NONE");
        return ActAsync(HttpMethod.Post, Users, body, session, clientIp, json =>
        {
            var (id, inviteSent) = Read<CreatedBody>(json);
            return new CreatedPerson(id, inviteSent);
        });
    }

    public Task<IdentityResult<string>> RenamePersonAsync(GatewaySession session, Guid personId, string name, IPAddress clientIp) =>
        ActAsync(HttpMethod.Patch, $"{Users}/{personId:D}", new { name }, session, clientIp, _ => "");

    public Task<IdentityResult<string>> ResendInviteAsync(GatewaySession session, Guid personId, string? ownPassword, IPAddress clientIp) =>
        ActAsync(HttpMethod.Post, $"{Users}/{personId:D}/invite", WithPassword(ownPassword), session, clientIp, _ => "");

    public Task<IdentityResult<TemporaryPassword>> CreateTemporaryPasswordAsync(GatewaySession session, Guid personId, string? ownPassword, IPAddress clientIp) =>
        ActAsync(HttpMethod.Post, $"{Users}/{personId:D}/temporary-password", WithPassword(ownPassword), session, clientIp, json =>
        {
            var (password, expiresAt) = Read<TemporaryPasswordBody>(json);
            return new TemporaryPassword(password, expiresAt);
        });

    public Task<IdentityResult<string>> ResetMfaAsync(GatewaySession session, Guid personId, string? ownPassword, IPAddress clientIp) =>
        ActAsync(HttpMethod.Delete, $"{Users}/{personId:D}/mfa", WithPassword(ownPassword), session, clientIp, _ => "");

    public Task<IdentityResult<string>> RequestPersonEmailChangeAsync(GatewaySession session, Guid personId, string email, string? ownPassword, IPAddress clientIp)
    {
        var body = WithPassword(ownPassword);
        body["new_email"] = email;
        return ActAsync(HttpMethod.Post, $"{Users}/{personId:D}/email-change", body, session, clientIp, _ => "");
    }

    public Task<IdentityResult<string>> UnlockPersonAsync(GatewaySession session, Guid personId, string? ownPassword, IPAddress clientIp) =>
        ActAsync(HttpMethod.Post, $"{Users}/{personId:D}/unlock", WithPassword(ownPassword), session, clientIp, _ => "");

    public Task<IdentityResult<string>> SetPersonStatusAsync(GatewaySession session, Guid personId, bool active, string? ownPassword, IPAddress clientIp)
    {
        var body = WithPassword(ownPassword);
        // O motivo é obrigatório e fica na auditoria: diz de onde veio, sem texto livre, que poderia levar dado pessoal.
        (body["status"], body["reason"]) = (active ? Active : "SUSPENDED", "Pelo painel do portal");
        return ActAsync(HttpMethod.Patch, $"{Users}/{personId:D}/status", body, session, clientIp, _ => "");
    }

    public Task<IdentityResult<IReadOnlyList<OpenSession>>> GetPersonSessionsAsync(GatewaySession session, Guid personId, IPAddress clientIp, CancellationToken ct) =>
        SendAsync(HttpMethod.Get, $"{Users}/{personId:D}/sessions", null, session.AccessToken, clientIp, 5, ReadSessions, ct);

    public Task<IdentityResult<string>> RevokePersonSessionsAsync(GatewaySession session, Guid personId, Guid? sessionId, IPAddress clientIp) =>
        ActAsync(HttpMethod.Delete, $"{Users}/{personId:D}/sessions" + (sessionId == null ? "" : $"/{sessionId:D}"), null, session, clientIp, _ => "");

    public Task<IdentityResult<string>> DeletePersonAsync(GatewaySession session, Guid personId, IPAddress clientIp) =>
        ActAsync(HttpMethod.Delete, $"{Users}/{personId:D}", null, session, clientIp, _ => "");

    public Task<IdentityResult<string>> RestorePersonAsync(GatewaySession session, Guid personId, string? ownPassword, IPAddress clientIp) =>
        ActAsync(HttpMethod.Post, $"{Users}/{personId:D}/restore", WithPassword(ownPassword), session, clientIp, _ => "");

    public Task<IdentityResult<string>> AnonymizePersonAsync(GatewaySession session, Guid personId, string? ownPassword, IPAddress clientIp) =>
        ActAsync(HttpMethod.Post, $"{Users}/{personId:D}/anonymize", WithPassword(ownPassword), session, clientIp, _ => "");

    public Task<IdentityResult<string>> SetAccessAsync(GatewaySession session, Guid projectId, Guid personId, string role, IPAddress clientIp) =>
        ActAsync(HttpMethod.Put, Access(projectId, personId), new { role }, session, clientIp, _ => "");

    public Task<IdentityResult<string>> RemoveAccessAsync(GatewaySession session, Guid projectId, Guid personId, IPAddress clientIp) =>
        ActAsync(HttpMethod.Delete, Access(projectId, personId), null, session, clientIp, _ => "");

    private const string Users = "/api/v1/users";
    private const string Administrator = "PLATFORM_ADMIN";

    private static string Access(Guid projectId, Guid personId) => $"{Projects}/{projectId:D}/access/{personId:D}";

    private static Dictionary<string, string> WithPassword(string? ownPassword) => ownPassword == null ? [] : new() { ["current_password"] = ownPassword };

    // Situação que esta versão não conhece lança, e a resposta vale como nenhuma.
    private static Slice<Person> ReadPeople(string json)
    {
        var body = Read<PeopleBody>(json);
        return new([.. body.Items.Select(p => new Person(p.Id, p.Email, p.Name, p.PlatformRole == Administrator, Enum.Parse<PersonStatus>(p.Status, ignoreCase: true),
            p.PendingPasswordChange, p.MfaEnabled, p.Projects.ToDictionary(a => a.Slug, a => a.Role)))], body.TotalPages);
    }

    private const string Projects = "/api/v1/projects";
    private const string Active = "ACTIVE";
    private const string OwnMfa = "/api/v1/auth/me/mfa";

    private static string Own(GatewaySession session, string path) => $"/api/v1/users/{session.UserId:D}/{path}";

    private Task<IdentityResult<T>> ActAsync<T>(HttpMethod method, string path, object? body, GatewaySession session, IPAddress clientIp, Func<string, T> read)
        where T : class => SendAsync(method, path, body, session.AccessToken, clientIp, 10, read, CancellationToken.None);

    private static IReadOnlyList<OpenSession> ReadSessions(string json) =>
        [.. Read<SessionsBody>(json).Items.Select(s => new OpenSession(s.SessionId, s.CreatedAt, s.LastUsedAt, s.OriginIp, s.Current))];

    private static AdminProject ReadProject(string json) => ToProject(Read<AdminProjectBody>(json));

    private static AdminProject ToProject(AdminProjectBody p) => new(p.Id, p.Slug, new(p.Name, p.Url, p.Icon, p.SortOrder), p.Status == Active);

    private static MfaEnrollment ReadEnrollment(string json)
    {
        var (secret, uri) = Read<EnrollmentBody>(json);
        return new MfaEnrollment(secret, uri);
    }

    private static IReadOnlyList<string> ReadRecoveryCodes(string json) => Read<RecoveryBody>(json).RecoveryCodes ?? throw new JsonException();

    /// <summary>A validade conta do início da chamada: a demora da rede nunca a estica.</summary>
    private static SessionTokens ReadTokens(string json, DateTimeOffset start)
    {
        var body = Read<TokenBody>(json);
        return new SessionTokens(body.AccessToken, start.AddSeconds(body.ExpiresIn), body.RefreshToken);
    }

    private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonOptions) ?? throw new JsonException();

    private static ProblemBody ReadProblem(string json)
    {
        try
        {
            return Read<ProblemBody>(json);
        }
        catch (JsonException)
        {
            return new();
        }
    }

    private async Task<IdentityResult<T>> SendAsync<T>(
        HttpMethod method, string path, object? body, string? bearer, IPAddress clientIp, int seconds, Func<string, T> read, CancellationToken ct)
        where T : class
    {
        using var request = new HttpRequestMessage(method, path);
        // Pedido novo: nada do que o cliente mandou chega ao Identity, só este IP.
        request.Headers.Add("X-Forwarded-For", clientIp.ToString());
        var correlationId = Guid.NewGuid();
        request.Headers.Add("X-Correlation-Id", correlationId.ToString("D"));
        if (bearer != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        if (body != null)
        {
            request.Content = JsonContent.Create(body);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        string reason;
        string? code = null;
        try
        {
            using var response = await http.SendAsync(request, deadline.Token);
            var json = await response.Content.ReadAsStringAsync(deadline.Token);
            if (response.IsSuccessStatusCode)
            {
                return new(IdentityStatus.Ok, read(json));
            }

            // 401 e 403 recusam com qualquer corpo. No resto quem decide é o code: um 404 de endereço errado não é recusa.
            var refused = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden;
            (code, var field) = ReadProblem(json);
            if (refused || response.StatusCode < HttpStatusCode.InternalServerError && code != null
                && (code.StartsWith("ERR-AUTH-", StringComparison.Ordinal) || code.StartsWith("ERR-VAL-", StringComparison.Ordinal)
                    || code is AlreadyInUse or NotFound or ProtectedAccount))
            {
                return new(IdentityStatus.Refused, Code: code, CorrelationId: correlationId, Field: field);
            }

            reason = $"respondeu {(int)response.StatusCode}";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Qualquer falha: uma resposta que não dá para ler (corpo grande demais, charset ou JSON inválido) vale como nenhuma.
            // Só o tipo: a mensagem do JsonException pode citar o conteúdo.
            reason = ex.GetType().Name;
        }

        logger.LogWarning("Identity indisponível em {Path}: {Reason}. Correlação: {CorrelationId}.", path, reason, correlationId);
        return new(IdentityStatus.Unavailable, Code: code, CorrelationId: correlationId);
    }
}

public static class IdentitySession
{
    /// <summary>
    /// Encerra uma sessão no Identity, renovando antes o token de acesso vencido, que ele recusaria. Nunca lança por causa do
    /// Identity: se ele não confirmar, registra um aviso, e a sessão de lá vence sozinha em 7 dias.
    /// </summary>
    public static async Task EndSessionAsync(
        this IIdentityClient identity, SessionTokens tokens, Guid? userId, IPAddress clientIp, TimeProvider time, ILogger logger)
    {
        // Sem o cancelamento do pedido: fechar a aba não deixa a sessão aberta.
        var status = IdentityStatus.Ok;
        if (tokens.AccessExpiresAt - time.GetUtcNow() < TimeSpan.FromMinutes(1))
        {
            var renewed = await identity.RefreshAsync(tokens.RefreshToken, clientIp, CancellationToken.None);
            (status, tokens) = (renewed.Status, renewed.Value ?? tokens);
        }

        if (status == IdentityStatus.Ok)
        {
            status = await identity.LogoutAsync(tokens.AccessToken, clientIp, CancellationToken.None);
        }

        // Recusado quer dizer que a sessão já não valia.
        if (status == IdentityStatus.Unavailable)
        {
            logger.LogWarning("O Identity não confirmou o fim da sessão da conta {UserId}.", userId?.ToString() ?? "que acabou de entrar");
        }
    }
}
