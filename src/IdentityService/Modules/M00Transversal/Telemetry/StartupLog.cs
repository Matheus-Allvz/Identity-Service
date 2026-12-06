namespace IdentityService.Modules.M00Transversal.Telemetry;

/// <summary>
/// Mensagens fatais da subida, antes de existir um ILogger. Com LOG_FORMAT=json saem como uma linha JSON no
/// mesmo formato dos demais logs; senão, texto em stderr como sempre.
/// </summary>
public static class StartupLog
{
    public static void Fatal(IConfiguration configuration, string category, string message)
    {
        var json = false;
        try
        {
            json = ObservabilitySettings.IsJsonLogs(configuration);
        }
        catch (InvalidOperationException)
        {
            // valor inválido de LOG_FORMAT: cai para texto
        }

        if (json)
        {
            Console.Error.WriteLine(JsonLogFormatter.Serialize(
                "CRITICAL", ObservabilitySettings.ServiceLabel(configuration), category, message, null, null));
        }
        else
        {
            Console.Error.WriteLine(message);
        }
    }
}
