using System.Globalization;
using Microsoft.Data.Sqlite;
using PhantomDM.Application;
using PhantomDM.Domain;
using PhantomDM.Shared;

namespace PhantomDM.Infrastructure;

/// <summary>
/// SQLite-backed repository. Schema creation is idempotent (safe to run on
/// every startup), writes are serialized through a semaphore because segment
/// workers persist progress concurrently, and no secrets are stored.
/// </summary>
public sealed class SqliteDownloadRepository : IDownloadRepository
{
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private bool _initialized;

    public SqliteDownloadRepository(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var fullPath = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        DatabasePath = fullPath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
        }.ToString();
    }

    public string DatabasePath { get; }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (_initialized)
        {
            return;
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_initialized)
            {
                return;
            }

            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = SchemaSql;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            foreach (var (name, extensions) in CategoryClassifier.BuiltInCategories)
            {
                await using var seed = connection.CreateCommand();
                seed.CommandText = """
                    INSERT INTO Categories (Name, FolderPath, Extensions)
                    VALUES ($name, NULL, $extensions)
                    ON CONFLICT(Name) DO UPDATE SET Extensions = excluded.Extensions;
                    """;
                seed.Parameters.AddWithValue("$name", name);
                seed.Parameters.AddWithValue("$extensions", string.Join(",", extensions));
                await seed.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using var version = connection.CreateCommand();
            version.CommandText = """
                INSERT INTO Settings (Key, Value) VALUES ('schema_version', '1')
                ON CONFLICT(Key) DO NOTHING;
                """;
            await version.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            _initialized = true;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task AddDownloadAsync(
        DownloadRecord record, IReadOnlyList<DownloadSegment> segments, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await InsertDownloadAsync(connection, (SqliteTransaction)transaction, record, cancellationToken).ConfigureAwait(false);
            foreach (var segment in segments)
            {
                await InsertSegmentAsync(connection, (SqliteTransaction)transaction, segment, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task UpdateDownloadAsync(DownloadRecord record, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await UpdateDownloadRowAsync(connection, null, record, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task SaveStateAsync(
        DownloadRecord record, IReadOnlyList<DownloadSegment> segments, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            record.LastUpdatedAt = DateTimeOffset.UtcNow;
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            var sqliteTransaction = (SqliteTransaction)transaction;

            var updated = await UpdateDownloadRowAsync(connection, sqliteTransaction, record, cancellationToken)
                .ConfigureAwait(false);
            if (updated == 0)
            {
                await InsertDownloadAsync(connection, sqliteTransaction, record, cancellationToken).ConfigureAwait(false);
            }

            await using (var delete = connection.CreateCommand())
            {
                delete.Transaction = sqliteTransaction;
                delete.CommandText = "DELETE FROM DownloadSegments WHERE DownloadId = $id;";
                delete.Parameters.AddWithValue("$id", record.Id.ToString());
                await delete.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            foreach (var segment in segments)
            {
                segment.DownloadId = record.Id;
                await InsertSegmentAsync(connection, sqliteTransaction, segment, cancellationToken).ConfigureAwait(false);
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task SaveSegmentProgressAsync(DownloadSegment segment, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                UPDATE DownloadSegments
                SET DownloadedBytes = $downloaded,
                    Status = $status,
                    EndByte = $endByte,
                    LastUpdatedAt = $updated
                WHERE DownloadId = $downloadId AND SegmentIndex = $index;
                """;
            command.Parameters.AddWithValue("$downloaded", segment.DownloadedBytes);
            command.Parameters.AddWithValue("$status", (int)segment.Status);
            command.Parameters.AddWithValue("$endByte", (object?)segment.EndByte ?? DBNull.Value);
            command.Parameters.AddWithValue("$updated", FormatDate(DateTimeOffset.UtcNow));
            command.Parameters.AddWithValue("$downloadId", segment.DownloadId.ToString());
            command.Parameters.AddWithValue("$index", segment.SegmentIndex);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<DownloadRecord?> GetDownloadAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {DownloadColumns} FROM Downloads WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id.ToString());
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadDownload(reader) : null;
    }

    public async Task<IReadOnlyList<DownloadRecord>> GetAllDownloadsAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT {DownloadColumns} FROM Downloads ORDER BY CreatedAt DESC;";
        var results = new List<DownloadRecord>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadDownload(reader));
        }

        return results;
    }

    public async Task<IReadOnlyList<DownloadSegment>> GetSegmentsAsync(Guid downloadId, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, DownloadId, SegmentIndex, StartByte, EndByte, DownloadedBytes, Status, LastUpdatedAt
            FROM DownloadSegments WHERE DownloadId = $id ORDER BY SegmentIndex;
            """;
        command.Parameters.AddWithValue("$id", downloadId.ToString());
        var results = new List<DownloadSegment>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new DownloadSegment
            {
                Id = reader.GetInt64(0),
                DownloadId = Guid.Parse(reader.GetString(1)),
                SegmentIndex = reader.GetInt32(2),
                StartByte = reader.GetInt64(3),
                EndByte = reader.IsDBNull(4) ? null : reader.GetInt64(4),
                DownloadedBytes = reader.GetInt64(5),
                Status = (SegmentStatus)reader.GetInt32(6),
                LastUpdatedAt = ParseDate(reader.GetString(7)),
            });
        }

        return results;
    }

    public async Task DeleteDownloadAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "DELETE FROM Downloads WHERE Id = $id;";
            command.Parameters.AddWithValue("$id", id.ToString());
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task<IReadOnlyList<Category>> GetCategoriesAsync(CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Name, FolderPath, Extensions FROM Categories ORDER BY Name;";
        var results = new List<Category>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadCategory(reader));
        }

        return results;
    }

    public async Task<Category?> GetCategoryByNameAsync(string name, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id, Name, FolderPath, Extensions FROM Categories WHERE Name = $name;";
        command.Parameters.AddWithValue("$name", name);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadCategory(reader) : null;
    }

    public async Task<string?> GetSettingAsync(string key, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Value FROM Settings WHERE Key = $key;";
        command.Parameters.AddWithValue("$key", key);
        var value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value as string;
    }

    public async Task SetSettingAsync(string key, string value, CancellationToken cancellationToken = default)
    {
        await InitializeAsync(cancellationToken).ConfigureAwait(false);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO Settings (Key, Value) VALUES ($key, $value)
                ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
                """;
            command.Parameters.AddWithValue("$key", key);
            command.Parameters.AddWithValue("$value", value);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    // ------------------------------------------------------------------ Internals

    private const string DownloadColumns =
        "Id, FileName, OriginalUrl, FinalUrl, SourcePage, FileSize, DownloadedBytes, SavePath, " +
        "TemporaryPath, Status, CategoryId, ConnectionCount, SpeedLimit, CreatedAt, StartedAt, " +
        "CompletedAt, LastUpdatedAt, ETag, LastModified, SupportsResume, ErrorMessage, Priority, " +
        "RetryCount, ExpectedSha256, OverwriteExisting";

    private const string SchemaSql = """
        PRAGMA journal_mode = WAL;
        PRAGMA foreign_keys = ON;
        PRAGMA busy_timeout = 5000;

        CREATE TABLE IF NOT EXISTS Categories (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            Name TEXT NOT NULL UNIQUE,
            FolderPath TEXT NULL,
            Extensions TEXT NOT NULL DEFAULT ''
        );

        CREATE TABLE IF NOT EXISTS Downloads (
            Id TEXT PRIMARY KEY,
            FileName TEXT NOT NULL,
            OriginalUrl TEXT NOT NULL,
            FinalUrl TEXT NULL,
            SourcePage TEXT NULL,
            FileSize INTEGER NULL,
            DownloadedBytes INTEGER NOT NULL DEFAULT 0,
            SavePath TEXT NOT NULL,
            TemporaryPath TEXT NOT NULL,
            Status INTEGER NOT NULL,
            CategoryId INTEGER NULL REFERENCES Categories(Id),
            ConnectionCount INTEGER NOT NULL DEFAULT 8,
            SpeedLimit INTEGER NULL,
            CreatedAt TEXT NOT NULL,
            StartedAt TEXT NULL,
            CompletedAt TEXT NULL,
            LastUpdatedAt TEXT NOT NULL,
            ETag TEXT NULL,
            LastModified TEXT NULL,
            SupportsResume INTEGER NOT NULL DEFAULT 0,
            ErrorMessage TEXT NULL,
            Priority INTEGER NOT NULL DEFAULT 0,
            RetryCount INTEGER NOT NULL DEFAULT 0,
            ExpectedSha256 TEXT NULL,
            OverwriteExisting INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS DownloadSegments (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            DownloadId TEXT NOT NULL REFERENCES Downloads(Id) ON DELETE CASCADE,
            SegmentIndex INTEGER NOT NULL,
            StartByte INTEGER NOT NULL,
            EndByte INTEGER NULL,
            DownloadedBytes INTEGER NOT NULL DEFAULT 0,
            Status INTEGER NOT NULL,
            LastUpdatedAt TEXT NOT NULL,
            UNIQUE (DownloadId, SegmentIndex)
        );

        CREATE TABLE IF NOT EXISTS Settings (
            Key TEXT PRIMARY KEY,
            Value TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS DownloadHistory (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            DownloadId TEXT NOT NULL,
            Event TEXT NOT NULL,
            Detail TEXT NULL,
            CreatedAt TEXT NOT NULL
        );

        CREATE TABLE IF NOT EXISTS SchedulerTasks (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            Name TEXT NOT NULL,
            StartAt TEXT NULL,
            StopAt TEXT NULL,
            DaysOfWeek TEXT NULL,
            MaxSimultaneousDownloads INTEGER NULL,
            SpeedLimit INTEGER NULL,
            OnCompleteAction TEXT NULL,
            IsEnabled INTEGER NOT NULL DEFAULT 1
        );

        CREATE TABLE IF NOT EXISTS BrowserSettings (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            BrowserName TEXT NOT NULL UNIQUE,
            IsEnabled INTEGER NOT NULL DEFAULT 0,
            ExcludedSites TEXT NULL
        );

        CREATE INDEX IF NOT EXISTS IX_Downloads_Status ON Downloads(Status);
        CREATE INDEX IF NOT EXISTS IX_DownloadSegments_DownloadId ON DownloadSegments(DownloadId);
        """;

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000;";
        await pragma.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        return connection;
    }

    private static async Task InsertDownloadAsync(
        SqliteConnection connection, SqliteTransaction transaction, DownloadRecord record, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"""
            INSERT INTO Downloads ({DownloadColumns})
            VALUES ($id, $fileName, $originalUrl, $finalUrl, $sourcePage, $fileSize, $downloadedBytes,
                    $savePath, $temporaryPath, $status, $categoryId, $connectionCount, $speedLimit,
                    $createdAt, $startedAt, $completedAt, $lastUpdatedAt, $etag, $lastModified,
                    $supportsResume, $errorMessage, $priority, $retryCount, $expectedSha256, $overwriteExisting);
            """;
        AddDownloadParameters(command, record);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> UpdateDownloadRowAsync(
        SqliteConnection connection, SqliteTransaction? transaction, DownloadRecord record, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            UPDATE Downloads SET
                FileName = $fileName, OriginalUrl = $originalUrl, FinalUrl = $finalUrl,
                SourcePage = $sourcePage, FileSize = $fileSize, DownloadedBytes = $downloadedBytes,
                SavePath = $savePath, TemporaryPath = $temporaryPath, Status = $status,
                CategoryId = $categoryId, ConnectionCount = $connectionCount, SpeedLimit = $speedLimit,
                CreatedAt = $createdAt, StartedAt = $startedAt, CompletedAt = $completedAt,
                LastUpdatedAt = $lastUpdatedAt, ETag = $etag, LastModified = $lastModified,
                SupportsResume = $supportsResume, ErrorMessage = $errorMessage, Priority = $priority,
                RetryCount = $retryCount, ExpectedSha256 = $expectedSha256,
                OverwriteExisting = $overwriteExisting
            WHERE Id = $id;
            """;
        AddDownloadParameters(command, record);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void AddDownloadParameters(SqliteCommand command, DownloadRecord record)
    {
        command.Parameters.AddWithValue("$id", record.Id.ToString());
        command.Parameters.AddWithValue("$fileName", record.FileName);
        command.Parameters.AddWithValue("$originalUrl", record.OriginalUrl);
        command.Parameters.AddWithValue("$finalUrl", (object?)record.FinalUrl ?? DBNull.Value);
        command.Parameters.AddWithValue("$sourcePage", (object?)record.SourcePage ?? DBNull.Value);
        command.Parameters.AddWithValue("$fileSize", (object?)record.FileSize ?? DBNull.Value);
        command.Parameters.AddWithValue("$downloadedBytes", record.DownloadedBytes);
        command.Parameters.AddWithValue("$savePath", record.SavePath);
        command.Parameters.AddWithValue("$temporaryPath", record.TemporaryPath);
        command.Parameters.AddWithValue("$status", (int)record.Status);
        command.Parameters.AddWithValue("$categoryId", (object?)record.CategoryId ?? DBNull.Value);
        command.Parameters.AddWithValue("$connectionCount", record.ConnectionCount);
        command.Parameters.AddWithValue("$speedLimit", (object?)record.SpeedLimitBytesPerSecond ?? DBNull.Value);
        command.Parameters.AddWithValue("$createdAt", FormatDate(record.CreatedAt));
        command.Parameters.AddWithValue("$startedAt", record.StartedAt.HasValue ? FormatDate(record.StartedAt.Value) : DBNull.Value);
        command.Parameters.AddWithValue("$completedAt", record.CompletedAt.HasValue ? FormatDate(record.CompletedAt.Value) : DBNull.Value);
        command.Parameters.AddWithValue("$lastUpdatedAt", FormatDate(record.LastUpdatedAt));
        command.Parameters.AddWithValue("$etag", (object?)record.ETag ?? DBNull.Value);
        command.Parameters.AddWithValue("$lastModified", record.LastModified.HasValue ? FormatDate(record.LastModified.Value) : DBNull.Value);
        command.Parameters.AddWithValue("$supportsResume", record.SupportsResume ? 1 : 0);
        command.Parameters.AddWithValue("$errorMessage", (object?)record.ErrorMessage ?? DBNull.Value);
        command.Parameters.AddWithValue("$priority", record.Priority);
        command.Parameters.AddWithValue("$retryCount", record.RetryCount);
        command.Parameters.AddWithValue("$expectedSha256", (object?)record.ExpectedSha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("$overwriteExisting", record.OverwriteExisting ? 1 : 0);
    }

    private static async Task InsertSegmentAsync(
        SqliteConnection connection, SqliteTransaction transaction, DownloadSegment segment, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO DownloadSegments
                (DownloadId, SegmentIndex, StartByte, EndByte, DownloadedBytes, Status, LastUpdatedAt)
            VALUES ($downloadId, $index, $startByte, $endByte, $downloadedBytes, $status, $updated);
            SELECT last_insert_rowid();
            """;
        command.Parameters.AddWithValue("$downloadId", segment.DownloadId.ToString());
        command.Parameters.AddWithValue("$index", segment.SegmentIndex);
        command.Parameters.AddWithValue("$startByte", segment.StartByte);
        command.Parameters.AddWithValue("$endByte", (object?)segment.EndByte ?? DBNull.Value);
        command.Parameters.AddWithValue("$downloadedBytes", segment.DownloadedBytes);
        command.Parameters.AddWithValue("$status", (int)segment.Status);
        command.Parameters.AddWithValue("$updated", FormatDate(segment.LastUpdatedAt));
        var id = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (id is long rowId)
        {
            segment.Id = rowId;
        }
    }

    private static DownloadRecord ReadDownload(SqliteDataReader reader) => new()
    {
        Id = Guid.Parse(reader.GetString(0)),
        FileName = reader.GetString(1),
        OriginalUrl = reader.GetString(2),
        FinalUrl = reader.IsDBNull(3) ? null : reader.GetString(3),
        SourcePage = reader.IsDBNull(4) ? null : reader.GetString(4),
        FileSize = reader.IsDBNull(5) ? null : reader.GetInt64(5),
        DownloadedBytes = reader.GetInt64(6),
        SavePath = reader.GetString(7),
        TemporaryPath = reader.GetString(8),
        Status = (DownloadStatus)reader.GetInt32(9),
        CategoryId = reader.IsDBNull(10) ? null : reader.GetInt64(10),
        ConnectionCount = reader.GetInt32(11),
        SpeedLimitBytesPerSecond = reader.IsDBNull(12) ? null : reader.GetInt64(12),
        CreatedAt = ParseDate(reader.GetString(13)),
        StartedAt = reader.IsDBNull(14) ? null : ParseDate(reader.GetString(14)),
        CompletedAt = reader.IsDBNull(15) ? null : ParseDate(reader.GetString(15)),
        LastUpdatedAt = ParseDate(reader.GetString(16)),
        ETag = reader.IsDBNull(17) ? null : reader.GetString(17),
        LastModified = reader.IsDBNull(18) ? null : ParseDate(reader.GetString(18)),
        SupportsResume = reader.GetInt32(19) != 0,
        ErrorMessage = reader.IsDBNull(20) ? null : reader.GetString(20),
        Priority = reader.GetInt32(21),
        RetryCount = reader.GetInt32(22),
        ExpectedSha256 = reader.IsDBNull(23) ? null : reader.GetString(23),
        OverwriteExisting = reader.GetInt32(24) != 0,
    };

    private static Category ReadCategory(SqliteDataReader reader) => new()
    {
        Id = reader.GetInt64(0),
        Name = reader.GetString(1),
        FolderPath = reader.IsDBNull(2) ? null : reader.GetString(2),
        Extensions = reader.GetString(3),
    };

    private static string FormatDate(DateTimeOffset value) =>
        value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static DateTimeOffset ParseDate(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
}
