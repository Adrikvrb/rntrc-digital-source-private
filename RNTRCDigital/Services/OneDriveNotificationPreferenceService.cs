using Microsoft.Win32;

namespace RNTRCDigital.Services;

internal static class OneDriveNotificationPreferenceService
{
    private const string AccountsRegistryPath = @"Software\Microsoft\OneDrive\Accounts";
    private const string SharedItemNotificationValue = "ShareNotificationDisabled";

    /// <summary>
    /// Desativa somente os avisos de atividade de arquivos compartilhados, equivalentes
    /// à opção “Notificar-me quando outras pessoas compartilharem comigo ou editarem
    /// meus itens compartilhados” nas configurações do OneDrive.
    /// </summary>
    public static bool TryDisableSharedItemActivityNotifications(out string? error)
    {
        try
        {
            using var accountsKey = Registry.CurrentUser.OpenSubKey(
                AccountsRegistryPath,
                writable: true);
            if (accountsKey is null)
            {
                error = null;
                return false;
            }

            var configured = false;
            foreach (var accountName in accountsKey.GetSubKeyNames()
                         .Where(IsOneDriveSyncAccount))
            {
                using var accountKey = accountsKey.OpenSubKey(accountName, writable: true);
                if (accountKey is null)
                {
                    continue;
                }

                accountKey.SetValue(
                    SharedItemNotificationValue,
                    1,
                    RegistryValueKind.DWord);
                configured = true;
            }

            error = null;
            return configured;
        }
        catch (Exception ex) when (
            ex is UnauthorizedAccessException or System.Security.SecurityException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool IsOneDriveSyncAccount(string accountName) =>
        accountName.Equals("Personal", StringComparison.OrdinalIgnoreCase) ||
        accountName.StartsWith("Business", StringComparison.OrdinalIgnoreCase);
}