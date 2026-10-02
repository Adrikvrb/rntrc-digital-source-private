using System.Diagnostics;
using Velopack;

namespace RNTRCDigital;

internal static class Program
{
    internal const string RestartAfterPidArgument = "--restart-after-pid";

    [STAThread]
    public static void Main()
    {
        WaitForPreviousInstanceWhenRestarting();
        VelopackApp.Build().Run();

        var application = new App();
        application.InitializeComponent();
        application.Run();
    }

    private static void WaitForPreviousInstanceWhenRestarting()
    {
        var arguments = Environment.GetCommandLineArgs();
        for (var index = 1; index < arguments.Length - 1; index++)
        {
            if (!string.Equals(
                    arguments[index],
                    RestartAfterPidArgument,
                    StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(arguments[index + 1], out var previousProcessId) ||
                previousProcessId <= 0 ||
                previousProcessId == Environment.ProcessId)
            {
                continue;
            }

            try
            {
                using var previousProcess = Process.GetProcessById(previousProcessId);
                previousProcess.WaitForExit(milliseconds: 15_000);
            }
            catch (ArgumentException)
            {
                // A instância anterior já encerrou; a inicialização pode continuar.
            }
            catch (InvalidOperationException)
            {
                // O processo terminou enquanto era consultado.
            }
            break;
        }
    }
}
