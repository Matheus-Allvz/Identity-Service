using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;

namespace IdentityService.Modules.M01Login.PasswordReset.Mail;

/// <summary>Assunto e corpos (HTML e texto simples) de um e-mail pronto para o envio.</summary>
public sealed record PasswordResetEmailContent(string Subject, string Html, string Text);

/// <summary>
/// NEW-13 (ADR-18 §2.10, T-009): monta os e-mails a partir dos arquivos de recurso do M-01
/// (<c>Mail/Templates/*</c>, embutidos no assembly). Recebe só o código, a validade e a data e hora: nunca o nome do
/// usuário, a senha nem o e-mail (D-8), e os modelos não têm link. Redação aprovada pela pessoa em 2026-12-08 (D-4).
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
            Read(assembly, "PasswordChanged.txt"));
    }

    private static string Read(Assembly assembly, string file)
    {
        using var stream = assembly.GetManifestResourceStream(ResourcePrefix + file)
            ?? throw new InvalidOperationException($"Modelo de e-mail ausente: {file}.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    [GeneratedRegex("^[0-9A-Z]{4}-[0-9A-Z]{4}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    private sealed record Templates(
        string CodeSubject, string CodeHtml, string CodeText, string ChangedSubject, string ChangedHtml, string ChangedText);
}
