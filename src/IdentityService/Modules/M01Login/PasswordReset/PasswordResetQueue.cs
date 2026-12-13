using System.Threading.Channels;

namespace IdentityService.Modules.M01Login.PasswordReset;

/// <summary>
/// Um item da fila, para o trabalhador. O e-mail já vem normalizado. <see cref="MailMessageKind.ResetCode"/> é o pedido
/// do EP-24 (o trabalhador busca a conta e gera o código). Os outros tipos (T-026, C6) já trazem o código formatado
/// (<c>XXXX-XXXX</c>) e a validade, ou a data da troca no aviso: o trabalhador só monta o modelo e envia.
/// </summary>
public sealed record PasswordResetWorkItem(
    string Email,
    string? Ip,
    Guid CorrelationId,
    MailMessageKind Kind = MailMessageKind.ResetCode,
    string? Code = null,
    TimeSpan Validity = default,
    DateTimeOffset OccurredAt = default)
{
    /// <summary>Nunca o e-mail completo nem o código (o <c>ToString</c> gerado do record mostraria os dois).</summary>
    public override string ToString() => $"PasswordResetWorkItem {{ Kind = {Kind}, CorrelationId = {CorrelationId} }}";

    /// <summary>A etiqueta da métrica <c>emails{kind}</c> de cada tipo.</summary>
    public static PasswordResetEmailKind MetricKind(MailMessageKind kind) => kind switch
    {
        MailMessageKind.InviteCode => PasswordResetEmailKind.InviteCode,
        MailMessageKind.EmailChangeCode => PasswordResetEmailKind.EmailChangeCode,
        MailMessageKind.EmailChangedNotice => PasswordResetEmailKind.EmailChangedNotice,
        _ => PasswordResetEmailKind.Code
    };
}

/// <summary>
/// NEW-13 (ADR-18 §2.2): fila em memória, limitada a 100 itens, entre o EP-24 e o <see cref="PasswordResetWorker"/>.
/// Cheia: o item é descartado (o usuário pede de novo). Num reinício os itens se perdem, como o ADR aceita.
/// </summary>
public sealed class PasswordResetQueue
{
    public const int Capacity = 100;

    private readonly Channel<PasswordResetWorkItem> _channel = Channel.CreateBounded<PasswordResetWorkItem>(
        new BoundedChannelOptions(Capacity)
        {
            FullMode = BoundedChannelFullMode.Wait, // com TryWrite, "cheia" devolve falso em vez de esperar
            SingleReader = true,
            SingleWriter = false
        });

    /// <summary>Falso se a fila está cheia (o item é descartado).</summary>
    public bool TryEnqueue(PasswordResetWorkItem item) => _channel.Writer.TryWrite(item);

    public ChannelReader<PasswordResetWorkItem> Reader => _channel.Reader;
}

/// <summary>E-mail mascarado para log (<c>j***@d***.dev</c>): nunca o endereço completo.</summary>
public static class PasswordResetMask
{
    public static string Email(string email)
    {
        var at = email.LastIndexOf('@');
        if (at <= 0 || at == email.Length - 1)
        {
            return "***";
        }

        var domain = email[(at + 1)..];
        var dot = domain.LastIndexOf('.');
        var tld = dot > 0 ? domain[dot..] : string.Empty;
        return $"{email[0]}***@{domain[0]}***{tld}";
    }
}
