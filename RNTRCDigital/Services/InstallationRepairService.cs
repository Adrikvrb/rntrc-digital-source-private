using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;

namespace RNTRCDigital.Services;

internal sealed class InstallationRepairService
{
    private const string InstallerAddress =
        "https://github.com/Adrikvrb/coopertral-rntrc-releases/releases/latest/download/Instalar-Coopertral-RNTRC.exe";
    private const string ChecksumAddress =
        "https://github.com/Adrikvrb/coopertral-rntrc-releases/releases/latest/download/Instalar-Coopertral-RNTRC.exe.sha256";

    public async Task<string> DownloadLatestInstallerAsync(
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var repairDirectory = Path.Combine(
            Path.GetTempPath(),
            "CoopertralRNTRCRepair",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repairDirectory);
        var installerPath = Path.Combine(repairDirectory, "Instalar-Coopertral-RNTRC.exe");

        try
        {
            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
                MaxAutomaticRedirections = 10
            };
            using var client = new HttpClient(handler)
            {
                Timeout = TimeSpan.FromMinutes(10)
            };
            client.DefaultRequestHeaders.UserAgent.Add(
                new ProductInfoHeaderValue("CoopertralRNTRCRepair", "1.0"));

            var checksumText = await client.GetStringAsync(
                ChecksumAddress,
                cancellationToken);
            var expectedChecksum = ParseChecksum(checksumText);

            using var response = await client.GetAsync(
                InstallerAddress,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength;
            await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
            await using var destination = new FileStream(
                installerPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            var buffer = new byte[81920];
            long receivedBytes = 0;
            var lastPercent = -1;
            while (true)
            {
                var read = await source.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                {
                    break;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                receivedBytes += read;
                if (totalBytes is > 0)
                {
                    var percent = (int)Math.Clamp(receivedBytes * 100 / totalBytes.Value, 0, 100);
                    if (percent != lastPercent)
                    {
                        lastPercent = percent;
                        progress?.Report(percent);
                    }
                }
            }

            await destination.FlushAsync(cancellationToken);
            destination.Close();

            await using var installerStream = new FileStream(
                installerPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                81920,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var actualChecksum = Convert.ToHexString(
                await SHA256.HashDataAsync(installerStream, cancellationToken));
            if (!string.Equals(actualChecksum, expectedChecksum, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    "A verificação de segurança do instalador falhou. O arquivo baixado não será executado.");
            }

            progress?.Report(100);
            return installerPath;
        }
        catch
        {
            try
            {
                Directory.Delete(repairDirectory, recursive: true);
            }
            catch
            {
                // O Windows poderá remover posteriormente algum arquivo temporário bloqueado.
            }

            throw;
        }
    }

    public static void LaunchInstaller(string installerPath, int applicationProcessId)
    {
        if (!File.Exists(installerPath))
        {
            throw new FileNotFoundException(
                "O instalador de reparo baixado não foi encontrado.",
                installerPath);
        }

        var startInfo = new ProcessStartInfo(installerPath)
        {
            UseShellExecute = true,
            WorkingDirectory = Path.GetDirectoryName(installerPath)
        };
        startInfo.ArgumentList.Add("--repair");
        startInfo.ArgumentList.Add("--wait-pid");
        startInfo.ArgumentList.Add(applicationProcessId.ToString());

        _ = Process.Start(startInfo) ?? throw new InvalidOperationException(
            "O Windows não conseguiu iniciar o instalador de reparo.");
    }

    private static string ParseChecksum(string checksumText)
    {
        var checksum = checksumText
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        if (checksum is null ||
            checksum.Length != 64 ||
            checksum.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new InvalidOperationException(
                "O arquivo de verificação do instalador publicado é inválido.");
        }

        return checksum;
    }
}
