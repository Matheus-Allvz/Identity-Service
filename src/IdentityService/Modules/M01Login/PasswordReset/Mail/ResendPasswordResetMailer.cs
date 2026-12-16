using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace IdentityService.Modules.M01Login.PasswordReset.Mail;

/// <summary>
/// NEW-13 (ADR-18 §2.7, T-008): envio pelo Resend (<c>POST /emails</c>), uma chamada por e-mail, sem retentativa,
/// com <c>Idempotency-Key</c> novo a cada envio e o tempo máximo do <see cref="HttpClient"/> nomeado (5 s). Nunca lança:
/// qualquer falha (status de erro, tempo, rede, modelo) vira <c>false</c> e um log com o e-mail mascarado e o status.
/// O <c>correlation_id</c> do log vem do escopo aberto por quem chama (requisição ou trabalhador). A chave e o código
/// nunca vão para o log. Sem a chave ou o remetente, não chama o provedor.
/// </summary>
public sealed class ResendPasswordResetMailer : IPasswordResetMailer
{
    public const string HttpClientName = "resend";
    public static readonly Uri BaseAddress = new("https://api.resend.com/");
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly PasswordResetSettings _settings;
    private readonly ILogger<ResendPasswordResetMailer> _logger;

    public ResendPasswordResetMailer(
        IHttpClientFactory httpClientFactory, PasswordResetSettings settings, ILogger<ResendPasswordResetMailer> logger)
    {
        _httpClientFactory = httpClientFactory;
        _settings = settings;
        _logger = logger;
    }

    public Task<bool> SendCodeAsync(string email, string code, CancellationToken cancellationToken = default) =>
        SendAsync(PasswordResetEmailKind.Code, email, () => PasswordResetEmailTemplates.Code(code, _settings.CodeTtl), cancellationToken);

    public Task<bool> SendPasswordChangedAsync(string email, DateTimeOffset changedAt, CancellationToken cancellationToken = default) =>
        SendAsync(PasswordResetEmailKind.Changed, email, () => PasswordResetEmailTemplates.PasswordChanged(changedAt), cancellationToken);

    /// <summary>T-026 (C6): e-mail já montado pelo trabalhador, com o mesmo envio, remetente e interruptor.</summary>
    public Task<bool> SendMessageAsync(
        MailMessageKind kind, string email, PasswordResetEmailContent content, CancellationToken cancellationToken = default) =>
        SendAsync(PasswordResetWorkItem.MetricKind(kind), email, () => content, cancellationToken);

    private async Task<bool> SendAsync(
        PasswordResetEmailKind kind, string email, Func<PasswordResetEmailContent> compose, CancellationToken cancellationToken)
    {
        var masked = EmailMask.Mask(email);
        if (!_settings.MailConfigured)
        {
            // Só os nomes das variáveis que faltam, nunca os valores.
            _logger.LogWarning(
                "Recuperação de senha: e-mail {Kind} para {Email} não enviado; configuração ausente ({Missing}).",
                KindLabel(kind), masked, string.Join(", ", _settings.MissingMailVariables));
            return false;
        }

        try
        {
            var content = compose();
            using var request = new HttpRequestMessage(HttpMethod.Post, "emails");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.ApiKey);
            request.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString("D"));
            request.Content = JsonContent.Create(new ResendEmailRequest(
                _settings.EmailFrom!, [email], content.Subject, content.Html, content.Text));

            using var response = await _httpClientFactory.CreateClient(HttpClientName)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                _logger.LogInformation(
                    "Recuperação de senha: e-mail {Kind} para {Email} aceito pelo provedor (status {Status}).",
                    KindLabel(kind), masked, status);
                return true;
            }

            _logger.LogWarning(
                "Recuperação de senha: falha no envio do e-mail {Kind} para {Email} (status {Status}).",
                KindLabel(kind), masked, status);
            return false;
        }
        catch (Exception ex)
        {
            // Sem a exceção no log: a mensagem não é do nosso controle. Só a causa codificada.
            var cause = ex switch
            {
                TaskCanceledException when !cancellationToken.IsCancellationRequested => "tempo",
                OperationCanceledException => "cancelado",
                HttpRequestException => "rede",
                _ => "erro"
            };
            _logger.LogWarning(
                "Recuperação de senha: falha no envio do e-mail {Kind} para {Email} (status {Status}).",
                KindLabel(kind), masked, cause);
            return false;
        }
    }

    private static string KindLabel(PasswordResetEmailKind kind) => kind switch
    {
        PasswordResetEmailKind.Code => "code",
        PasswordResetEmailKind.Changed => "changed",
        PasswordResetEmailKind.InviteCode => "invite_code",
        PasswordResetEmailKind.EmailChangeCode => "email_change_code",
        _ => "email_changed_notice"
    };

    /// <summary>Corpo do <c>POST /emails</c> do Resend (o <c>JsonContent</c> serializa em camelCase).</summary>
    private sealed record ResendEmailRequest(string From, string[] To, string Subject, string Html, string Text);
}
