using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

internal sealed class ActiveOrderOwnershipService
{
    private static readonly TimeSpan MaximumMarkerAge = TimeSpan.FromDays(30);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly HistoryStorageService _historyStorageService;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public ActiveOrderOwnershipService(HistoryStorageService historyStorageService)
    {
        _historyStorageService = historyStorageService;
    }

    public async Task<bool> MarkOpenedAsync(
        string govUserName,
        IReadOnlyList<RntrcVehicleOperation> vehicles,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _historyStorageService.RefreshSharedConnection();
            var sharedRoot = _historyStorageService.SharedRoot;
            if (sharedRoot is null)
            {
                return false;
            }

            var marker = new ActiveOrderOwnershipMarker(
                Guid.NewGuid().ToString("N"),
                _historyStorageService.DeviceId,
                Environment.MachineName,
                Environment.UserName,
                string.IsNullOrWhiteSpace(govUserName) ? "Conta gov.br" : govUserName.Trim(),
                DateTime.UtcNow,
                vehicles.Select(vehicle => new ActiveOrderVehicle(
                    vehicle.Plate,
                    vehicle.Renavam,
                    vehicle.OperationType)).ToArray());

            return await Task.Run(() =>
            {
                var directory = GetMarkerDirectory(sharedRoot);
                DeleteMarkerFiles(directory);
                WriteJsonAtomically(
                    Path.Combine(directory, $"{marker.DeviceId}.json"),
                    marker);
                return true;
            }, cancellationToken);
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<ActiveOrderOwnershipMarker?> TryGetLatestAsync(
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _historyStorageService.RefreshSharedConnection();
            var sharedRoot = _historyStorageService.SharedRoot;
            if (sharedRoot is null)
            {
                return null;
            }

            return await Task.Run(() =>
            {
                var nowUtc = DateTime.UtcNow;
                return ReadMarkers(GetMarkerDirectory(sharedRoot))
                    .Where(marker =>
                        marker.OpenedAtUtc <= nowUtc.AddMinutes(5) &&
                        nowUtc - marker.OpenedAtUtc <= MaximumMarkerAge)
                    .OrderByDescending(marker => marker.OpenedAtUtc)
                    .FirstOrDefault();
            }, cancellationToken);
        }
        catch (Exception ex) when (
            ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _historyStorageService.RefreshSharedConnection();
            var sharedRoot = _historyStorageService.SharedRoot;
            if (sharedRoot is null)
            {
                return;
            }

            await Task.Run(
                () => DeleteMarkerFiles(GetMarkerDirectory(sharedRoot)),
                cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Um marcador antigo não impede o uso do aplicativo e será substituído
            // na próxima abertura confirmada de pedido.
        }
        finally
        {
            _gate.Release();
        }
    }

    private static string GetMarkerDirectory(string sharedRoot) =>
        Path.Combine(sharedRoot, "Controle", "PedidosEmCadastramento", "Ativo");

    private static IReadOnlyList<ActiveOrderOwnershipMarker> ReadMarkers(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        var markers = new List<ActiveOrderOwnershipMarker>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            try
            {
                var marker = JsonSerializer.Deserialize<ActiveOrderOwnershipMarker>(
                    File.ReadAllText(path),
                    JsonOptions);
                if (marker is not null &&
                    !string.IsNullOrWhiteSpace(marker.MarkerId) &&
                    !string.IsNullOrWhiteSpace(marker.DeviceId))
                {
                    markers.Add(marker);
                }
            }
            catch (Exception ex) when (
                ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // O OneDrive pode estar sincronizando este arquivo; os demais continuam válidos.
            }
        }

        return markers;
    }

    private static void DeleteMarkerFiles(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        foreach (var path in Directory.EnumerateFiles(directory, "*.json"))
        {
            try
            {
                File.Delete(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // O marcador mais recente sempre prevalece durante a leitura.
            }
        }
    }

    private static void WriteJsonAtomically<T>(string path, T value)
    {
        var directory = Path.GetDirectoryName(path) ??
            throw new InvalidOperationException("A pasta do marcador de pedido não foi encontrada.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(
            directory,
            $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(value, JsonOptions));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                File.Delete(temporaryPath);
            }
            catch
            {
                // O arquivo temporário será ignorado e removido numa sincronização futura.
            }
        }
    }
}

internal sealed record ActiveOrderOwnershipMarker(
    string MarkerId,
    string DeviceId,
    string ComputerName,
    string WindowsUser,
    string GovUserName,
    DateTime OpenedAtUtc,
    IReadOnlyList<ActiveOrderVehicle> Vehicles);

internal sealed record ActiveOrderVehicle(
    string Plate,
    string Renavam,
    OperationType OperationType);
