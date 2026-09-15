using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace RNTRCDigital.Services;

public sealed class GmailSettingsService
{
    private static readonly byte[] Entropy =
        Encoding.UTF8.GetBytes("Coopertral.RNTRCDigital.Gmail.v1");

    private readonly string _settingsPath;

    public GmailSettingsService()
    {
        var appDataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Coopertral",
            "RNTRCDigital");
        _settingsPath = Path.Combine(appDataRoot, "gmail-admin.json");
    }

    public bool IsConfigured => TryLoad() is not null;

    public GmailCredentials? TryLoad()
    {
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return null;
            }

            var stored = JsonSerializer.Deserialize<StoredGmailSettings>(
                File.ReadAllText(_settingsPath, Encoding.UTF8));
            if (stored is null ||
                string.IsNullOrWhiteSpace(stored.Email) ||
                string.IsNullOrWhiteSpace(stored.EncryptedAppPassword))
            {
                return null;
            }

            var encrypted = Convert.FromBase64String(stored.EncryptedAppPassword);
            var decrypted = ProtectedData.Unprotect(
                encrypted,
                Entropy,
                DataProtectionScope.CurrentUser);
            var appPassword = Encoding.UTF8.GetString(decrypted);
            return string.IsNullOrWhiteSpace(appPassword)
                ? null
                : new GmailCredentials(stored.Email.Trim(), appPassword);
        }
        catch
        {
            return null;
        }
    }

    public void Save(string email, string appPassword)
    {
        var normalizedEmail = email.Trim();
        var normalizedPassword = NormalizeAppPassword(appPassword);
        var encrypted = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(normalizedPassword),
            Entropy,
            DataProtectionScope.CurrentUser);
        var stored = new StoredGmailSettings(
            normalizedEmail,
            Convert.ToBase64String(encrypted));

        var directory = Path.GetDirectoryName(_settingsPath) ??
            throw new InvalidOperationException("A pasta de configuração do Gmail não foi encontrada.");
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            _settingsPath,
            JsonSerializer.Serialize(stored),
            new UTF8Encoding(false));
    }

    public void Clear()
    {
        if (File.Exists(_settingsPath))
        {
            File.Delete(_settingsPath);
        }
    }

    public static string NormalizeAppPassword(string value) =>
        new(value.Where(character => !char.IsWhiteSpace(character) && character != '-').ToArray());

    private sealed record StoredGmailSettings(string Email, string EncryptedAppPassword);
}

public sealed record GmailCredentials(string Email, string AppPassword);
