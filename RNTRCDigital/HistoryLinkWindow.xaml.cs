using System.Diagnostics;
using System.Windows;
using System.Windows.Threading;
using RNTRCDigital.Services;

namespace RNTRCDigital;

public partial class HistoryLinkWindow : Window
{
    private const string OneDriveDownloadPage = "https://support.microsoft.com/onedrive/download-onedrive";
    private const string QuickAssistAddress = "ms-quick-assist:";
    private const string QuickAssistHelpPage = "https://support.microsoft.com/pt-br/windows/apps/solve-pc-problems-remotely-using-quick-assist";
    private readonly HistoryStorageService _historyStorageService;
    private readonly DispatcherTimer _connectionTimer;
    private bool _linkOpened;

    internal HistoryLinkWindow(HistoryStorageService historyStorageService)
    {
        _historyStorageService = historyStorageService;
        InitializeComponent();

        _connectionTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _connectionTimer.Tick += ConnectionTimer_Tick;
        Loaded += HistoryLinkWindow_Loaded;
        Closed += HistoryLinkWindow_Closed;
    }

    public bool Linked { get; private set; }

    private async void HistoryLinkWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Loaded -= HistoryLinkWindow_Loaded;
        BringToFront();

        ConnectionTitleText.Text = "VERIFICANDO O ONEDRIVE";
        ConnectionDetailText.Text = "Procurando uma vinculação já existente antes de solicitar um novo atalho...";
        ConnectionProgress.IsIndeterminate = true;
        LinkButton.IsEnabled = false;

        if (await TryCompleteConnectionWithRetryAsync())
        {
            return;
        }

        LinkButton.IsEnabled = true;
        ConnectionProgress.IsIndeterminate = false;
        UpdateInstructions();
        _connectionTimer.Start();
    }

    private void HistoryLinkWindow_Closed(object? sender, EventArgs e)
    {
        _connectionTimer.Stop();
        _connectionTimer.Tick -= ConnectionTimer_Tick;
    }

    private void LinkButton_Click(object sender, RoutedEventArgs e)
    {
        if (TryCompleteConnection())
        {
            return;
        }

        if (!HistoryStorageService.IsOneDriveInstalled())
        {
            Topmost = false;
            OpenExternalAddress(OneDriveDownloadPage);
            ConnectionTitleText.Text = "INSTALAÇÃO DO ONEDRIVE NECESSÁRIA";
            ConnectionDetailText.Text = "Instale o OneDrive pela página oficial. Depois, volte a esta janela; a verificação continuará automaticamente.";
            ConnectionProgress.IsIndeterminate = true;
            return;
        }

        HistoryStorageService.TryStartOneDrive();
        Topmost = false;
        OpenExternalAddress(HistoryStorageService.SharedFolderLink);
        _linkOpened = true;
        ConnectionTitleText.Text = "AGUARDANDO O ONEDRIVE";
        ConnectionDetailText.Text =
            "Escolha “Adicionar atalho aos Meus arquivos” e mantenha “Coopertral - Histórico RNTRC” na raiz de Meus arquivos. Não é necessário copiar nem baixar a pasta.";
        ConnectionProgress.IsIndeterminate = true;
        LinkButton.Content = "ABRIR O LINK NOVAMENTE";
    }

    private async Task<bool> TryCompleteConnectionWithRetryAsync()
    {
        if (TryCompleteConnection())
        {
            return true;
        }

        if (HistoryStorageService.IsOneDriveInstalled())
        {
            HistoryStorageService.TryStartOneDrive();
        }

        for (var attempt = 0; attempt < 6; attempt++)
        {
            await Task.Delay(400);
            if (TryCompleteConnection())
            {
                return true;
            }
        }

        return false;
    }

    private void BringToFront()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        ShowInTaskbar = true;
        Topmost = true;
        Activate();
        Focus();
    }

    private void ConnectionTimer_Tick(object? sender, EventArgs e)
    {
        if (TryCompleteConnection())
        {
            return;
        }

        UpdateInstructions();
    }

    private bool TryCompleteConnection()
    {
        if (!_historyStorageService.RefreshSharedConnection())
        {
            return false;
        }

        Linked = true;
        _connectionTimer.Stop();
        ConnectionProgress.IsIndeterminate = false;
        ConnectionProgress.Value = 100;
        ConnectionTitleText.Text = "HISTÓRICO VINCULADO";
        ConnectionDetailText.Text = "A pasta compartilhada foi reconhecida. Sincronizando os registros deste computador...";
        LinkButton.IsEnabled = false;
        Dispatcher.BeginInvoke(async () =>
        {
            await Task.Delay(700);
            DialogResult = true;
            Close();
        });
        return true;
    }

    private void UpdateInstructions()
    {
        if (!HistoryStorageService.IsOneDriveInstalled())
        {
            ConnectionTitleText.Text = "ONEDRIVE NÃO ENCONTRADO";
            ConnectionDetailText.Text = "O botão abrirá o download oficial da Microsoft. Depois da instalação, volte a esta janela.";
            LinkButton.Content = "INSTALAR ONEDRIVE";
            return;
        }

        if (!_linkOpened)
        {
            ConnectionTitleText.Text = "PRONTO PARA VINCULAR";
            ConnectionDetailText.Text =
                "O OneDrive está instalado. Adicione o atalho à raiz de Meus arquivos e mantenha o nome “Coopertral - Histórico RNTRC”.";
            LinkButton.Content = "VINCULAR BANCO DE DADOS";
        }
    }

    private static void OpenExternalAddress(string address)
    {
        try
        {
            Process.Start(new ProcessStartInfo(address)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                "Não foi possível abrir a página: " + ex.Message,
                "Vincular histórico",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void ContinueLocally_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void QuickAssistButton_Click(object sender, RoutedEventArgs e)
    {
        var confirmation = MessageBox.Show(
            this,
            "Abra a Assistência Rápida somente se você estiver em contato com o suporte autorizado da Coopertral.\n\n" +
            "Você deverá informar um código de 6 dígitos e autorizar o compartilhamento da tela. " +
            "O acesso termina quando a Assistência Rápida for fechada. Deseja continuar?",
            "Suporte temporário da Coopertral",
            MessageBoxButton.YesNo,
            MessageBoxImage.Information);
        if (confirmation != MessageBoxResult.Yes)
        {
            return;
        }

        Topmost = false;
        try
        {
            Process.Start(new ProcessStartInfo(QuickAssistAddress)
            {
                UseShellExecute = true
            });
            ConnectionTitleText.Text = "ASSISTÊNCIA RÁPIDA ABERTA";
            ConnectionDetailText.Text =
                "Informe o código recebido do suporte e permita o acesso. Depois da configuração, feche a Assistência Rápida; esta tela continuará verificando a pasta automaticamente.";
            ConnectionProgress.IsIndeterminate = true;
        }
        catch
        {
            OpenExternalAddress(QuickAssistHelpPage);
        }
    }
}
