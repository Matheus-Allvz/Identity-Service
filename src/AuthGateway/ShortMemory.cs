namespace AuthGateway;

/// <summary>Um item do <see cref="ShortMemory{TKey,T}"/>.</summary>
public abstract class ShortLived
{
    internal DateTimeOffset ExpiresAt { get; set; }

    /// <summary>Os envios em andamento: enquanto houver um, o item só sai a pedido, nunca por prazo ou falta de espaço.</summary>
    internal int InUse { get; set; }

    /// <summary>O item saiu, por prazo, falta de espaço ou pedido.</summary>
    internal virtual void Discard()
    {
    }
}

/// <summary>
/// O que o gateway guarda só na memória e por pouco tempo (ADR-27 §2.7): segredos, códigos e o que ainda depende deles.
/// Reiniciar o gateway perde tudo.
/// </summary>
// ponytail: em memória, porque há uma instância só; com mais de uma, precisaria de afinidade ou de guardar cifrado.
public abstract class ShortMemory<TKey, T> : IDisposable where TKey : notnull where T : ShortLived
{
    public const int Capacity = 1000;
    public static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(5);

    /// <summary>Por quanto tempo o envio repetido recebe a mesma resposta.</summary>
    public static readonly TimeSpan RepeatWindow = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Os do cookie próprio que liga o que está aqui a um navegador. Ele dura também o tempo do envio repetido: o código aceito no fim
    /// do prazo ainda repete a resposta. Quem manda no prazo é a memória; sozinho, o cookie não vale nada.
    /// </summary>
    protected static readonly CookieOptions Options = new()
    {
        Path = "/", Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax, MaxAge = MaxAge + RepeatWindow
    };

    private readonly ITimer _timer;

    protected ShortMemory(TimeProvider time)
    {
        Time = time;
        // Segredo e códigos não ficam na memória à espera do próximo acesso.
        _timer = time.CreateTimer(_ => Sweep(), null, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30));
    }

    protected TimeProvider Time { get; }

    /// <summary>Os itens; quem mexe neles trava este objeto.</summary>
    protected Dictionary<TKey, T> Items { get; } = [];

    public void Dispose() => _timer.Dispose();

    protected void Put(TKey key, T item)
    {
        Sweep();
        lock (Items)
        {
            // Só entra aqui quem acertou uma senha. Cheio, sai o que vence antes: recusar barraria todo mundo.
            if (Items.Count >= Capacity && !Items.ContainsKey(key))
            {
                foreach (var oldest in Items.Where(i => i.Value.InUse == 0).OrderBy(i => i.Value.ExpiresAt).Take(1).ToList())
                {
                    Remove(oldest.Key);
                }
            }

            Items[key] = item;
        }
    }

    protected T? Get(TKey key)
    {
        Sweep();
        lock (Items)
        {
            return Items.GetValueOrDefault(key);
        }
    }

    /// <summary>Falso: já não estava aqui.</summary>
    protected bool Remove(TKey key)
    {
        lock (Items)
        {
            if (!Items.Remove(key, out var item))
            {
                return false;
            }

            item.Discard();
            return true;
        }
    }

    private void Sweep()
    {
        lock (Items)
        {
            foreach (var (key, item) in Items)
            {
                if (item.ExpiresAt <= Time.GetUtcNow() && item.InUse == 0)
                {
                    Remove(key); // o Dictionary permite tirar itens durante a leitura
                }
            }
        }
    }
}
