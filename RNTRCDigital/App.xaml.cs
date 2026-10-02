using System.Configuration;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Windows;

namespace RNTRCDigital
{
    /// <summary>
    /// Interaction logic for App.xaml
    /// </summary>
    public partial class App : Application
    {
        #if DEBUG
                private const string SingleInstanceMutexName =
                    @"Local\Coopertral.RNTRCDigital.SingleInstance.Debug";
                private const string ActivationPipeName =
                    "Coopertral.RNTRCDigital.Activation.Debug";
        #else
        private const string SingleInstanceMutexName =
            @"Local\Coopertral.RNTRCDigital.SingleInstance";
        private const string ActivationPipeName =
            "Coopertral.RNTRCDigital.Activation";
        #endif        
        
        private Mutex? _singleInstanceMutex;
        private CancellationTokenSource? _activationListenerCancellation;
        private bool _ownsSingleInstanceMutex;

        internal static bool IsShuttingDown { get; private set; }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            _singleInstanceMutex = new Mutex(
                initiallyOwned: true,
                SingleInstanceMutexName,
                out _ownsSingleInstanceMutex);
            if (!_ownsSingleInstanceMutex)
            {
                SignalRunningInstance();
                IsShuttingDown = true;
                Shutdown();
                return;
            }

            _activationListenerCancellation = new CancellationTokenSource();
            _ = ListenForActivationAsync(_activationListenerCancellation.Token);

            var startupWindow = new StartupWindow();
            MainWindow = startupWindow;
            startupWindow.Show();
        }

        internal void RestartApplication()
        {
            if (IsShuttingDown)
            {
                return;
            }

            var executablePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            {
                throw new InvalidOperationException(
                    "O executável do RNTRC Digital não foi localizado para o reinício.");
            }

            var startInfo = new ProcessStartInfo(executablePath)
            {
                UseShellExecute = true,
                WorkingDirectory = AppContext.BaseDirectory
            };
            startInfo.ArgumentList.Add(Program.RestartAfterPidArgument);
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString());

            _ = Process.Start(startInfo) ?? throw new InvalidOperationException(
                "O Windows não conseguiu preparar a nova abertura do RNTRC Digital.");
            ShutdownApplication();
        }
        internal void ShutdownApplication()
        {
            if (IsShuttingDown)
            {
                return;
            }

            IsShuttingDown = true;

            // Para de aceitar comandos de ativação de outra instância.
            try
            {
                _activationListenerCancellation?.Cancel();
            }
            catch
            {
                // O encerramento deve continuar mesmo se o listener já tiver parado.
            }

            // Fecha explicitamente todas as janelas, inclusive WebView2 ocultos.
            foreach (var window in Windows.OfType<Window>().ToArray())
            {
                try
                {
                    window.Close();
                }
                catch
                {
                    // Uma janela com problema não pode impedir o encerramento geral.
                }
            }

            // Segurança: o encerramento normal deve acontecer primeiro.
            // Se algo mantiver o processo preso, encerra definitivamente após 8 segundos.
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(8));
                Environment.Exit(0);
            });

            Shutdown();
        }

        private static void SignalRunningInstance()
        {
            for (var attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    using var client = new NamedPipeClientStream(
                        ".",
                        ActivationPipeName,
                        PipeDirection.Out,
                        PipeOptions.Asynchronous);
                    client.Connect(300);
                    using var writer = new StreamWriter(client, Encoding.UTF8) { AutoFlush = true };
                    writer.WriteLine("ACTIVATE");
                    return;
                }
                catch
                {
                    Thread.Sleep(125);
                }
            }
        }

        private async Task ListenForActivationAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await using var server = new NamedPipeServerStream(
                        ActivationPipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync(cancellationToken);
                    using var reader = new StreamReader(server, Encoding.UTF8);
                    var command = await reader.ReadLineAsync(cancellationToken);
                    if (string.Equals(command, "ACTIVATE", StringComparison.Ordinal))
                    {
                        await Dispatcher.InvokeAsync(ActivateCurrentWindow);
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    try
                    {
                        await Task.Delay(300, cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
        }

        private void ActivateCurrentWindow()
        {
            if (MainWindow is RNTRCDigital.MainWindow mainWindow)
            {
                mainWindow.RestoreFromBackground();
                return;
            }

            var target = Windows
                .OfType<Window>()
                .FirstOrDefault(window => window.IsVisible) ?? MainWindow;
            if (target is null)
            {
                return;
            }

            if (!target.IsVisible)
            {
                target.Show();
            }

            target.ShowInTaskbar = true;
            if (target.WindowState == WindowState.Minimized)
            {
                target.WindowState = WindowState.Normal;
            }

            target.Activate();
            target.Topmost = true;
            target.Topmost = false;
            target.Focus();
        }

        protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
        {
            IsShuttingDown = true;
            base.OnSessionEnding(e);
        }

        protected override void OnExit(ExitEventArgs e)
        {
            IsShuttingDown = true;
            _activationListenerCancellation?.Cancel();
            _activationListenerCancellation?.Dispose();
            _activationListenerCancellation = null;
            if (_ownsSingleInstanceMutex)
            {
                try
                {
                    _singleInstanceMutex?.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // A instância já deixou de possuir o mutex durante o encerramento.
                }
            }

            _singleInstanceMutex?.Dispose();
            _singleInstanceMutex = null;
            base.OnExit(e);
        }
    }

}
