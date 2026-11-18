using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Text;
using Microsoft.Win32;
using RNTRCDigital.Models;

namespace RNTRCDigital.Services;

internal sealed class HistoryStorageService
{
    public const string SharedFolderName = "Coopertral - Histórico RNTRC";
    public const string SharedFolderLink = "https://1drv.ms/f/c/92ef6771eb4dca0e/IgBrRRNhBMD0TKG0Lq8H3fH4AS_5UXLW8bJYT1LNnyYIzho?e=emYqy3";
    public static readonly DateTime HistoryStartDate = new(2026, 9, 6);
    private const int MaximumDisplayedRecords = 500;
    private static readonly string[] Header =
    [
        "ID", "DATA_HORA", "COMPUTADOR", "USUARIO_WINDOWS", "PLACA",
        "RENAVAM", "OPERACAO", "STATUS", "MENSAGEM", "USUARIO_GOV_BR"
    ];

    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly SemaphoreSlim OneDriveStartGate = new(1, 1);
    private readonly string _localRoot;
    private readonly string _connectionStatePath;
    private readonly string _deviceId;
    private readonly StorageRecoveryIncidentService _recoveryIncidentService;

    public HistoryStorageService()
    {
        var appDataRoot = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Coopertral",
            "RNTRCDigital");
        _localRoot = Path.Combine(appDataRoot, "HistoricoLocal");
        Directory.CreateDirectory(_localRoot);
        _connectionStatePath = Path.Combine(
            appDataRoot,
            "shared-history-connection.txt");
        _deviceId = LoadOrCreateDeviceId(appDataRoot);
        _ = OneDriveNotificationPreferenceService
            .TryDisableSharedItemActivityNotifications(out _);
        SharedRoot = FindSharedRoot();
        if (SharedRoot is not null)
        {
            RememberSharedConnection(SharedRoot);
        }
        _recoveryIncidentService = new StorageRecoveryIncidentService(
            appDataRoot,
            _deviceId,
            () => SharedRoot);
        _recoveryIncidentService.IncidentReported += incident =>
            StorageRecoveryIncidentReported?.Invoke(incident);
    }

    public string? SharedRoot { get; private set; }

    public event Action<StorageRecoveryIncident>? StorageRecoveryIncidentReported;

    public bool IsShared => SharedRoot is not null;

    public bool SharedConnectionExpected => File.Exists(_connectionStatePath);

    public string DeviceId => _deviceId;

    public string StorageStatus => IsShared
        ? "OneDrive conectado — histórico compartilhado e cópia local ativa."
        : SharedConnectionExpected
            ? "A pasta compartilhada já esteve conectada, mas não está disponível agora. Os registros permanecem preservados localmente até a recuperação."
        : $"Histórico salvo neste computador. Para compartilhar, adicione ao OneDrive a pasta “{SharedFolderName}”.";

    public bool RefreshSharedConnection()
    {
        // A conta pode ter sido configurada depois que o aplicativo foi aberto.
        _ = OneDriveNotificationPreferenceService
            .TryDisableSharedItemActivityNotifications(out _);
        SharedRoot = FindSharedRoot();
        if (SharedRoot is not null)
        {
            RememberSharedConnection(SharedRoot);
        }
        return IsShared;
    }

    public async Task<bool> WaitForSharedDatabaseReadyAsync(
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        var deadlineUtc = DateTime.UtcNow + (timeout < TimeSpan.Zero
            ? TimeSpan.Zero
            : timeout);

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var oneDriveRunning = await EnsureOneDriveRunningAsync(cancellationToken);
            RefreshSharedConnection();
            var sharedRoot = SharedRoot;
            if (oneDriveRunning &&
                !string.IsNullOrWhiteSpace(sharedRoot) &&
                await Task.Run(
                    () => ProbeSharedDatabase(sharedRoot),
                    cancellationToken))
            {
                RememberSharedConnection(sharedRoot);
                return true;
            }

            var remaining = deadlineUtc - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                return false;
            }

            await Task.Delay(
                remaining < TimeSpan.FromSeconds(1)
                    ? remaining
                    : TimeSpan.FromSeconds(1),
                cancellationToken);
        }
    }

    private bool ProbeSharedDatabase(string sharedRoot)
    {
        string? probePath = null;
        try
        {
            if (!Directory.Exists(sharedRoot))
            {
                return false;
            }

            // A pasta do atalho pode aparecer antes de o OneDrive receber sua
            // estrutura. Abrir um arquivo existente força e confirma a hidratação.
            var existingFile = Directory
                .EnumerateFiles(sharedRoot, "*", SearchOption.AllDirectories)
                .FirstOrDefault(path =>
                    !Path.GetExtension(path).Equals(
                        ".tmp",
                        StringComparison.OrdinalIgnoreCase));
            if (existingFile is null)
            {
                return false;
            }

            using (var stream = new FileStream(
                       existingFile,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length > 0)
                {
                    _ = stream.ReadByte();
                }
            }

            // Confirma também a gravação usada pelos históricos, catálogos e
            // arquivos de coordenação entre computadores.
            var probeDirectory = Path.Combine(sharedRoot, "Controle");
            Directory.CreateDirectory(probeDirectory);
            probePath = Path.Combine(
                probeDirectory,
                $".conexao-{_deviceId[..8]}.tmp");
            File.WriteAllText(
                probePath,
                DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                new UTF8Encoding(false));
            using (var stream = new FileStream(
                       probePath,
                       FileMode.Open,
                       FileAccess.Read,
                       FileShare.ReadWrite | FileShare.Delete))
            {
                _ = stream.ReadByte();
            }

            File.Delete(probePath);
            probePath = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(probePath))
            {
                try
                {
                    File.Delete(probePath);
                }
                catch
                {
                    // O arquivo temporário será ignorado e removido numa tentativa futura.
                }
            }
        }
    }

    private void RememberSharedConnection(string sharedRoot)
    {
        try
        {
            var normalizedRoot = Path.GetFullPath(sharedRoot);
            if (File.Exists(_connectionStatePath) &&
                string.Equals(
                    File.ReadAllText(_connectionStatePath).Trim(),
                    normalizedRoot,
                    StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_connectionStatePath)!);
            File.WriteAllText(
                _connectionStatePath,
                normalizedRoot,
                new UTF8Encoding(false));
        }
        catch
        {
            // O reconhecimento atual continua válido mesmo que o marcador local
            // não possa ser atualizado nesta tentativa.
        }
    }

    public Task<IReadOnlyList<StorageRecoveryIncident>> LoadRecoveryIncidentsAsync(
        CancellationToken cancellationToken = default) =>
        _recoveryIncidentService.LoadAsync(cancellationToken);

    public Task AcknowledgeRecoveryIncidentsAsync(
        IEnumerable<string> incidentIds,
        string acknowledgedBy,
        CancellationToken cancellationToken = default) =>
        _recoveryIncidentService.AcknowledgeAsync(incidentIds, acknowledgedBy, cancellationToken);

    internal void ReportStorageRecovery(
        string category,
        string originalPath,
        string backupPath,
        int? activeReadableRecords,
        int? backupRecords,
        int? damagedRecords,
        string reason) =>
        _recoveryIncidentService.Report(
            category,
            originalPath,
            backupPath,
            activeReadableRecords,
            backupRecords,
            damagedRecords,
            reason);

    public async Task<SharedDatabaseStorageInfo> GetSharedDatabaseStorageInfoAsync(
        CancellationToken cancellationToken = default)
    {
        RefreshSharedConnection();
        var sharedRoot = SharedRoot;
        if (sharedRoot is null)
        {
            return new SharedDatabaseStorageInfo(
                false,
                string.Empty,
                SharedFolderLink,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                0,
                null,
                "A pasta compartilhada não foi encontrada neste computador.");
        }

        return await Task.Run(() =>
        {
            var fileCount = 0;
            var totalBytes = 0L;
            var historyFileCount = 0;
            var historyBytes = 0L;
            var controlFileCount = 0;
            var controlBytes = 0L;
            var backupFileCount = 0;
            var backupBytes = 0L;
            var otherFileCount = 0;
            var otherBytes = 0L;
            DateTime? latestWriteUtc = null;

            try
            {
                foreach (var path in Directory.EnumerateFiles(
                             sharedRoot,
                             "*",
                             SearchOption.AllDirectories))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (Path.GetExtension(path).Equals(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    FileInfo file;
                    try
                    {
                        file = new FileInfo(path);
                        if (!file.Exists)
                        {
                            continue;
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }

                    fileCount++;
                    totalBytes += file.Length;
                    if (!latestWriteUtc.HasValue || file.LastWriteTimeUtc > latestWriteUtc.Value)
                    {
                        latestWriteUtc = file.LastWriteTimeUtc;
                    }

                    var relativePath = Path.GetRelativePath(sharedRoot, path);
                    if (Path.GetExtension(path).Equals(".bak", StringComparison.OrdinalIgnoreCase) ||
                        relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                            .Contains("Backups", StringComparer.OrdinalIgnoreCase))
                    {
                        backupFileCount++;
                        backupBytes += file.Length;
                    }
                    else if (relativePath.StartsWith(
                            $"CadastroVeiculos{Path.DirectorySeparatorChar}",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        otherFileCount++;
                        otherBytes += file.Length;
                    }
                    else if (Path.GetExtension(path).Equals(".csv", StringComparison.OrdinalIgnoreCase))
                    {
                        historyFileCount++;
                        historyBytes += file.Length;
                    }
                    else if (relativePath.StartsWith(
                                 $"Controle{Path.DirectorySeparatorChar}",
                                 StringComparison.OrdinalIgnoreCase))
                    {
                        controlFileCount++;
                        controlBytes += file.Length;
                    }
                    else
                    {
                        otherFileCount++;
                        otherBytes += file.Length;
                    }
                }

                return new SharedDatabaseStorageInfo(
                    true,
                    sharedRoot,
                    SharedFolderLink,
                    fileCount,
                    totalBytes,
                    historyFileCount,
                    historyBytes,
                    controlFileCount,
                    controlBytes,
                    backupFileCount,
                    backupBytes,
                    otherFileCount,
                    otherBytes,
                    latestWriteUtc,
                    null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new SharedDatabaseStorageInfo(
                    true,
                    sharedRoot,
                    SharedFolderLink,
                    fileCount,
                    totalBytes,
                    historyFileCount,
                    historyBytes,
                    controlFileCount,
                    controlBytes,
                    backupFileCount,
                    backupBytes,
                    otherFileCount,
                    otherBytes,
                    latestWriteUtc,
                    "Nem todos os arquivos puderam ser consultados: " + ex.Message);
            }
        }, cancellationToken);
    }

    public static bool IsOneDriveInstalled() => FindOneDriveExecutable() is not null;

    public static bool IsOneDriveRunning()
    {
        Process[] processes = [];
        try
        {
            processes = Process.GetProcessesByName("OneDrive");
            return processes.Any(process => !process.HasExited);
        }
        catch
        {
            return false;
        }
        finally
        {
            foreach (var process in processes)
            {
                process.Dispose();
            }
        }
    }

    public static async Task<bool> EnsureOneDriveRunningAsync(
        CancellationToken cancellationToken = default)
    {
        if (IsOneDriveRunning())
        {
            return true;
        }

        await OneDriveStartGate.WaitAsync(cancellationToken);
        try
        {
            if (IsOneDriveRunning())
            {
                return true;
            }

            if (!TryStartOneDrive())
            {
                return false;
            }

            for (var attempt = 0; attempt < 20; attempt++)
            {
                await Task.Delay(500, cancellationToken);
                if (!IsOneDriveRunning())
                {
                    continue;
                }

                // Dá tempo para o cliente retomar a fila de sincronização antes da leitura.
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                return true;
            }

            return false;
        }
        finally
        {
            OneDriveStartGate.Release();
        }
    }

    public static bool TryStartOneDrive()
    {
        if (IsOneDriveRunning())
        {
            return true;
        }

        var executable = FindOneDriveExecutable();
        if (executable is null)
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo(executable)
            {
                Arguments = "/background",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<OperationRecord>> LoadAsync(
        DateTime? month = null,
        string? vehicleQuery = null)
    {
        await _gate.WaitAsync();
        try
        {
            return await Task.Run<IReadOnlyList<OperationRecord>>(() =>
            {
                var normalizedQuery = NormalizeVehicleSearch(vehicleQuery);
                DateTime? selectedMonth = string.IsNullOrEmpty(normalizedQuery)
                    ? month ?? new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1)
                    : null;
                RefreshSharedConnection();
                if (SharedRoot is not null)
                {
                    SynchronizeLocalRecords(selectedMonth);
                }

                var records = new Dictionary<string, OperationRecord>(StringComparer.OrdinalIgnoreCase);
                ReadAllRecords(_localRoot, records, selectedMonth, normalizedQuery);
                if (SharedRoot is not null)
                {
                    ReadAllRecords(SharedRoot, records, selectedMonth, normalizedQuery);
                }

                var orderedRecords = records.Values
                    .OrderByDescending(record => record.CreatedAt);
                return string.IsNullOrEmpty(normalizedQuery)
                    ? orderedRecords.Take(MaximumDisplayedRecords).ToArray()
                    : orderedRecords.ToArray();
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SynchronizePendingLocalRecordsAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await Task.Run(() =>
            {
                RefreshSharedConnection();
                if (SharedRoot is not null)
                {
                    SynchronizeLocalRecords(month: null);
                }
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<OperationRecord>> LoadDateAsync(DateTime date)
    {
        await _gate.WaitAsync();
        try
        {
            return await Task.Run<IReadOnlyList<OperationRecord>>(() =>
            {
                var month = new DateTime(date.Year, date.Month, 1);
                RefreshSharedConnection();
                if (SharedRoot is not null)
                {
                    SynchronizeLocalRecords(month);
                }

                var records = new Dictionary<string, OperationRecord>(StringComparer.OrdinalIgnoreCase);
                ReadAllRecords(_localRoot, records, month);
                if (SharedRoot is not null)
                {
                    ReadAllRecords(SharedRoot, records, month);
                }

                return records.Values
                    .Where(record => record.CreatedAt.Date == date.Date)
                    .OrderByDescending(record => record.CreatedAt)
                    .ToArray();
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<OperationRecord>> LoadRangeAsync(
        DateTime startDate,
        DateTime endDate)
    {
        var start = startDate.Date < HistoryStartDate
            ? HistoryStartDate
            : startDate.Date;
        var end = endDate.Date;
        if (end < start)
        {
            return [];
        }

        await _gate.WaitAsync();
        try
        {
            return await Task.Run<IReadOnlyList<OperationRecord>>(() =>
            {
                RefreshSharedConnection();
                var records = new Dictionary<string, OperationRecord>(StringComparer.OrdinalIgnoreCase);
                for (var month = new DateTime(start.Year, start.Month, 1);
                     month <= end;
                     month = month.AddMonths(1))
                {
                    if (SharedRoot is not null)
                    {
                        SynchronizeLocalRecords(month);
                    }

                    ReadAllRecords(_localRoot, records, month);
                    if (SharedRoot is not null)
                    {
                        ReadAllRecords(SharedRoot, records, month);
                    }
                }

                var endExclusive = end.AddDays(1);
                return records.Values
                    .Where(record => record.CreatedAt >= start && record.CreatedAt < endExclusive)
                    .OrderByDescending(record => record.CreatedAt)
                    .ToArray();
            });
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<OperationRecord> SaveAsync(OperationRecord record)
    {
        var storedRecord = record with
        {
            Id = string.IsNullOrWhiteSpace(record.Id) ? Guid.NewGuid().ToString("N") : record.Id,
            ComputerName = string.IsNullOrWhiteSpace(record.ComputerName) ? Environment.MachineName : record.ComputerName,
            WindowsUser = string.IsNullOrWhiteSpace(record.WindowsUser) ? Environment.UserName : record.WindowsUser
        };

        if (storedRecord.CreatedAt.Date < HistoryStartDate)
        {
            return storedRecord;
        }

        await _gate.WaitAsync();
        try
        {
            await Task.Run(() =>
            {
                AppendRecordWithRetry(_localRoot, storedRecord);
                if (SharedRoot is not null)
                {
                    try
                    {
                        AppendRecordWithRetry(SharedRoot, storedRecord);
                    }
                    catch (IOException)
                    {
                        // A cópia local já foi gravada. A sincronização periódica tentará novamente.
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // A cópia local já foi gravada. A sincronização periódica tentará novamente.
                    }
                }
            });
        }
        finally
        {
            _gate.Release();
        }

        return storedRecord;
    }

    private void SynchronizeLocalRecords(DateTime? month)
    {
        if (SharedRoot is null)
        {
            return;
        }

        var localRecords = new Dictionary<string, OperationRecord>(StringComparer.OrdinalIgnoreCase);
        var sharedRecords = new Dictionary<string, OperationRecord>(StringComparer.OrdinalIgnoreCase);
        ReadAllRecords(_localRoot, localRecords, month);
        ReadAllRecords(SharedRoot, sharedRecords, month);

        foreach (var record in localRecords.Values.OrderBy(record => record.CreatedAt))
        {
            if (!sharedRecords.ContainsKey(record.Id))
            {
                try
                {
                    AppendRecordWithRetry(SharedRoot, record);
                }
                catch (IOException)
                {
                    break;
                }
                catch (UnauthorizedAccessException)
                {
                    break;
                }
            }
        }
    }

    private void AppendRecordWithRetry(string root, OperationRecord record)
    {
        const int maximumAttempts = 4;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                AppendRecord(root, record);
                return;
            }
            catch (IOException) when (attempt < maximumAttempts)
            {
                Thread.Sleep(150 * attempt);
            }
            catch (UnauthorizedAccessException) when (attempt < maximumAttempts)
            {
                Thread.Sleep(150 * attempt);
            }
        }
    }

    private void AppendRecord(string root, OperationRecord record)
    {
        var directory = Path.Combine(
            root,
            record.CreatedAt.ToString("yyyy", CultureInfo.InvariantCulture),
            record.CreatedAt.ToString("MM", CultureInfo.InvariantCulture));
        Directory.CreateDirectory(directory);

        var computer = SanitizeFileName(record.ComputerName);
        var fileName = $"{record.CreatedAt:yyyy-MM}_{computer}_{_deviceId[..8]}_v2.csv";
        var path = DurableStorageFile.GetWritableSegmentPath(
            Path.Combine(directory, fileName),
            hasHeader: true);
        var writeHeader = !File.Exists(path) || new FileInfo(path).Length == 0;
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        DurableStorageFile.PrepareForAppend(path);
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        using var writer = new StreamWriter(stream, encoding);
        if (writeHeader)
        {
            writer.WriteLine(string.Join(';', Header));
        }

        writer.WriteLine(string.Join(';', new[]
        {
            record.Id,
            record.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
            record.ComputerName,
            record.WindowsUser,
            record.Plate,
            record.Renavam,
            record.OperationLabel,
            record.Status.ToString(),
            NormalizeSingleLine(record.Message),
            NormalizeSingleLine(record.GovUserName)
        }.Select(EscapeCsv)));
    }

    private void ReadAllRecords(
        string root,
        IDictionary<string, OperationRecord> records,
        DateTime? month = null,
        string? normalizedVehicleQuery = null)
    {
        var searchRoot = month is null
            ? root
            : Path.Combine(
                root,
                month.Value.ToString("yyyy", CultureInfo.InvariantCulture),
                month.Value.ToString("MM", CultureInfo.InvariantCulture));
        if (!Directory.Exists(searchRoot))
        {
            return;
        }

        IEnumerable<string> files;
        try
        {
            files = DurableStorageFile.EnumerateRecoverableFiles(
                searchRoot,
                "*.csv",
                SearchOption.AllDirectories);
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        foreach (var file in files)
        {
            int? activeReadableRecords = File.Exists(file) ? 0 : null;
            int? activeDamagedRecords = null;
            var activeFailure = File.Exists(file)
                ? "O arquivo principal não contém registros válidos."
                : "O arquivo principal não foi encontrado.";
            foreach (var candidate in DurableStorageFile.EnumerateRecoveryCandidates(file))
            {
                var validLines = 0;
                var invalidLines = 0;
                var candidateIsOriginal = string.Equals(
                    candidate, file, StringComparison.OrdinalIgnoreCase);
                try
                {
                    foreach (var line in File.ReadLines(candidate, Encoding.UTF8).Skip(1))
                    {
                        if (string.IsNullOrWhiteSpace(line)) continue;
                        var fields = ParseCsvLine(line);
                        if ((fields.Count != 9 && fields.Count != Header.Length) ||
                            string.IsNullOrWhiteSpace(fields[0]) ||
                            !DateTime.TryParse(fields[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var createdAt) ||
                            !Enum.TryParse<OperationStatus>(fields[7], ignoreCase: true, out var status))
                        {
                            invalidLines++;
                            continue;
                        }

                        validLines++;
                        if (createdAt.Date < HistoryStartDate)
                        {
                            continue;
                        }

                        if (!string.IsNullOrEmpty(normalizedVehicleQuery) &&
                            !NormalizeVehicleSearch(fields[4]).Contains(normalizedVehicleQuery, StringComparison.Ordinal) &&
                            !NormalizeVehicleSearch(fields[5]).Contains(normalizedVehicleQuery, StringComparison.Ordinal))
                        {
                            continue;
                        }

                        records[fields[0]] = new OperationRecord(
                            fields[4], fields[6], createdAt, status,
                            string.IsNullOrWhiteSpace(fields[8]) ? null : fields[8],
                            fields[5], fields[0], fields[2], fields[3],
                            fields.Count > 9 ? fields[9] : string.Empty);
                    }

                    if (candidateIsOriginal)
                    {
                        activeReadableRecords = validLines;
                        activeDamagedRecords = invalidLines > 0 ? invalidLines : null;
                        if (invalidLines == 0 && (validLines > 0 || new FileInfo(candidate).Length == 0))
                        {
                            DurableStorageFile.PreserveCurrentVersion(file);
                            break;
                        }
                        activeFailure = invalidLines > 0
                            ? $"O arquivo principal contém {invalidLines:N0} linha(s) ilegível(is)."
                            : "O arquivo principal não contém registros válidos.";
                        continue;
                    }

                    if (invalidLines > 0 || validLines == 0) continue;
                    DurableStorageFile.MarkRecoveryRequired(file);
                    ReportStorageRecovery(
                        "Histórico de operações",
                        file,
                        candidate,
                        activeReadableRecords,
                        validLines,
                        activeDamagedRecords,
                        activeFailure);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (candidateIsOriginal)
                        activeFailure = "O arquivo principal não pôde ser lido: " + ex.Message;
                }
            }
        }
    }

    private static string? FindSharedRoot()
    {
        foreach (var root in FindOneDriveRoots())
        {
            var candidate = Path.Combine(root, SharedFolderName);
            if (Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }

    private static IReadOnlyList<string> FindOneDriveRoots()
    {
        var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddExistingRoot(roots, Environment.GetEnvironmentVariable("OneDriveCommercial"));
        AddExistingRoot(roots, Environment.GetEnvironmentVariable("OneDrive"));
        AddExistingRoot(roots, Environment.GetEnvironmentVariable("OneDriveConsumer"));

        try
        {
            using var accountsKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\OneDrive\Accounts");
            if (accountsKey is not null)
            {
                foreach (var accountName in accountsKey.GetSubKeyNames())
                {
                    using var accountKey = accountsKey.OpenSubKey(accountName);
                    AddExistingRoot(roots, accountKey?.GetValue("UserFolder") as string);
                }
            }
        }
        catch
        {
            // As variáveis de ambiente continuam disponíveis caso o Registro esteja bloqueado.
        }

        return roots.ToArray();
    }

    private static void AddExistingRoot(ISet<string> roots, string? path)
    {
        if (!string.IsNullOrWhiteSpace(path) && Directory.Exists(path))
        {
            roots.Add(path);
        }
    }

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

    private static string LoadOrCreateDeviceId(string appDataRoot)
    {
        Directory.CreateDirectory(appDataRoot);
        var path = Path.Combine(appDataRoot, "device-id.txt");
        try
        {
            if (File.Exists(path))
            {
                var existing = File.ReadAllText(path).Trim();
                if (Guid.TryParse(existing, out var parsed))
                {
                    return parsed.ToString("N");
                }
            }

            var created = Guid.NewGuid().ToString("N");
            File.WriteAllText(path, created, new UTF8Encoding(false));
            return created;
        }
        catch
        {
            return Guid.NewGuid().ToString("N");
        }
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = new string(value.Select(character => invalid.Contains(character) ? '_' : character).ToArray());
        return string.IsNullOrWhiteSpace(sanitized) ? "COMPUTADOR" : sanitized;
    }

    private static string NormalizeSingleLine(string? value) =>
        (value ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string NormalizeVehicleSearch(string? value) =>
        string.Concat((value ?? string.Empty).Where(char.IsLetterOrDigit)).ToUpperInvariant();

    private static string EscapeCsv(string? value)
    {
        var text = value ?? string.Empty;
        return text.IndexOfAny([';', '"', '\r', '\n']) >= 0
            ? $"\"{text.Replace("\"", "\"\"")}\""
            : text;
    }

    private static IReadOnlyList<string> ParseCsvLine(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var quoted = false;

        for (var index = 0; index < line.Length; index++)
        {
            var character = line[index];
            if (quoted && character == '"' && index + 1 < line.Length && line[index + 1] == '"')
            {
                current.Append('"');
                index++;
            }
            else if (character == '"')
            {
                quoted = !quoted;
            }
            else if (character == ';' && !quoted)
            {
                fields.Add(current.ToString());
                current.Clear();
            }
            else
            {
                current.Append(character);
            }
        }

        fields.Add(current.ToString());
        return fields;
    }
}

internal sealed record SharedDatabaseStorageInfo(
    bool IsConnected,
    string SharedPath,
    string ShareLink,
    int FileCount,
    long TotalBytes,
    int HistoryFileCount,
    long HistoryBytes,
    int ControlFileCount,
    long ControlBytes,
    int BackupFileCount,
    long BackupBytes,
    int OtherFileCount,
    long OtherBytes,
    DateTime? LatestWriteUtc,
    string? ErrorMessage);
