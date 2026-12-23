using IdentityService.Tests.Fixtures;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace AuthGateway.Tests;

/// <summary>O que as telas não alcançam: a quantidade guardada e a limpeza sem ninguém acessando.</summary>
public class PendingLoginsTests
{
    private readonly RelogioComTimer _relogio = new();

    private HttpContext Comecar(PendingLogins pendentes, string token)
    {
        var resposta = new DefaultHttpContext();
        pendentes.Start(resposta.Response, new MfaChallenge(token, Enroll: true), _relogio.GetUtcNow());
        var pedido = new DefaultHttpContext();
        pedido.Request.Headers.Cookie = resposta.Response.Headers.SetCookie.ToString().Split(';')[0];
        return pedido;
    }

    [Fact]
    public void Quantidade_guardada_tem_limite_e_sai_o_que_vence_antes()
    {
        using var pendentes = new PendingLogins(_relogio);
        var primeiro = Comecar(pendentes, "primeiro");
        _relogio.Advance(TimeSpan.FromSeconds(1));
        var segundo = Comecar(pendentes, "segundo");
        for (var i = 2; i < PendingLogins.Capacity; i++)
            Comecar(pendentes, "outro");
        Assert.NotNull(pendentes.Find(primeiro.Request));

        var ultimo = Comecar(pendentes, "ultimo");
        Assert.Null(pendentes.Find(primeiro.Request));
        Assert.Equal("segundo", pendentes.Find(segundo.Request)!.Challenge.Token);
        Assert.Equal("ultimo", pendentes.Find(ultimo.Request)!.Challenge.Token);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public void Sessao_que_ninguem_recebeu_e_encerrada_mesmo_sem_novos_acessos(bool entregue, int encerradas)
    {
        using var pendentes = new PendingLogins(_relogio);
        var login = pendentes.Find(Comecar(pendentes, "a").Request)!;
        var chamadas = 0;
        Assert.True(pendentes.Keep(login, new FirstAnswer("123456", null, []), () => { chamadas++; return Task.CompletedTask; }));
        if (entregue)
            Assert.True(login.Deliver());

        _relogio.Advance(PendingLogins.RepeatWindow - TimeSpan.FromSeconds(1));
        _relogio.Disparar();
        Assert.Equal(0, chamadas);
        _relogio.Advance(TimeSpan.FromSeconds(1));
        _relogio.Disparar();
        _relogio.Disparar();
        Assert.Equal(encerradas, chamadas);
        Assert.Equal(entregue, login.Deliver());
        Assert.False(pendentes.Keep(login, new FirstAnswer("123456", null, []), () => Task.CompletedTask));
    }

    [Fact]
    public void Mudanca_com_envio_em_andamento_nao_sai_por_prazo_nem_por_falta_de_espaco()
    {
        using var mudancas = new AccountChanges(_relogio);
        var emAndamento = mudancas.EnterOrStart("primeiro", AccountSubject.Device);
        var parada = mudancas.EnterOrStart("segundo", AccountSubject.Device);
        mudancas.Leave(parada);
        _relogio.Advance(TimeSpan.FromSeconds(1));
        for (var i = 1; i < AccountChanges.Capacity; i++)
            mudancas.Leave(mudancas.EnterOrStart("outro" + i, AccountSubject.Device));
        Assert.Same(emAndamento, mudancas.Find("primeiro", AccountSubject.Device));
        Assert.Null(mudancas.Find("segundo", AccountSubject.Device));

        // Dois envios: sai só depois do último.
        Assert.Same(emAndamento, mudancas.Enter("primeiro", AccountSubject.Device));
        mudancas.Leave(emAndamento);
        _relogio.Advance(AccountChanges.MaxAge);
        _relogio.Disparar();
        Assert.Same(emAndamento, mudancas.Find("primeiro", AccountSubject.Device));
        Assert.Null(mudancas.Find("outro1", AccountSubject.Device));
        mudancas.Leave(emAndamento);
        _relogio.Disparar();
        Assert.Null(mudancas.Find("primeiro", AccountSubject.Device));
    }

    private sealed class RelogioComTimer : TestTimeProvider
    {
        private Action _disparar = () => { };
        public void Disparar() => _disparar();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _disparar = () => callback(state);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
    }
}
