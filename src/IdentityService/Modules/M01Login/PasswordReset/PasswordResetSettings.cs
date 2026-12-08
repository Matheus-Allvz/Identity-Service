using System.Globalization;

namespace IdentityService.Modules.M01Login.PasswordReset;

/// <summary>
/// NEW-13 (ADR-18 §2.8): configuração da recuperação de senha por e-mail. Tudo por variável de ambiente; nenhum valor
/// fixo no código (nem a chave do Resend nem o remetente). Valor inválido lança <see cref="InvalidOperationException"/>
/// citando só o nome da variável, nunca o valor. <see cref="ToString"/> nunca mostra a chave nem o remetente.
/// </summary>
public sealed class PasswordResetSettings
{
    public const string EnabledVariable = "PASSWORD_RESET_ENABLED";
    public const string ApiKeyVariable = "RESEND_API_KEY";
    public const string EmailFromVariable = "PASSWORD_RESET_EMAIL_FROM";
    public const string CodeTtlVariable = "PASSWORD_RESET_CODE_TTL_MINUTES";
    public const string MaxAttemptsVariable = "PASSWORD_RESET_MAX_ATTEMPTS";
    public const string LimitPerEmailVariable = "PASSWORD_RESET_LIMIT_PER_EMAIL";
    public const string LimitPerIpVariable = "PASSWORD_RESET_LIMIT_PER_IP";
    public const string LimitConfirmPerIpVariable = "PASSWORD_RESET_LIMIT_CONFIRM_PER_IP";
    public const string LimitGlobalVariable = "PASSWORD_RESET_LIMIT_GLOBAL";

    /// <summary>Padrão e faixa de cada número (ADR-18 §2.3 e §2.4). As faixas dos limites são salvaguardas técnicas.</summary>
    public static readonly IReadOnlyDictionary<string, (int Default, int Min, int Max)> Numbers =
        new Dictionary<string, (int, int, int)>
        {
            [CodeTtlVariable] = (30, 5, 120),
            [MaxAttemptsVariable] = (5, 1, 10),
            [LimitPerEmailVariable] = (3, 1, 20),
            [LimitPerIpVariable] = (10, 1, 1000),
            [LimitConfirmPerIpVariable] = (20, 1, 1000),
            [LimitGlobalVariable] = (200, 1, 100000)
        };

    private PasswordResetSettings(
        bool enabled, string? apiKey, string? emailFrom, TimeSpan codeTtl, int maxAttempts,
        int limitPerEmail, int limitPerIp, int limitConfirmPerIp, int limitGlobal)
    {
        Enabled = enabled;
        ApiKey = apiKey;
        EmailFrom = emailFrom;
        CodeTtl = codeTtl;
        MaxAttempts = maxAttempts;
        LimitPerEmail = limitPerEmail;
        LimitPerIp = limitPerIp;
        LimitConfirmPerIp = limitConfirmPerIp;
        LimitGlobal = limitGlobal;
    }

    public bool Enabled { get; }

    /// <summary>Segredo: nunca em log, erro, métrica nem resposta.</summary>
    public string? ApiKey { get; }

    public string? EmailFrom { get; }
    public TimeSpan CodeTtl { get; }
    public int MaxAttempts { get; }
    public int LimitPerEmail { get; }
    public int LimitPerIp { get; }
    public int LimitConfirmPerIp { get; }
    public int LimitGlobal { get; }

    /// <summary>Chave e remetente presentes. Ligada sem eles: o EP-24 responde 202 e não envia (ADR-18 §2.8).</summary>
    public bool MailConfigured => !string.IsNullOrWhiteSpace(ApiKey) && !string.IsNullOrWhiteSpace(EmailFrom);

    /// <summary>Nomes das variáveis de e-mail que faltam (para o aviso da subida), nunca os valores.</summary>
    public IReadOnlyList<string> MissingMailVariables =>
        new[] { (ApiKeyVariable, ApiKey), (EmailFromVariable, EmailFrom) }
            .Where(v => string.IsNullOrWhiteSpace(v.Item2))
            .Select(v => v.Item1)
            .ToList();

    public static PasswordResetSettings Resolve(IConfiguration configuration)
    {
        var enabled = ReadFlag(configuration, EnabledVariable);
        return new PasswordResetSettings(
            enabled,
            ReadText(configuration, ApiKeyVariable),
            ReadText(configuration, EmailFromVariable),
            TimeSpan.FromMinutes(ReadNumber(configuration, CodeTtlVariable)),
            ReadNumber(configuration, MaxAttemptsVariable),
            ReadNumber(configuration, LimitPerEmailVariable),
            ReadNumber(configuration, LimitPerIpVariable),
            ReadNumber(configuration, LimitConfirmPerIpVariable),
            ReadNumber(configuration, LimitGlobalVariable));
    }

    /// <summary>Sem a chave nem o remetente: só o que não é sensível.</summary>
    public override string ToString() =>
        $"PasswordResetSettings {{ Enabled = {Enabled}, MailConfigured = {MailConfigured}, CodeTtl = {CodeTtl}, " +
        $"MaxAttempts = {MaxAttempts}, LimitPerEmail = {LimitPerEmail}, LimitPerIp = {LimitPerIp}, " +
        $"LimitConfirmPerIp = {LimitConfirmPerIp}, LimitGlobal = {LimitGlobal} }}";

    private static bool ReadFlag(IConfiguration configuration, string variable)
    {
        var raw = configuration[variable];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "true" or "1" => true,
            "false" or "0" => false,
            _ => throw new InvalidOperationException($"{variable} inválida: use true, false, 1 ou 0.")
        };
    }

    private static string? ReadText(IConfiguration configuration, string variable)
    {
        var raw = configuration[variable];
        return string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();
    }

    private static int ReadNumber(IConfiguration configuration, string variable)
    {
        var (defaultValue, min, max) = Numbers[variable];
        var raw = configuration[variable];
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        if (!int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) || value < min || value > max)
        {
            throw new InvalidOperationException($"{variable} inválida: informe um inteiro de {min} a {max}.");
        }

        return value;
    }
}
