using System.IO;
using System.Reflection;
using Velopack;

namespace RNTRCDigital.Services;

public enum AppUpdateStatus
{
    NotConfigured,
    Portable,
    UpToDate,
    ReadyToRestart,
    Error
}

public sealed record AppUpdateResult(AppUpdateStatus Status, string Message, string? Version = null);

public sealed class AppUpdateService
{
    private const string SourceFileName = "update-source.txt";
    private const string GitHubSourcePrefix = "github:";
    private UpdateManager? _manager;
    private UpdateInfo? _pendingUpdate;

    public string CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";

    public async Task<AppUpdateResult> CheckAndDownloadAsync(
        Action<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var source = ReadUpdateSource();
            if (string.IsNullOrWhiteSpace(source))
            {
                return new AppUpdateResult(
                    AppUpdateStatus.NotConfigured,
                    $"Versão {CurrentVersion} • origem de atualização ainda não definida");
            }

            _manager = CreateUpdateManager(source);
            if (!_manager.IsInstalled)
            {
                return new AppUpdateResult(
                    AppUpdateStatus.Portable,
                    $"Versão {CurrentVersion} • instale pelo Setup para receber atualizações");
            }

            _pendingUpdate = await _manager.CheckForUpdatesAsync();
            if (_pendingUpdate is null)
            {
                return new AppUpdateResult(
                    AppUpdateStatus.UpToDate,
                    $"Versão {CurrentVersion} • aplicativo atualizado");
            }

            await _manager.DownloadUpdatesAsync(_pendingUpdate, progress, cancellationToken);
            var version = _pendingUpdate.TargetFullRelease.Version.ToString();
            return new AppUpdateResult(
                AppUpdateStatus.ReadyToRestart,
                $"Versão {version} baixada • pronta para instalar",
                version);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new AppUpdateResult(
                AppUpdateStatus.Error,
                "Falha ao verificar atualizações: " + ex.Message);
        }
    }

    public void ApplyAndRestart()
    {
        if (_manager is null || _pendingUpdate is null)
        {
            throw new InvalidOperationException("Nenhuma atualização está pronta para instalação.");
        }

        _manager.ApplyUpdatesAndRestart(_pendingUpdate.TargetFullRelease);
    }

    private static UpdateManager CreateUpdateManager(string source)
    {
        if (source.StartsWith(GitHubSourcePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var repositoryUrl = source[GitHubSourcePrefix.Length..].Trim();
            if (!Uri.TryCreate(repositoryUrl, UriKind.Absolute, out var repositoryUri) ||
                !string.Equals(repositoryUri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("O endereço do repositório de atualizações do GitHub é inválido.");
            }

            // A origem direta usa os arquivos públicos do último Release e evita a API
            // anônima do GitHub, cujo limite é compartilhado por todas as máquinas no mesmo IP.
            var directReleaseSource = repositoryUrl.TrimEnd('/') + "/releases/latest/download";
            return new UpdateManager(directReleaseSource);
        }

        return new UpdateManager(source);
    }

    private static string? ReadUpdateSource()
    {
        var environmentSource = Environment.GetEnvironmentVariable("COOPERTRAL_RNTRC_UPDATE_SOURCE");
        if (!string.IsNullOrWhiteSpace(environmentSource))
        {
            return environmentSource.Trim();
        }

        var programDataFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "Coopertral",
            "RNTRCDigital",
            SourceFileName);
        var applicationFile = Path.Combine(AppContext.BaseDirectory, SourceFileName);

        foreach (var file in new[] { programDataFile, applicationFile })
        {
            if (!File.Exists(file))
            {
                continue;
            }

            var source = File.ReadLines(file)
                .Select(line => line.Trim())
                .FirstOrDefault(line => line.Length > 0 && !line.StartsWith('#'));
            if (!string.IsNullOrWhiteSpace(source))
            {
                return source;
            }
        }

        return null;
    }
}
