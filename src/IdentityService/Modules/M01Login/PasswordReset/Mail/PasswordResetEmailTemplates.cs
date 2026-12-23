using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using IdentityService.Modules.M00Transversal;

namespace IdentityService.Modules.M01Login.PasswordReset.Mail;

/// <summary>Assunto e corpos (HTML e texto simples) de um e-mail pronto para o envio.</summary>
public sealed record PasswordResetEmailContent(string Subject, string Html, string Text);

/// <summary>
/// NEW-13 (ADR-18 §2.10, T-009): monta os e-mails a partir dos arquivos de recurso do M-01
/// (<c>Mail/Templates/*</c>, embutidos no assembly). Recebe só o código, a validade e a data e hora: nunca o nome do
/// usuário, a senha nem o e-mail (D-8). Redação aprovada pela pessoa em 2026-12-08 (D-4). Só o convite tem link: o
/// endereço da tela de convite, sem código nem outro dado (exceção à D-8 aprovada pela pessoa em 2026-12-23, ADR-27 §2.4).
/// </summary>
public static partial class PasswordResetEmailTemplates
{
    internal const string ResourcePrefix = "PasswordReset.Mail.";

    /// <summary>Brasil sem horário de verão desde 2019: o horário de Brasília é UTC-3 fixo.</summary>
    private static readonly TimeSpan BrasiliaOffset = TimeSpan.FromHours(-3);

    private static readonly Lazy<Templates> Loaded = new(LoadTemplates);

    /// <summary>E-mail com o código <c>XXXX-XXXX</c> e a validade em minutos.</summary>
    public static PasswordResetEmailContent Code(string code, TimeSpan validity)
    {
        if (code is null || !CodePattern().IsMatch(code))
        {
            // Sem o valor na mensagem: o código em claro nunca vai para log nem erro.
            throw new ArgumentException("Código fora do formato XXXX-XXXX.", nameof(code));
        }

        if (validity <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(validity));
        }

        var minutes = ((int)Math.Round(validity.TotalMinutes)).ToString(CultureInfo.InvariantCulture);
        var t = Loaded.Value;
        return new PasswordResetEmailContent(
            t.CodeSubject,
            Fill(t.CodeHtml, html: true, ("CODIGO", code), ("VALIDADE_MINUTOS", minutes)),
            Fill(t.CodeText, html: false, ("CODIGO", code), ("VALIDADE_MINUTOS", minutes)));
    }

    /// <summary>Aviso "sua senha foi alterada" (Q-2) com a data e hora de Brasília.</summary>
    public static PasswordResetEmailContent PasswordChanged(DateTimeOffset changedAt)
    {
        var when = FormatChangedAt(changedAt);
        var t = Loaded.Value;
        return new PasswordResetEmailContent(
            t.ChangedSubject,
            Fill(t.ChangedHtml, html: true, ("DATA_HORA", when)),
            Fill(t.ChangedText, html: false, ("DATA_HORA", when)));
    }

    /// <summary>T-026 (C6): convite com o código, a validade e o endereço da tela de convite (<c>INVITE_CODE</c>).</summary>
    public static PasswordResetEmailContent InviteCode(string code, TimeSpan validity, string inviteUrl) =>
        CodeMessage(Loaded.Value.Invite, code, validity, ("ENDERECO", inviteUrl));

    /// <summary>T-026 (C6): código de confirmação do novo e-mail, enviado ao endereço novo (<c>EMAIL_CHANGE_CODE</c>).</summary>
    public static PasswordResetEmailContent EmailChangeCode(string code, TimeSpan validity) =>
        CodeMessage(Loaded.Value.EmailChange, code, validity);

    /// <summary>T-026 (C6): aviso ao endereço antigo de que o e-mail foi trocado (<c>EMAIL_CHANGED_NOTICE</c>).</summary>
    public static PasswordResetEmailContent EmailChangedNotice(DateTimeOffset changedAt)
    {
        var when = FormatChangedAt(changedAt);
        var t = Loaded.Value.EmailChangedNotice;
        return new PasswordResetEmailContent(
            t.Subject, Fill(t.Html, html: true, ("DATA_HORA", when)), Fill(t.Text, html: false, ("DATA_HORA", when)));
    }

    /// <summary>T-026 (C6): o modelo de cada tipo de mensagem (o trabalhador escolhe por aqui).</summary>
    public static PasswordResetEmailContent Compose(
        MailMessageKind kind, string? code, TimeSpan validity, DateTimeOffset occurredAt, string? inviteUrl) =>
        kind switch
        {
            MailMessageKind.ResetCode => Code(code!, validity),
            MailMessageKind.InviteCode => InviteCode(code!, validity, inviteUrl!),
            MailMessageKind.EmailChangeCode => EmailChangeCode(code!, validity),
            MailMessageKind.EmailChangedNotice => EmailChangedNotice(occurredAt),
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };

    /// <summary>Validade por extenso: horas inteiras viram <c>72 horas</c>; o resto, <c>30 minutos</c>.</summary>
    public static string FormatValidity(TimeSpan validity)
    {
        var minutes = (int)Math.Round(validity.TotalMinutes);
        if (minutes >= 60 && minutes % 60 == 0)
        {
            var hours = minutes / 60;
            return hours == 1 ? "1 hora" : hours.ToString(CultureInfo.InvariantCulture) + " horas";
        }

        return minutes == 1 ? "1 minuto" : minutes.ToString(CultureInfo.InvariantCulture) + " minutos";
    }

    private static PasswordResetEmailContent CodeMessage(
        Template t, string code, TimeSpan validity, params (string Name, string Value)[] extra)
    {
        if (code is null || !CodePattern().IsMatch(code))
        {
            throw new ArgumentException("Código fora do formato XXXX-XXXX.", nameof(code));
        }

        if (validity <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(validity));
        }

        (string, string)[] values = [("CODIGO", code), ("VALIDADE", FormatValidity(validity)), .. extra];
        return new PasswordResetEmailContent(t.Subject, Fill(t.Html, html: true, values), Fill(t.Text, html: false, values));
    }

    /// <summary>Ex.: <c>08/12/2026 às 14:30 (horário de Brasília)</c>.</summary>
    public static string FormatChangedAt(DateTimeOffset changedAt) =>
        changedAt.ToOffset(BrasiliaOffset).ToString("dd/MM/yyyy 'às' HH:mm", CultureInfo.InvariantCulture) + " (horário de Brasília)";

    private static string Fill(string template, bool html, params (string Name, string Value)[] values)
    {
        var result = template;
        foreach (var (name, value) in values)
        {
            result = result.Replace("{{" + name + "}}", html ? EscapeHtml(value) : value, StringComparison.Ordinal);
        }

        return result;
    }

    /// <summary>Escapa só os caracteres especiais do HTML, mantendo os acentos legíveis (a página é UTF-8).</summary>
    private static string EscapeHtml(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal)
            .Replace("'", "&#39;", StringComparison.Ordinal);

    private static Templates LoadTemplates()
    {
        var assembly = typeof(PasswordResetEmailTemplates).Assembly;
        return new Templates(
            Read(assembly, "PasswordResetCode.subject.txt").Trim(),
            Read(assembly, "PasswordResetCode.html"),
            Read(assembly, "PasswordResetCode.txt"),
            Read(assembly, "PasswordChanged.subject.txt").Trim(),
            Read(assembly, "PasswordChanged.html"),
            Read(assembly, "PasswordChanged.txt"),
            ReadTemplate(assembly, "InviteCode"),
            ReadTemplate(assembly, "EmailChangeCode"),
            ReadTemplate(assembly, "EmailChangedNotice"));
    }

    private static Template ReadTemplate(Assembly assembly, string name) =>
        new(Read(assembly, name + ".subject.txt").Trim(), Read(assembly, name + ".html"), Read(assembly, name + ".txt"));

    private static string Read(Assembly assembly, string file)
    {
        using var stream = assembly.GetManifestResourceStream(ResourcePrefix + file)
            ?? throw new InvalidOperationException($"Modelo de e-mail ausente: {file}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal).Replace("{{PORTAL}}", PortalName.Value, StringComparison.Ordinal);
    }

    [GeneratedRegex("^[0-9A-Z]{4}-[0-9A-Z]{4}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    private sealed record Templates(
        string CodeSubject, string CodeHtml, string CodeText, string ChangedSubject, string ChangedHtml, string ChangedText,
        Template Invite, Template EmailChange, Template EmailChangedNotice);

    private sealed record Template(string Subject, string Html, string Text);
}
