namespace AuthGateway;

/// <summary>Uma linha por motivo e por minuto: quem manda milhares de pedidos recusados não enche o log.</summary>
public sealed class RefusalLog(TimeProvider time)
{
    private readonly Dictionary<string, DateTimeOffset> _logged = [];

    /// <param name="reason">Texto do código ou do cadastro, nunca do pedido: cada valor novo ocupa memória.</param>
    public bool ShouldLog(string reason)
    {
        var now = time.GetUtcNow();
        lock (_logged)
        {
            // Hora no futuro não vale: se o relógio do servidor voltar, o motivo não some do log.
            if (_logged.TryGetValue(reason, out var last) && now - last is var age && age >= TimeSpan.Zero && age < TimeSpan.FromMinutes(1))
            {
                return false;
            }

            _logged[reason] = now;
            return true;
        }
    }
}
