using System.ComponentModel;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;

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

    internal static string InstallationRoot => GetInstallationRoot();

    [STAThread]
    private static int Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var repairMode = DedicatedReinstaller || args.Any(argument =>
            string.Equals(argument, RepairArgument, StringComparison.OrdinalIgnoreCase));
        var context = new InstallerRunContext(
            repairMode,
            ReadProcessIdArgument(args),
            Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "atual",
            CreateBootstrapLogPath());

        using var wizard = new InstallerWizardForm(context);
        Application.Run(wizard);
        return wizard.ExitCode;
    }

    internal static bool IsOneDriveAvailable() => IsOneDriveInstalled();

    internal static async Task<InstallerOutcome> RunInstallationAsync(
        InstallerRunContext context,
        bool installOneDrive,
        IProgress<InstallerProgressInfo> progress)
    {
        string? oneDriveExecutableToRestart = null;
        string? warning = null;
        WriteLog(
            context.LogPath,
            context.RepairMode ? "Reparo automático iniciado." : "Instalação iniciada.");

        try
        {
            progress.Report(new InstallerProgressInfo(
                5,
                "Preparando a instalação",
                "Validando os arquivos e o ambiente deste computador."));

            if (context.RepairMode)
            {
                progress.Report(new InstallerProgressInfo(
                    12,
                    "Fechando os componentes em uso",
                    "O aplicativo e o OneDrive serão pausados somente durante o reparo."));
                await WaitForCallerExitAsync(context.CallerProcessId, context.LogPath);
                await StopInstalledApplicationProcessesAsync(context.LogPath);
                oneDriveExecutableToRestart = await StopOneDriveForRepairAsync(context.LogPath);

                progress.Report(new InstallerProgressInfo(
                    26,
                    "Removendo a instalação anterior",
                    "O histórico, as configurações e os arquivos compartilhados serão preservados."));
                await RemoveExistingInstallationAsync(context.LogPath);
            }

            if (!IsOneDriveInstalled() && installOneDrive)
            {
                progress.Report(new InstallerProgressInfo(
                    38,
                    "Preparando o Microsoft OneDrive",
                    "Usando a cópia oficial assinada que acompanha este instalador."));
                try
                {
                    await InstallOneDriveAsync(context.LogPath);
                }
                catch (Exception ex)
                {
                    warning =
                        "O aplicativo foi instalado, mas o OneDrive não pôde ser preparado automaticamente. " +
                        "Essa etapa poderá ser concluída na primeira abertura.";
                    WriteLog(
                        context.LogPath,
                        "Falha ao preparar o OneDrive. A instalação do aplicativo continuará.",
                        ex);
                }
            }

            if (!IsOneDriveInstalled() && warning is null)
            {
                warning =
                    "O OneDrive ainda não está disponível. Na primeira abertura, conclua sua instalação e vincule a pasta compartilhada do histórico.";
            }

            progress.Report(new InstallerProgressInfo(
                58,
                context.RepairMode ? "Reinstalando o aplicativo" : "Instalando o aplicativo",
                "Copiando os componentes do Coopertral RNTRC Digital para o perfil deste usuário."));
            await RunEmbeddedApplicationSetupAsync(context.LogPath);

            progress.Report(new InstallerProgressInfo(
                92,
                "Finalizando",
                "Conferindo a instalação e restaurando os componentes temporariamente pausados."));
            RestartOneDriveAfterRepair(oneDriveExecutableToRestart, context.LogPath);
            oneDriveExecutableToRestart = null;

            var successMessage = context.RepairMode
                ? "O Coopertral RNTRC Digital foi reparado com sucesso. Seus dados compartilhados foram preservados."
                : "O Coopertral RNTRC Digital foi instalado com sucesso.";
            WriteLog(
                context.LogPath,
                context.RepairMode
                    ? "Reparo automático concluído com sucesso."
                    : "Instalação concluída com sucesso.");
            progress.Report(new InstallerProgressInfo(100, "Concluído", successMessage));
            return new InstallerOutcome(
                true,
                successMessage,
                context.LogPath,
                IsOneDriveInstalled(),
                warning);
        }
        catch (Exception ex)
        {
            WriteLog(
                context.LogPath,
                context.RepairMode
                    ? "Falha ao concluir o reparo automático."
                    : "Falha ao concluir a instalação.",
                ex);
            return new InstallerOutcome(
                false,
                (context.RepairMode
                    ? "Não foi possível concluir o reparo: "
                    : "Não foi possível concluir a instalação: ") + ex.Message,
                context.LogPath,
                IsOneDriveInstalled());
        }
        finally
        {
            RestartOneDriveAfterRepair(oneDriveExecutableToRestart, context.LogPath);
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

    internal static void ConfigureDesktopShortcut(bool createShortcut)
    {
        var desktopDirectory = Environment.GetFolderPath(
            Environment.SpecialFolder.DesktopDirectory);
        var shortcutPath = Path.Combine(
            desktopDirectory,
            "Coopertral RNTRC Digital.lnk");

        if (!createShortcut)
        {
            if (File.Exists(shortcutPath))
            {
                File.Delete(shortcutPath);
            }

            return;
        }

        var executablePath = GetInstalledExecutablePath();
        if (!File.Exists(executablePath))
        {
            throw new FileNotFoundException(
                "O executável instalado não foi encontrado para a criação do atalho.",
                executablePath);
        }

        var shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException(
                "O componente do Windows responsável pela criação do atalho não está disponível.");
        object? shell = null;
        object? shortcut = null;
        try
        {
            shell = Activator.CreateInstance(shellType)
                ?? throw new InvalidOperationException(
                    "Não foi possível iniciar o componente de atalhos do Windows.");
            shortcut = shellType.InvokeMember(
                "CreateShortcut",
                BindingFlags.InvokeMethod,
                binder: null,
                target: shell,
                args: new object[] { shortcutPath });
            if (shortcut is null)
            {
                throw new InvalidOperationException(
                    "O Windows não retornou um atalho válido.");
            }

            var shortcutType = shortcut.GetType();
            shortcutType.InvokeMember(
                "TargetPath",
                BindingFlags.SetProperty,
                binder: null,
                target: shortcut,
                args: new object[] { executablePath });
            shortcutType.InvokeMember(
                "WorkingDirectory",
                BindingFlags.SetProperty,
                binder: null,
                target: shortcut,
                args: new object[] { GetInstallationRoot() });
            shortcutType.InvokeMember(
                "Description",
                BindingFlags.SetProperty,
                binder: null,
                target: shortcut,
                args: new object[] { "Coopertral RNTRC Digital" });
            shortcutType.InvokeMember(
                "IconLocation",
                BindingFlags.SetProperty,
                binder: null,
                target: shortcut,
                args: new object[] { executablePath + ",0" });
            shortcutType.InvokeMember(
                "Save",
                BindingFlags.InvokeMethod,
                binder: null,
                target: shortcut,
                args: null);
        }
        finally
        {
            if (shortcut is not null && Marshal.IsComObject(shortcut))
            {
                Marshal.FinalReleaseComObject(shortcut);
            }

            if (shell is not null && Marshal.IsComObject(shell))
            {
                Marshal.FinalReleaseComObject(shell);
            }
        }
    }

    internal static void LaunchInstalledApplication()
    {
        var executablePath = GetInstalledExecutablePath();
        if (!File.Exists(executablePath))
        {
            throw new FileNotFoundException(
                "O executável instalado não foi encontrado.",
                executablePath);
        }

        _ = Process.Start(new ProcessStartInfo(executablePath)
        {
            WorkingDirectory = GetInstallationRoot(),
            UseShellExecute = true
        }) ?? throw new InvalidOperationException(
            "O aplicativo não pôde ser iniciado.");
    }

    private static string GetInstalledExecutablePath() =>
        Path.Combine(GetInstallationRoot(), "Coopertral.RNTRCDigital.exe");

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
        await using var embeddedOneDriveSetup = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("MicrosoftOneDriveSetup.exe");
        if (embeddedOneDriveSetup is not null)
        {
            WriteLog(
                bootstrapLogPath,
                "Extraindo a cópia oficial incorporada do instalador do OneDrive.");
            await using var destination = new FileStream(
                installerPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None);
            await embeddedOneDriveSetup.CopyToAsync(destination);
        }
        else
        {
            await DownloadOneDriveSetupAsync(installerPath, bootstrapLogPath);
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
                throw new InvalidOperationException(
                    $"O instalador do OneDrive encerrou com o código {process.ExitCode} e a instalação não foi reconhecida.");
            }
        }
        catch (OperationCanceledException)
        {
            WriteLog(bootstrapLogPath, "O instalador do OneDrive excedeu o tempo de espera de cinco minutos.");
            throw new TimeoutException(
                "A instalação do OneDrive excedeu o tempo de espera. Conclua qualquer janela da Microsoft que ainda esteja aberta.");
        }
    }

    private static async Task DownloadOneDriveSetupAsync(
        string installerPath,
        string bootstrapLogPath)
    {
        WriteLog(
            bootstrapLogPath,
            "A cópia incorporada não está disponível; baixando o instalador oficial do OneDrive.");

        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 10
        };
        using var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(5)
        };
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("CoopertralRNTRCSetup", "1.0"));

        using var response = await client.GetAsync(
            OneDriveDownloadAddress,
            HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        var finalAddress = response.RequestMessage?.RequestUri
            ?? throw new InvalidOperationException(
                "A Microsoft não retornou o endereço do instalador do OneDrive.");
        if (!IsMicrosoftDownloadHost(finalAddress.Host))
        {
            throw new InvalidOperationException(
                "O download do OneDrive foi redirecionado para um endereço não reconhecido.");
        }

        await using var source = await response.Content.ReadAsStreamAsync();
        await using var destination = new FileStream(
            installerPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None);
        await source.CopyToAsync(destination);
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
        startInfo.ArgumentList.Add("--silent");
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

    internal static void OpenQuickAssist()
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
