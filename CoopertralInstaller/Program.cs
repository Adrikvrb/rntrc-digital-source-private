using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;

namespace CoopertralInstaller;

internal static class Program
{
#if REINSTALL_PACKAGE
    private static readonly bool DedicatedReinstaller = true;
#else
    private static readonly bool DedicatedReinstaller = false;
#endif
    private const string RepairArgument = "--repair";
    private const string WaitPidArgument = "--wait-pid";
    private const string OneDriveDownloadAddress = "https://go.microsoft.com/fwlink/?linkid=2324845";
    private const string QuickAssistAddress = "ms-quick-assist:";
    private const string QuickAssistHelpAddress = "https://support.microsoft.com/pt-br/windows/apps/solve-pc-problems-remotely-using-quick-assist";
    private const uint MbOk = 0x00000000;
    private const uint MbYesNo = 0x00000004;
    private const uint MbIconInformation = 0x00000040;
    private const uint MbIconWarning = 0x00000030;
    private const uint MbIconError = 0x00000010;
    private const int IdYes = 6;
    private const int ErrorCancelled = 1223;

    [STAThread]
    private static async Task<int> Main(string[] args)
    {
        var bootstrapLogPath = CreateBootstrapLogPath();
        var repairMode = DedicatedReinstaller || args.Any(argument =>
            string.Equals(argument, RepairArgument, StringComparison.OrdinalIgnoreCase));
        var callerProcessId = ReadProcessIdArgument(args);
        string? oneDriveExecutableToRestart = null;
        WriteLog(
            bootstrapLogPath,
            repairMode ? "Reparo automático iniciado." : "Instalação iniciada.");

        try
        {
            if (DedicatedReinstaller)
            {
                var version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "atual";
                var answer = MessageBoxW(
                    IntPtr.Zero,
                    $"Reinstalar o Coopertral RNTRC Digital (versão {version})?\n\n" +
                    "O programa e o OneDrive serão fechados temporariamente. " +
                    "A instalação anterior será substituída. " +
                    "Os arquivos do OneDrive e os dados compartilhados serão preservados.\n\n" +
                    "Deseja continuar?",
                    "Reinstalação Coopertral RNTRC",
                    MbYesNo | MbIconInformation);
                if (answer != IdYes)
                {
                    WriteLog(bootstrapLogPath, "Reinstalação cancelada antes de alterar arquivos.");
                    return 0;
                }
            }

            if (repairMode)
            {
                await WaitForCallerExitAsync(callerProcessId, bootstrapLogPath);
                await StopInstalledApplicationProcessesAsync(bootstrapLogPath);
                oneDriveExecutableToRestart = await StopOneDriveForRepairAsync(bootstrapLogPath);
                await RemoveExistingInstallationAsync(bootstrapLogPath);
            }

            if (!IsOneDriveInstalled())
            {
                var answer = MessageBoxW(
                    IntPtr.Zero,
                    "O Microsoft OneDrive não foi encontrado. Ele é necessário para compartilhar o histórico entre os computadores.\n\nDeseja baixar e instalar o OneDrive oficial da Microsoft agora?",
                    "Instalação Coopertral RNTRC",
                    MbYesNo | MbIconInformation);

                if (answer == IdYes)
                {
                    try
                    {
                        await InstallOneDriveAsync(bootstrapLogPath);
                    }
                    catch (Exception ex)
                    {
                        WriteLog(bootstrapLogPath, "Falha ao preparar o OneDrive. A instalação do aplicativo continuará.", ex);
                        MessageBoxW(
                            IntPtr.Zero,
                            "Não foi possível instalar o OneDrive automaticamente. " +
                            "O Coopertral RNTRC será instalado normalmente e essa configuração poderá ser concluída na primeira abertura.\n\n" +
                            $"Detalhes foram salvos em:\n{bootstrapLogPath}",
                            "Instalação Coopertral RNTRC",
                            MbOk | MbIconWarning);
                    }
                }
            }

            if (!IsOneDriveInstalled())
            {
                try
                {
                    OfferQuickAssist(
                        "O OneDrive ainda não foi reconhecido neste computador. " +
                        "Se você estiver em contato com o suporte autorizado da Coopertral, a Assistência Rápida pode ser usada para concluir esta etapa.");
                }
                catch (Exception ex)
                {
                    WriteLog(bootstrapLogPath, "A Assistência Rápida não pôde ser aberta. A instalação do aplicativo continuará.", ex);
                }
            }

            await RunEmbeddedApplicationSetupAsync(bootstrapLogPath);
            RestartOneDriveAfterRepair(oneDriveExecutableToRestart, bootstrapLogPath);
            oneDriveExecutableToRestart = null;
            WriteLog(
                bootstrapLogPath,
                repairMode
                    ? "Reparo automático concluído com sucesso."
                    : "Instalação concluída com sucesso.");
            if (repairMode)
            {
                MessageBoxW(
                    IntPtr.Zero,
                    "O Coopertral RNTRC Digital foi reinstalado com sucesso.\n\n" +
                    "O OneDrive e os dados compartilhados foram preservados. Abra o programa normalmente.",
                    DedicatedReinstaller ? "Reinstalação concluída" : "Reparo concluído",
                    MbOk | MbIconInformation);
            }
            return 0;
        }
        catch (Exception ex)
        {
            WriteLog(
                bootstrapLogPath,
                repairMode
                    ? "Falha ao concluir o reparo automático."
                    : "Falha ao concluir a instalação.",
                ex);
            MessageBoxW(
                IntPtr.Zero,
                (repairMode
                    ? "Não foi possível concluir o reparo:\n\n"
                    : "Não foi possível concluir a instalação:\n\n") +
                ex.Message +
                $"\n\nRelatório técnico:\n{bootstrapLogPath}",
                repairMode ? "Reparo Coopertral RNTRC" : "Instalação Coopertral RNTRC",
                MbOk | MbIconError);
            return 1;
        }
        finally
        {
            RestartOneDriveAfterRepair(oneDriveExecutableToRestart, bootstrapLogPath);
        }
    }

    private static int? ReadProcessIdArgument(IReadOnlyList<string> args)
    {
        for (var index = 0; index < args.Count - 1; index++)
        {
            if (string.Equals(args[index], WaitPidArgument, StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(args[index + 1], out var processId) &&
                processId > 0)
            {
                return processId;
            }
        }

        return null;
    }

    private static async Task WaitForCallerExitAsync(int? callerProcessId, string bootstrapLogPath)
    {
        if (callerProcessId is null || callerProcessId == Environment.ProcessId)
        {
            return;
        }

        try
        {
            using var caller = Process.GetProcessById(callerProcessId.Value);
            if (caller.HasExited)
            {
                return;
            }

            WriteLog(
                bootstrapLogPath,
                $"Aguardando o aplicativo encerrar antes do reparo (PID {callerProcessId}).");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await caller.WaitForExitAsync(timeout.Token);
        }
        catch (ArgumentException)
        {
            // O processo já terminou.
        }
        catch (OperationCanceledException)
        {
            WriteLog(
                bootstrapLogPath,
                "O aplicativo não encerrou no tempo esperado; os processos instalados serão finalizados.");
        }
    }

    private static async Task StopInstalledApplicationProcessesAsync(string bootstrapLogPath)
    {
        var installationRoot = GetInstallationRoot();
        foreach (var processName in new[] { "Coopertral.RNTRCDigital", "Update" })
        {
            foreach (var process in Process.GetProcessesByName(processName))
            {
                using (process)
                {
                    if (process.Id == Environment.ProcessId ||
                        !IsProcessInsideDirectory(process, installationRoot))
                    {
                        continue;
                    }

                    try
                    {
                        WriteLog(
                            bootstrapLogPath,
                            $"Encerrando processo instalado {process.ProcessName} (PID {process.Id}).");
                        if (processName == "Coopertral.RNTRCDigital")
                        {
                            process.CloseMainWindow();
                            using var gracefulTimeout =
                                new CancellationTokenSource(TimeSpan.FromSeconds(5));
                            try
                            {
                                await process.WaitForExitAsync(gracefulTimeout.Token);
                                continue;
                            }
                            catch (OperationCanceledException)
                            {
                                // O encerramento forçado abaixo é restrito ao executável instalado.
                            }
                        }

                        process.Kill(entireProcessTree: true);
                        using var forcedTimeout =
                            new CancellationTokenSource(TimeSpan.FromSeconds(15));
                        await process.WaitForExitAsync(forcedTimeout.Token);
                    }
                    catch (InvalidOperationException)
                    {
                        // O processo encerrou entre a identificação e a tentativa.
                    }
                    catch (OperationCanceledException)
                    {
                        throw new InvalidOperationException(
                            $"O processo {processName} permaneceu aberto e impediu o reparo.");
                    }
                }
            }
        }
    }

    private static async Task<string?> StopOneDriveForRepairAsync(string bootstrapLogPath)
    {
        var runningProcesses = Process.GetProcessesByName("OneDrive");
        if (runningProcesses.Length == 0)
        {
            return null;
        }

        var oneDriveExecutable = FindOneDriveExecutable();
        WriteLog(
            bootstrapLogPath,
            "Pausando temporariamente o OneDrive para liberar arquivos durante o reparo.");
        if (oneDriveExecutable is not null)
        {
            try
            {
                using var shutdown = Process.Start(new ProcessStartInfo(oneDriveExecutable, "/shutdown")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                });
                if (shutdown is not null)
                {
                    using var shutdownTimeout =
                        new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    await shutdown.WaitForExitAsync(shutdownTimeout.Token);
                }
            }
            catch (Exception ex)
            {
                WriteLog(
                    bootstrapLogPath,
                    "O comando normal de encerramento do OneDrive não foi suficiente.",
                    ex);
            }
        }

        await Task.Delay(1000);
        foreach (var process in runningProcesses)
        {
            using (process)
            {
                try
                {
                    if (!process.HasExited)
                    {
                        process.Kill(entireProcessTree: false);
                        using var timeout =
                            new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        await process.WaitForExitAsync(timeout.Token);
                    }
                }
                catch (InvalidOperationException)
                {
                    // O OneDrive já terminou.
                }
            }
        }

        return oneDriveExecutable;
    }

    private static void RestartOneDriveAfterRepair(
        string? oneDriveExecutable,
        string bootstrapLogPath)
    {
        if (string.IsNullOrWhiteSpace(oneDriveExecutable) ||
            !File.Exists(oneDriveExecutable) ||
            Process.GetProcessesByName("OneDrive").Length > 0)
        {
            return;
        }

        try
        {
            _ = Process.Start(new ProcessStartInfo(oneDriveExecutable, "/background")
            {
                UseShellExecute = true
            });
            WriteLog(bootstrapLogPath, "OneDrive reaberto após o reparo.");
        }
        catch (Exception ex)
        {
            WriteLog(
                bootstrapLogPath,
                "O reparo terminou, mas o OneDrive não pôde ser reaberto automaticamente.",
                ex);
        }
    }

    private static async Task RemoveExistingInstallationAsync(string bootstrapLogPath)
    {
        var installationRoot = GetInstallationRoot();
        if (!Directory.Exists(installationRoot))
        {
            WriteLog(
                bootstrapLogPath,
                "Nenhuma instalação anterior foi encontrada; seguindo para a instalação limpa.");
            return;
        }

        EnsureExpectedInstallationRoot(installationRoot);
        var updaterPath = Path.Combine(installationRoot, "Update.exe");
        if (File.Exists(updaterPath))
        {
            var uninstallLogPath = Path.Combine(
                Path.GetDirectoryName(bootstrapLogPath)!,
                "velopack-repair-uninstall.log");
            var startInfo = new ProcessStartInfo(updaterPath)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("--silent");
            startInfo.ArgumentList.Add("--verbose");
            startInfo.ArgumentList.Add("--log");
            startInfo.ArgumentList.Add(uninstallLogPath);
            startInfo.ArgumentList.Add("uninstall");

            try
            {
                using var uninstaller = Process.Start(startInfo);
                if (uninstaller is not null)
                {
                    WriteLog(bootstrapLogPath, "Desinstalação oficial do Velopack iniciada.");
                    using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                    await uninstaller.WaitForExitAsync(timeout.Token);
                    WriteLog(
                        bootstrapLogPath,
                        $"Desinstalador do Velopack encerrado com o código {uninstaller.ExitCode}.");
                }
            }
            catch (Exception ex)
            {
                WriteLog(
                    bootstrapLogPath,
                    "A desinstalação oficial não removeu completamente a instalação; será usada a limpeza restrita aos binários.",
                    ex);
            }
        }

        for (var attempt = 1; attempt <= 20 && Directory.Exists(installationRoot); attempt++)
        {
            await Task.Delay(500);
        }

        if (!Directory.Exists(installationRoot))
        {
            return;
        }

        await StopInstalledApplicationProcessesAsync(bootstrapLogPath);
        Exception? lastError = null;
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            try
            {
                EnsureExpectedInstallationRoot(installationRoot);
                Directory.Delete(installationRoot, recursive: true);
                WriteLog(
                    bootstrapLogPath,
                    "Resíduos da instalação anterior foram removidos da pasta exclusiva de binários.");
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lastError = ex;
                WriteLog(
                    bootstrapLogPath,
                    $"A pasta de binários ainda está ocupada; nova tentativa {attempt}/5.",
                    ex);
                await Task.Delay(1000);
            }
        }

        throw new InvalidOperationException(
            "A instalação anterior permaneceu bloqueada mesmo após encerrar o aplicativo e o OneDrive.",
            lastError);
    }

    private static string GetInstallationRoot() =>
        Path.GetFullPath(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Coopertral.RNTRCDigital"));

    private static void EnsureExpectedInstallationRoot(string installationRoot)
    {
        var expectedRoot = GetInstallationRoot().TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
        var resolvedRoot = Path.GetFullPath(installationRoot).TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
        var localAppDataRoot = Environment
            .GetFolderPath(Environment.SpecialFolder.LocalApplicationData)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var parentRoot = Directory.GetParent(resolvedRoot)?.FullName.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);

        if (!string.Equals(expectedRoot, resolvedRoot, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(parentRoot, localAppDataRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "O caminho da instalação não corresponde à pasta exclusiva esperada. O reparo foi interrompido por segurança.");
        }
    }

    private static bool IsProcessInsideDirectory(Process process, string directory)
    {
        try
        {
            var executablePath = process.MainModule?.FileName;
            if (string.IsNullOrWhiteSpace(executablePath))
            {
                return false;
            }

            var normalizedDirectory = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                Path.DirectorySeparatorChar;
            return Path.GetFullPath(executablePath)
                .StartsWith(normalizedDirectory, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string? FindOneDriveExecutable()
    {
        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "OneDrive", "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Microsoft OneDrive", "OneDrive.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft OneDrive", "OneDrive.exe")
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static async Task InstallOneDriveAsync(string bootstrapLogPath)
    {
        var temporaryDirectory = Path.Combine(Path.GetTempPath(), "CoopertralRNTRCSetup");
        Directory.CreateDirectory(temporaryDirectory);
        var installerPath = Path.Combine(temporaryDirectory, "OneDriveSetup.exe");
        WriteLog(bootstrapLogPath, "Baixando o instalador oficial do OneDrive.");

        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10
        };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(5)
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CoopertralRNTRCSetup", "1.0"));

        using var response = await client.GetAsync(OneDriveDownloadAddress, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        var finalAddress = response.RequestMessage?.RequestUri
            ?? throw new InvalidOperationException("A Microsoft não retornou o endereço do instalador do OneDrive.");
        if (!IsMicrosoftDownloadHost(finalAddress.Host))
        {
            throw new InvalidOperationException("O download do OneDrive foi redirecionado para um endereço não reconhecido.");
        }

        await using (var source = await response.Content.ReadAsStreamAsync())
        await using (var destination = new FileStream(installerPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await source.CopyToAsync(destination);
        }

        var process = Process.Start(new ProcessStartInfo(installerPath, "/silent")
        {
            UseShellExecute = true
        }) ?? throw new InvalidOperationException("O instalador oficial do OneDrive não pôde ser iniciado.");
        WriteLog(bootstrapLogPath, "Instalador do OneDrive iniciado.");

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
            WriteLog(bootstrapLogPath, $"Instalador do OneDrive encerrado com o código {process.ExitCode}.");
            if (process.ExitCode != 0 && !IsOneDriveInstalled())
            {
                MessageBoxW(
                    IntPtr.Zero,
                    "O OneDrive não confirmou a instalação. O aplicativo será instalado normalmente e poderá concluir essa etapa na primeira abertura.",
                    "Instalação Coopertral RNTRC",
                    MbOk | MbIconWarning);
            }
        }
        catch (OperationCanceledException)
        {
            WriteLog(bootstrapLogPath, "O instalador do OneDrive excedeu o tempo de espera de cinco minutos.");
            MessageBoxW(
                IntPtr.Zero,
                "A instalação do OneDrive ainda está em andamento. O aplicativo continuará sendo instalado; conclua qualquer janela da Microsoft que estiver aberta.",
                "Instalação Coopertral RNTRC",
                MbOk | MbIconInformation);
        }
    }

    private static async Task RunEmbeddedApplicationSetupAsync(string bootstrapLogPath)
    {
        await using var embeddedSetup = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("CoopertralAppSetup.exe")
            ?? throw new InvalidOperationException("O instalador do aplicativo não foi incorporado a este arquivo.");

        var temporaryDirectory = Path.Combine(Path.GetTempPath(), "CoopertralRNTRCSetup");
        Directory.CreateDirectory(temporaryDirectory);
        var setupPath = Path.Combine(temporaryDirectory, $"CoopertralAppSetup-{Guid.NewGuid():N}.exe");
        var velopackLogPath = Path.Combine(Path.GetDirectoryName(bootstrapLogPath)!, "velopack-install.log");
        await using (var destination = new FileStream(setupPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            await embeddedSetup.CopyToAsync(destination);
        }

        WriteLog(bootstrapLogPath, $"Instalador interno extraído em {setupPath}.");
        var startInfo = new ProcessStartInfo(setupPath)
        {
            UseShellExecute = true
        };
        startInfo.ArgumentList.Add("--verbose");
        startInfo.ArgumentList.Add("--log");
        startInfo.ArgumentList.Add(velopackLogPath);

        try
        {
            Process process;
            try
            {
                process = Process.Start(startInfo)
                    ?? throw new InvalidOperationException("O Setup do aplicativo Coopertral não pôde ser iniciado.");
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
            {
                throw new InvalidOperationException(
                    "A execução foi cancelada pelo usuário ou bloqueada pelo Windows. " +
                    "Se apareceu o Microsoft Defender SmartScreen, use “Mais informações” e depois “Executar assim mesmo”.",
                    ex);
            }

            WriteLog(bootstrapLogPath, "Instalador interno iniciado.");
            await process.WaitForExitAsync();
            WriteLog(bootstrapLogPath, $"Instalador interno encerrado com o código {process.ExitCode}.");

            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException(
                    $"O instalador interno encerrou com o código {process.ExitCode}. " +
                    $"Consulte o diagnóstico em {velopackLogPath}.");
            }
        }
        finally
        {
            try
            {
                File.Delete(setupPath);
            }
            catch
            {
                // O Windows limpará o arquivo temporário posteriormente.
            }
        }
    }

    private static string CreateBootstrapLogPath()
    {
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Coopertral",
            "RNTRCDigital",
            "InstallerLogs");
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $"instalacao-{DateTime.Now:yyyyMMdd-HHmmss}.log");
    }

    private static void WriteLog(string path, string message, Exception? exception = null)
    {
        try
        {
            var detail = exception is null ? string.Empty : Environment.NewLine + exception;
            File.AppendAllText(
                path,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{detail}{Environment.NewLine}");
        }
        catch
        {
            // O log não deve impedir a instalação.
        }
    }

    private static bool IsOneDriveInstalled() =>
        FindOneDriveExecutable() is not null;

    private static void OfferQuickAssist(string reason)
    {
        var answer = MessageBoxW(
            IntPtr.Zero,
            reason + "\n\n" +
            "Deseja abrir a Assistência Rápida do Windows?\n\n" +
            "Você precisará informar o código de 6 dígitos recebido e autorizar o compartilhamento da tela. " +
            "O acesso termina ao fechar a Assistência Rápida e não permite uma nova conexão sem outro código.",
            "Ajuda com o OneDrive — Coopertral RNTRC",
            MbYesNo | MbIconInformation);

        if (answer != IdYes)
        {
            return;
        }

        OpenQuickAssist();
        MessageBoxW(
            IntPtr.Zero,
            "Conclua o atendimento na Assistência Rápida. Quando a configuração do OneDrive terminar, feche o suporte e clique em OK para continuar a instalação do Coopertral RNTRC.",
            "Assistência Rápida aberta",
            MbOk | MbIconInformation);
    }

    private static void OpenQuickAssist()
    {
        try
        {
            Process.Start(new ProcessStartInfo(QuickAssistAddress)
            {
                UseShellExecute = true
            });
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo(QuickAssistHelpAddress)
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    "A Assistência Rápida não pôde ser aberta. Abra o menu Iniciar e procure por “Assistência Rápida”.",
                    ex);
            }
        }
    }

    private static bool IsMicrosoftDownloadHost(string host) =>
        host.Equals("go.microsoft.com", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".microsoft.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("oneclient.sfx.ms", StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith(".sfx.ms", StringComparison.OrdinalIgnoreCase);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
}
