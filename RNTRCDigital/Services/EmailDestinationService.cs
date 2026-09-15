using System.IO;
using System.Net.Mail;

namespace RNTRCDigital.Services;

public sealed class EmailDestinationService
{
    private const string FileName = "email-destino.txt";
    private static readonly string[] RequiredAddresses =
    [
        "cadastro@coopertral.com.br",
        "adrik@coopertral.com.br",
        "contabilidade@coopertral.com.br"
    ];
    private static readonly HashSet<string> ExcludedAddresses =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "edi@coopertral.com.br",
            "afonso@coopertral.com.br"
        };

    public IReadOnlyList<string> GetConfiguredAddresses()
    {
        var environmentAddresses = ParseAddresses(
            Environment.GetEnvironmentVariable("COOPERTRAL_RNTRC_DESTINATION_EMAIL"));
        if (environmentAddresses.Count > 0)
        {
            return MergeWithRequiredAddresses(environmentAddresses);
        }

        var programDataFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Coopertral",
            "RNTRCDigital",
            FileName);
        var applicationFile = Path.Combine(AppContext.BaseDirectory, FileName);

        foreach (var file in new[] { programDataFile, applicationFile })
        {
            if (!File.Exists(file))
            {
                continue;
            }

            var addresses = File.ReadLines(file)
                .Where(line => !line.TrimStart().StartsWith('#'))
                .SelectMany(ParseAddresses)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (addresses.Length > 0)
            {
                return MergeWithRequiredAddresses(addresses);
            }
        }

        return RequiredAddresses;
    }

    private static IReadOnlyList<string> MergeWithRequiredAddresses(IEnumerable<string> addresses) =>
        addresses
            .Concat(RequiredAddresses)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

    private static IReadOnlyList<string> ParseAddresses(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        return value
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(address => IsValid(address) && !ExcludedAddresses.Contains(address))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsValid(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
        {
            return false;
        }

        try
        {
            return new MailAddress(address.Trim()).Address.Equals(address.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
