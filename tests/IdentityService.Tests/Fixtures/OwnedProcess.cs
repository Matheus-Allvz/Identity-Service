using System.Diagnostics;

namespace IdentityService.Tests.Fixtures;

/// <summary>
/// Processo real iniciado por um teste (o serviço ou o subcomando). No descarte, se ainda estiver rodando (prazo
/// estourado, asserção que falhou antes do fim), mata a árvore inteira: sem isso, um órfão continuaria ligado ao
/// Postgres, ao Redis e ao Kafka de teste, com o worker da outbox ativo, e contaminaria os testes seguintes (C-046).
/// </summary>
public sealed class OwnedProcess : IDisposable
{
    private OwnedProcess(Process process)
    {
        Process = process;
    }

    public Process Process { get; }

    public static OwnedProcess Start(ProcessStartInfo startInfo) =>
        new(Process.Start(startInfo) ?? throw new InvalidOperationException("o processo não iniciou"));

    public void Dispose()
    {
        try
        {
            if (!Process.HasExited)
            {
                Process.Kill(entireProcessTree: true);
                Process.WaitForExit(10000);
            }
        }
        catch (InvalidOperationException)
        {
            // já encerrou entre a verificação e o Kill
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // sem acesso ao processo (já encerrando)
        }
        finally
        {
            Process.Dispose();
        }
    }
}
