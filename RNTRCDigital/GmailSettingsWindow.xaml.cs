using System.Diagnostics;
using System.Net.Mail;
using System.Windows;
using System.Windows.Media;
using RNTRCDigital.Services;

namespace RNTRCDigital;

public partial class GmailSettingsWindow : Window
{
    private const string GoogleAppPasswordsUrl = "https://myaccount.google.com/apppasswords";
    private readonly GmailSettingsService _settingsService;

    internal GmailSettingsWindow(GmailSettingsService settingsService)
    {
        _settingsService = settingsService;
        InitializeComponent();

        var existing = _settingsService.TryLoad();
        if (existing is not null)
        {
            EmailTextBox.Text = existing.Email;
            StatusText.Text = "Gmail automático já configurado neste computador. Para trocar a senha de app, cole uma nova.";
            StatusText.Foreground = new SolidColorBrush(Color.FromRgb(33, 122, 77));
            RemoveButton.IsEnabled = true;
        }
        else
        {
            RemoveButton.IsEnabled = false;
        }
    }

    private void OpenGoogleAppPasswords_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(GoogleAppPasswordsUrl)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            ShowError("Não foi possível abrir a página do Google: " + ex.Message);
        }
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        var email = EmailTextBox.Text.Trim();
        if (!MailAddress.TryCreate(email, out _))
        {
            ShowError("Informe um endereço Gmail ou Google Workspace válido.");
            return;
        }

        var appPassword = GmailSettingsService.NormalizeAppPassword(AppPasswordBox.Password);
        var existing = _settingsService.TryLoad();
        if (string.IsNullOrEmpty(appPassword) &&
            existing is not null &&
            string.Equals(existing.Email, email, StringComparison.OrdinalIgnoreCase))
        {
            DialogResult = true;
            Close();
            return;
        }

        if (appPassword.Length != 16)
        {
            ShowError("A senha de app deve ter 16 caracteres. Não use a senha normal da conta Google.");
            return;
        }

        try
        {
            _settingsService.Save(email, appPassword);
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            ShowError("Não foi possível proteger a configuração do Gmail: " + ex.Message);
        }
    }

    private void RemoveButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            _settingsService.Clear();
            DialogResult = true;
            Close();
        }
        catch (Exception ex)
        {
            ShowError("Não foi possível remover a configuração: " + ex.Message);
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void ShowError(string message)
    {
        StatusText.Text = message;
        StatusText.Foreground = new SolidColorBrush(Color.FromRgb(169, 51, 46));
    }
}
