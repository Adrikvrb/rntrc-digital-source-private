using System.Windows;
using RNTRCDigital.Services;

namespace RNTRCDigital;

public partial class StartupWindow : Window
{
    private readonly AppUpdateService _updateService = new();
    private readonly InstallationRepairService _repairService = new();
    private bool _isChecking;
    private bool _isRepairing;
    private bool _updateReadyForManualInstall;
    private bool _authenticationStarted;
    private bool _mainWindowOpened;
    private RntrcPortalWindow? _loginWindow;

    public StartupWindow()
    {
        InitializeComponent();
        VersionText.Text = $"Versão instalada {_updateService.CurrentVersion}";
        Loaded += StartupWindow_Loaded;
    }

    private async void StartupWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= StartupWindow_Loaded;
        await CheckForUpdatesAsync();
    }

    private async Task CheckForUpdatesAsync()
    {
        if (_isChecking)
        {
            return;
        }

        _isChecking = true;
        _updateReadyForManualInstall = false;
        ConfigureRecoveryActions(updateReady: false);
        RecoveryButtons.Visibility = Visibility.Collapsed;
        UpdateProgress.IsIndeterminate = true;
        UpdateProgress.Value = 0;
        StatusText.Text = "Verificando a versão mais recente...";
        DetailText.Text = "Aguarde enquanto preparamos tudo para você.";

        try
        {
            Action<int> progress = percent => Dispatcher.Invoke(() =>
            {
                UpdateProgress.IsIndeterminate = false;
                UpdateProgress.Value = percent;
                StatusText.Text = $"Baixando atualização... {percent}%";
                DetailText.Text = "Não feche o aplicativo durante o download.";
            });

            var result = await _updateService.CheckAndDownloadAsync(progress);
            switch (result.Status)
            {
                case AppUpdateStatus.ReadyToRestart:
                    ShowReadyToInstall(result.Version);
                    return;

                case AppUpdateStatus.UpToDate:
                    UpdateProgress.IsIndeterminate = false;
                    UpdateProgress.Value = 100;
                    StatusText.Text = "Aplicativo atualizado";
                    DetailText.Text = result.Message;
                    await Task.Delay(500);
                    BeginAuthentication();
                    return;

                case AppUpdateStatus.Portable:
                    StatusText.Text = "Abrindo a versão de testes";
                    DetailText.Text = "A atualização automática será ativada nas instalações feitas pelo Setup.";
                    await Task.Delay(650);
                    BeginAuthentication();
                    return;

                case AppUpdateStatus.NotConfigured:
                    StatusText.Text = "Abrindo o aplicativo";
                    DetailText.Text = "A origem central das atualizações ainda será configurada na publicação.";
                    await Task.Delay(650);
                    BeginAuthentication();
                    return;

                default:
                    ShowRecovery(result.Message);
                    return;
            }
        }
        catch (Exception ex)
        {
            ShowRecovery("Não foi possível verificar a atualização: " + ex.Message);
        }
        finally
        {
            _isChecking = false;
        }
    }

    private void ShowRecovery(string message)
    {
        _updateReadyForManualInstall = false;
        ConfigureRecoveryActions(updateReady: false);
        UpdateProgress.IsIndeterminate = false;
        UpdateProgress.Value = 0;
        StatusText.Text = "Não foi possível confirmar a versão";
        DetailText.Text = message +
            " Você pode abrir a versão instalada normalmente e tentar a verificação novamente mais tarde.";
        RecoveryButtons.Visibility = Visibility.Visible;
    }

    private void ShowReadyToInstall(string? version)
    {
        _updateReadyForManualInstall = true;
        ConfigureRecoveryActions(updateReady: true);
        UpdateProgress.IsIndeterminate = false;
        UpdateProgress.Value = 100;
        StatusText.Text = string.IsNullOrWhiteSpace(version)
            ? "Atualização pronta para instalar"
            : $"Versão {version} pronta para instalar";
        DetailText.Text =
            "Escolha INSTALAR AGORA para reiniciar e atualizar. " +
            "A instalação não será iniciada sem o seu clique.";
        RecoveryButtons.Visibility = Visibility.Visible;
    }

    private void ConfigureRecoveryActions(bool updateReady)
    {
        RepairInstallationButton.Visibility = updateReady
            ? Visibility.Collapsed
            : Visibility.Visible;
        RetryButton.Width = updateReady ? 116 : 104;
        RetryButton.Content = updateReady ? "INSTALAR AGORA" : "TENTAR DE NOVO";
    }

    private async void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (_updateReadyForManualInstall)
        {
            ApplyReadyUpdate();
            return;
        }

        await CheckForUpdatesAsync();
    }

    private void ApplyReadyUpdate()
    {
        if (_isChecking || _isRepairing || !_updateReadyForManualInstall)
        {
            return;
        }

        RecoveryButtons.IsEnabled = false;
        StatusText.Text = "Instalando a atualização...";
        DetailText.Text = "O aplicativo será fechado e reaberto automaticamente.";
        try
        {
            _updateService.ApplyAndRestart();
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            RecoveryButtons.IsEnabled = true;
            ShowRecovery(
                "Não foi possível instalar a atualização: " + ex.Message);
        }
    }

    private async void RepairInstallation_Click(object sender, RoutedEventArgs e)
    {
        if (_isRepairing || _isChecking)
        {
            return;
        }

        var confirmation = MessageBox.Show(
            this,
            "O aplicativo baixará e verificará o instalador mais recente. Em seguida, fechará o RNTRC Digital, pausará temporariamente o OneDrive, desinstalará somente os arquivos do programa e fará uma instalação limpa.\n\n" +
            "O histórico, o vínculo com o OneDrive e as configurações serão preservados. Deseja continuar?",
            "Reparar instalação",
            MessageBoxButton.YesNo,
            MessageBoxImage.Information);
        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        _isRepairing = true;
        RecoveryButtons.IsEnabled = false;
        UpdateProgress.IsIndeterminate = true;
        UpdateProgress.Value = 0;
        StatusText.Text = "Preparando o reparo da instalação...";
        DetailText.Text = "Baixando o instalador oficial e verificando sua integridade.";

        try
        {
            var progress = new Progress<int>(percent =>
            {
                UpdateProgress.IsIndeterminate = false;
                UpdateProgress.Value = percent;
                StatusText.Text = $"Baixando o reparo... {percent}%";
            });
            var installerPath = await _repairService.DownloadLatestInstallerAsync(progress);

            UpdateProgress.IsIndeterminate = false;
            UpdateProgress.Value = 100;
            StatusText.Text = "Abrindo o reparo da instalação";
            DetailText.Text =
                "O aplicativo será fechado. O OneDrive será reaberto automaticamente ao final.";
            InstallationRepairService.LaunchInstaller(
                installerPath,
                Environment.ProcessId);

            if (Application.Current is App app)
            {
                app.ShutdownApplication();
            }
            else
            {
                Application.Current.Shutdown();
            }
        }
        catch (Exception ex)
        {
            ShowRecovery(
                "Não foi possível preparar o reparo: " + ex.Message);
        }
        finally
        {
            _isRepairing = false;
            RecoveryButtons.IsEnabled = true;
        }
    }

    private void OpenCurrentVersion_Click(object sender, RoutedEventArgs e)
    {
        BeginAuthentication();
    }

    private void BeginAuthentication()
    {
        if (_authenticationStarted || _mainWindowOpened)
        {
            return;
        }

        _authenticationStarted = true;
        var loginWindow = new RntrcPortalWindow(keepAliveAfterLogin: true);
        _loginWindow = loginWindow;
        loginWindow.AuthenticationCompleted += LoginWindow_AuthenticationCompleted;
        loginWindow.Closed += LoginWindow_Closed;
        Application.Current.MainWindow = loginWindow;
        loginWindow.Show();
        Close();
    }

    private void LoginWindow_AuthenticationCompleted(object? sender, EventArgs e)
    {
        if (_mainWindowOpened || sender is not RntrcPortalWindow loginWindow ||
            !ReferenceEquals(loginWindow, _loginWindow))
        {
            return;
        }

        _mainWindowOpened = true;
        loginWindow.AuthenticationCompleted -= LoginWindow_AuthenticationCompleted;
        loginWindow.Closed -= LoginWindow_Closed;

        var mainWindow = new MainWindow();
        mainWindow.AttachAuthenticatedGovSession(loginWindow);
        Application.Current.MainWindow = mainWindow;
        mainWindow.Show();
        loginWindow.Owner = mainWindow;
    }

    private void LoginWindow_Closed(object? sender, EventArgs e)
    {
        if (_mainWindowOpened || sender is not RntrcPortalWindow loginWindow ||
            !ReferenceEquals(loginWindow, _loginWindow))
        {
            return;
        }

        loginWindow.AuthenticationCompleted -= LoginWindow_AuthenticationCompleted;
        loginWindow.Closed -= LoginWindow_Closed;
        _loginWindow = null;
        Application.Current.Shutdown();
    }
}
