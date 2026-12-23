using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace AuthGateway;

public enum IdentityStatus
{
    Ok,

    /// <summary>O Identity respondeu que não (<c>401</c>, <c>403</c> ou pedido inválido): credencial, conta ou sessão que não vale.</summary>
    Refused,

    /// <summary>Não houve resposta que sirva: erro de rede, prazo estourado, 5xx ou resposta fora do contrato.</summary>
    Unavailable
}

/// <param name="Value">Preenchido se e só se <c>Ok</c>.</param>
/// <param name="Code">O <c>code</c> do erro, quando o Identity mandou um.</param>
public sealed record IdentityResult<T>(IdentityStatus Status, T? Value = null, string? Code = null) where T : class;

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

public sealed record Account(Guid UserId, string Email, string Name, bool IsAdmin, IReadOnlyList<ProjectView> Projects);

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
}

public sealed class IdentityClient(HttpClient http, TimeProvider time, ILogger<IdentityClient> logger) : IIdentityClient
{
    public const string InvalidFormat = "ERR-VAL-003";
    public const string LimitReached = "ERR-REQ-005";
    public const string PasswordChangeRequired = "ERR-AUTH-011";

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
    private sealed record UserBody(Guid Id, string Email, string Name, string PlatformRole);
    private sealed record ProjectsBody(UserBody User, List<ProjectBody> Projects);
    private sealed record ProjectBody(string Slug, string Name, string Icon, string Role, string? Url = null);
    private sealed record ProblemBody(string? Code = null);

    public Task<IdentityResult<LoginAnswer>> LoginAsync(string email, string password, IPAddress clientIp, CancellationToken ct)
    {
        var start = time.GetUtcNow();
        return SendAsync(HttpMethod.Post, "/api/v1/auth/login", new { email, password }, null, clientIp, 10,
            json => Read<MfaBody>(json) is { MfaRequired: true } mfa
                ? new LoginAnswer(null, new MfaChallenge(mfa.MfaToken ?? throw new JsonException(), mfa.Enroll))
                : new LoginAnswer(ReadTokens(json, start), null), ct);
    }

    public Task<IdentityResult<MfaEnrollment>> EnrollAsync(MfaChallenge challenge, IPAddress clientIp, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, "/api/v1/auth/mfa/enroll", new { mfa_token = challenge.Token }, null, clientIp, 5, json =>
        {
            var (secret, uri) = Read<EnrollmentBody>(json);
            return new MfaEnrollment(secret, uri);
        }, ct);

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
                if (Uri.TryCreate(project.Url, UriKind.Absolute, out var url) && url.Scheme == Uri.UriSchemeHttps)
                {
                    valid.Add(new(project.Slug, project.Name, url, project.Icon, project.Role));
                }
                else
                {
                    logger.LogWarning("Projeto {Slug} fora da lista: o endereço cadastrado não é https absoluto.", project.Slug);
                }
            }

            return new Account(user.Id, user.Email, user.Name, user.PlatformRole == "PLATFORM_ADMIN", valid);
        }, ct);

    public Task<IdentityResult<SessionTokens>> RefreshAsync(string refreshToken, IPAddress clientIp, CancellationToken ct)
    {
        var start = time.GetUtcNow();
        return SendAsync(HttpMethod.Post, "/api/v1/auth/refresh", new { refresh_token = refreshToken }, null, clientIp, 5,
            json => ReadTokens(json, start), ct);
    }

    public async Task<IdentityStatus> LogoutAsync(string accessToken, IPAddress clientIp, CancellationToken ct) =>
        (await SendAsync(HttpMethod.Post, "/api/v1/auth/logout", null, accessToken, clientIp, 5, _ => "", ct)).Status;

    /// <summary>A validade conta do início da chamada: a demora da rede nunca a estica.</summary>
    private static SessionTokens ReadTokens(string json, DateTimeOffset start)
    {
        var body = Read<TokenBody>(json);
        return new SessionTokens(body.AccessToken, start.AddSeconds(body.ExpiresIn), body.RefreshToken);
    }

    private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, JsonOptions) ?? throw new JsonException();

    private static string? ReadCode(string json)
    {
        try
        {
            return Read<ProblemBody>(json).Code;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<IdentityResult<T>> SendAsync<T>(
        HttpMethod method, string path, object? body, string? bearer, IPAddress clientIp, int seconds, Func<string, T> read, CancellationToken ct)
        where T : class
    {
        using var request = new HttpRequestMessage(method, path);
        // Pedido novo: nada do que o cliente mandou chega ao Identity, só este IP.
        request.Headers.Add("X-Forwarded-For", clientIp.ToString());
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
            code = ReadCode(json);
            if (refused || response.StatusCode < HttpStatusCode.InternalServerError && code != null
                && (code.StartsWith("ERR-AUTH-", StringComparison.Ordinal) || code.StartsWith("ERR-VAL-", StringComparison.Ordinal)))
            {
                return new(IdentityStatus.Refused, Code: code);
            }

            reason = $"respondeu {(int)response.StatusCode}";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // Qualquer falha: uma resposta que não dá para ler (corpo grande demais, charset ou JSON inválido) vale como nenhuma.
            // Só o tipo: a mensagem do JsonException pode citar o conteúdo.
            reason = ex.GetType().Name;
        }

        logger.LogWarning("Identity indisponível em {Path}: {Reason}.", path, reason);
        return new(IdentityStatus.Unavailable, Code: code);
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
