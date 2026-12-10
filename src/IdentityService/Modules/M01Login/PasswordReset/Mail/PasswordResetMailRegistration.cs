namespace IdentityService.Modules.M01Login.PasswordReset.Mail;

/// <summary>
/// NEW-13 (T-008 e T-010): registra o cliente do Resend como <see cref="IPasswordResetMailer"/> e o aviso de senha
/// alterada como <see cref="IPasswordChangedNotifier"/>.
/// </summary>
public static class PasswordResetMailRegistration
{
    /// <summary>
    /// Chamar ANTES de <c>AddM01PasswordReset</c>, que usa <c>TryAdd</c> para o dublê inerte. Desligada
    /// (<c>PASSWORD_RESET_ENABLED</c> falso), não registra nada e o dublê inerte fica (nada muda, AC-008.6).
    /// Ligada: cliente nomeado com base <c>https://api.resend.com</c>, tempo máximo de 5 s e nenhum manipulador de
    /// retentativa. O envio é singleton e cria o <see cref="HttpClient"/> pela fábrica a cada e-mail, para servir ao
    /// trabalhador (singleton) sem prender conexão.
    /// </summary>
    public static IServiceCollection AddM01PasswordResetMail(this IServiceCollection services, PasswordResetSettings settings)
    {
        if (!settings.Enabled)
        {
            return services;
        }

        services.AddHttpClient(ResendPasswordResetMailer.HttpClientName, client =>
        {
            client.BaseAddress = ResendPasswordResetMailer.BaseAddress;
            client.Timeout = ResendPasswordResetMailer.RequestTimeout;
        })
        // O próprio cliente registra o resultado (e-mail mascarado e status); os logs padrão da fábrica gravariam o texto
        // das exceções de rede, fora do nosso controle.
        .RemoveAllLoggers();
        services.AddSingleton<IPasswordResetMailer, ResendPasswordResetMailer>();

        // T-010: aviso de senha alterada (Q-2), enfileirado pelo EP-25 depois do commit e enviado em segundo plano.
        services.AddSingleton<ChannelPasswordChangedNotifier>();
        services.AddSingleton<IPasswordChangedNotifier>(sp => sp.GetRequiredService<ChannelPasswordChangedNotifier>());
        services.AddHostedService<PasswordChangedNotifierWorker>();
        return services;
    }
}
