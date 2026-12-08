using System.Text.Json;
using DownloadDude.Core.Models;
using Microsoft.Data.Sqlite;

namespace DownloadDude.Core.Storage;

public sealed class DownloadRepository : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private readonly string _connectionString;
    private readonly SemaphoreSlim _dbLock = new(1, 1);

    public DownloadRepository(string dbPath)
    {
        var dir = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared
        }.ToString();

        InitializeSchema();
    }

    private void InitializeSchema()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;

            CREATE TABLE IF NOT EXISTS downloads (
                id TEXT PRIMARY KEY,
                payload TEXT NOT NULL,
                created_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }

    public async Task<List<DownloadItem>> LoadAllDownloadsAsync(CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var items = new List<DownloadItem>();
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload FROM downloads ORDER BY created_at DESC;";
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var json = reader.GetString(0);
                var item = JsonSerializer.Deserialize<DownloadItem>(json, JsonOptions);
                if (item is not null)
                {
                    // Any active/probing download from a previous crashed session becomes Paused
                    if (item.Status is DownloadStatus.Downloading or DownloadStatus.Probing or DownloadStatus.Merging)
                    {
                        item.Status = DownloadStatus.Paused;
                        item.SpeedBytesPerSec = 0;
                        item.EtaSeconds = null;
                    }
                    items.Add(item);
                }
            }
            return items;
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task UpsertDownloadAsync(DownloadItem item, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(item, JsonOptions);
        await _dbLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO downloads (id, payload, created_at)
                VALUES ($id, $payload, $created)
                ON CONFLICT(id) DO UPDATE SET payload = excluded.payload;
                """;
            cmd.Parameters.AddWithValue("$id", item.Id);
            cmd.Parameters.AddWithValue("$payload", json);
            cmd.Parameters.AddWithValue("$created", item.CreatedAtUtc.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task DeleteDownloadAsync(string id, CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM downloads WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<AppSettings> LoadSettingsAsync(CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM settings WHERE key = 'app_settings';";
            var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            if (!string.IsNullOrWhiteSpace(result))
            {
                return JsonSerializer.Deserialize<AppSettings>(result, JsonOptions) ?? new AppSettings();
            }
            return new AppSettings();
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task SaveSettingsAsync(AppSettings settings, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(settings, JsonOptions);
        await _dbLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO settings (key, value)
                VALUES ('app_settings', $val)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            cmd.Parameters.AddWithValue("$val", json);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task<List<DownloadQueue>> LoadQueuesAsync(CancellationToken ct = default)
    {
        await _dbLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT value FROM settings WHERE key = 'download_queues';";
            var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            if (!string.IsNullOrWhiteSpace(result))
            {
                var loaded = JsonSerializer.Deserialize<List<DownloadQueue>>(result, JsonOptions);
                if (loaded is { Count: > 0 })
                    return loaded;
            }
            return CreateDefaultQueues();
        }
        finally
        {
            _dbLock.Release();
        }
    }

    public async Task SaveQueuesAsync(IEnumerable<DownloadQueue> queues, CancellationToken ct = default)
    {
        var json = JsonSerializer.Serialize(queues, JsonOptions);
        await _dbLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var conn = new SqliteConnection(_connectionString);
            await conn.OpenAsync(ct).ConfigureAwait(false);

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO settings (key, value)
                VALUES ('download_queues', $val)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value;
                """;
            cmd.Parameters.AddWithValue("$val", json);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _dbLock.Release();
        }
    }

    private static List<DownloadQueue> CreateDefaultQueues() =>
    [
        new DownloadQueue
        {
            Id = "main",
            Name = "Main Queue",
            MaxConcurrentDownloads = 3,
            IsRunning = true,
            IsDefault = true
        },
        new DownloadQueue
        {
            Id = "batch",
            Name = "Batch Queue",
            MaxConcurrentDownloads = 2,
            IsRunning = false,
            ScheduleEnabled = false,
            StartTimeLocal = "01:00",
            StopTimeLocal = "07:00",
            IsDefault = false
        }
    ];

    public void Dispose() => _dbLock.Dispose();
}
