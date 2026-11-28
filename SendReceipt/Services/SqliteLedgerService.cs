using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;
using SendReceipt.Models;

namespace SendReceipt.Services;

/// <summary>
/// SQLite WAL ledger storing captured receipt history, outgoing email queue, and customer email autocomplete history.
/// </summary>
public sealed class SqliteLedgerService
{
    private readonly string _connectionString;

    static SqliteLedgerService()
    {
        SQLitePCL.Batteries_V2.Init();
    }

    public SqliteLedgerService(string? databasePath = null)
    {
        string dbPath = string.IsNullOrWhiteSpace(databasePath)
            ? AppPaths.GetDatabaseFilePath()
            : databasePath;

        string? directory = Path.GetDirectoryName(dbPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        }.ToString();
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);

        const string sql = """
            PRAGMA journal_mode=WAL;
            PRAGMA synchronous=NORMAL;
            PRAGMA busy_timeout=5000;

            CREATE TABLE IF NOT EXISTS ReceiptHistory (
                FilePath TEXT PRIMARY KEY COLLATE NOCASE,
                FileName TEXT NOT NULL,
                OrderNo TEXT NOT NULL,
                CapturedAt TEXT NOT NULL,
                AutoPrompted INTEGER NOT NULL DEFAULT 0,
                LastStatus TEXT NOT NULL DEFAULT 'NEW',
                LastRecipientEmail TEXT NOT NULL DEFAULT '',
                ArchivedPath TEXT NOT NULL DEFAULT '',
                UpdatedAt TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS EmailQueue (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ReceiptPath TEXT NOT NULL,
                ArchivedPath TEXT NOT NULL DEFAULT '',
                OrderNo TEXT NOT NULL,
                RecipientEmail TEXT NOT NULL,
                Status TEXT NOT NULL,
                AttemptCount INTEGER NOT NULL DEFAULT 0,
                LastError TEXT NOT NULL DEFAULT '',
                CreatedAt TEXT NOT NULL,
                SentAt TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS CustomerEmails (
                Email TEXT PRIMARY KEY COLLATE NOCASE,
                UseCount INTEGER NOT NULL DEFAULT 1,
                LastUsedAt TEXT NOT NULL
            );

            CREATE INDEX IF NOT EXISTS IX_EmailQueue_Status_Created
                ON EmailQueue(Status, CreatedAt);

            CREATE INDEX IF NOT EXISTS IX_ReceiptHistory_CapturedAt
                ON ReceiptHistory(CapturedAt DESC);

            CREATE INDEX IF NOT EXISTS IX_CustomerEmails_Usage
                ON CustomerEmails(UseCount DESC, LastUsedAt DESC);
            """;

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task UpsertReceiptAsync(ReceiptImageItem item, CancellationToken ct = default)
    {
        await UpsertReceiptsBatchAsync([item], ct);
    }

    public async Task UpsertReceiptsBatchAsync(IReadOnlyList<ReceiptImageItem> items, CancellationToken ct = default)
    {
        if (items.Count == 0)
        {
            return;
        }

        string now = ToIso(DateTime.Now);
        await using var connection = await OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        cmd.CommandText = """
            INSERT INTO ReceiptHistory (FilePath, FileName, OrderNo, CapturedAt, AutoPrompted, LastStatus, LastRecipientEmail, ArchivedPath, UpdatedAt)
            VALUES ($filePath, $fileName, $orderNo, $capturedAt, 0, $status, $recipient, $archived, $updatedAt)
            ON CONFLICT(FilePath) DO UPDATE SET
                FileName = excluded.FileName,
                OrderNo = excluded.OrderNo,
                CapturedAt = excluded.CapturedAt,
                UpdatedAt = excluded.UpdatedAt;
            """;

        var pFilePath = cmd.Parameters.Add("$filePath", SqliteType.Text);
        var pFileName = cmd.Parameters.Add("$fileName", SqliteType.Text);
        var pOrderNo = cmd.Parameters.Add("$orderNo", SqliteType.Text);
        var pCapturedAt = cmd.Parameters.Add("$capturedAt", SqliteType.Text);
        var pStatus = cmd.Parameters.Add("$status", SqliteType.Text);
        var pRecipient = cmd.Parameters.Add("$recipient", SqliteType.Text);
        var pArchived = cmd.Parameters.Add("$archived", SqliteType.Text);
        var pUpdatedAt = cmd.Parameters.Add("$updatedAt", SqliteType.Text);
        pUpdatedAt.Value = now;

        foreach (ReceiptImageItem item in items)
        {
            pFilePath.Value = item.FilePath;
            pFileName.Value = item.FileName;
            pOrderNo.Value = item.OrderNo;
            pCapturedAt.Value = ToIso(item.CapturedAt);
            pStatus.Value = item.Status;
            pRecipient.Value = item.LastRecipientEmail;
            pArchived.Value = item.ArchivedPath;
            await cmd.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
    }

    public async Task<bool> TryClaimAutoPromptAsync(string filePath, string orderNo, CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);

        // Deduplicate auto-popups if a reprint for the same OrderNo was already prompted.
        if (!string.IsNullOrWhiteSpace(orderNo))
        {
            await using var checkCmd = connection.CreateCommand();
            checkCmd.CommandText = """
                SELECT COUNT(1)
                FROM ReceiptHistory
                WHERE OrderNo = $orderNo AND AutoPrompted = 1;
                """;
            checkCmd.Parameters.AddWithValue("$orderNo", orderNo);
            long alreadyPrompted = Convert.ToInt64(await checkCmd.ExecuteScalarAsync(ct));
            if (alreadyPrompted > 0)
            {
                return false;
            }
        }

        await using var updateCmd = connection.CreateCommand();
        updateCmd.CommandText = """
            UPDATE ReceiptHistory
            SET AutoPrompted = 1, UpdatedAt = $updatedAt
            WHERE FilePath = $filePath AND AutoPrompted = 0;
            """;
        updateCmd.Parameters.AddWithValue("$filePath", filePath);
        updateCmd.Parameters.AddWithValue("$updatedAt", ToIso(DateTime.Now));
        return await updateCmd.ExecuteNonQueryAsync(ct) > 0;
    }

    public async Task<IReadOnlyList<ReceiptImageItem>> GetRecentReceiptsAsync(int limit = 150, CancellationToken ct = default)
    {
        var items = new List<ReceiptImageItem>();
        await using var connection = await OpenConnectionAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT FilePath, FileName, OrderNo, CapturedAt, LastStatus, LastRecipientEmail, ArchivedPath
            FROM ReceiptHistory
            ORDER BY CapturedAt DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            items.Add(new ReceiptImageItem
            {
                FilePath = reader.GetString(0),
                FileName = reader.GetString(1),
                OrderNo = reader.GetString(2),
                CapturedAt = FromIso(reader.GetString(3)),
                Status = reader.GetString(4),
                LastRecipientEmail = reader.GetString(5),
                ArchivedPath = reader.GetString(6)
            });
        }

        return items;
    }

    public async Task<long> EnqueueEmailAsync(string receiptPath, string orderNo, string recipientEmail, CancellationToken ct = default)
    {
        string now = ToIso(DateTime.Now);
        await using var connection = await OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        await using var insertCmd = connection.CreateCommand();
        insertCmd.Transaction = (SqliteTransaction)tx;
        insertCmd.CommandText = """
            INSERT INTO EmailQueue (ReceiptPath, ArchivedPath, OrderNo, RecipientEmail, Status, AttemptCount, LastError, CreatedAt, SentAt)
            VALUES ($receiptPath, '', $orderNo, $recipient, 'PENDING', 0, '', $createdAt, NULL);
            SELECT last_insert_rowid();
            """;
        insertCmd.Parameters.AddWithValue("$receiptPath", receiptPath);
        insertCmd.Parameters.AddWithValue("$orderNo", orderNo);
        insertCmd.Parameters.AddWithValue("$recipient", recipientEmail);
        insertCmd.Parameters.AddWithValue("$createdAt", now);
        long id = Convert.ToInt64(await insertCmd.ExecuteScalarAsync(ct));

        await UpdateReceiptStatusInternalAsync(connection, (SqliteTransaction)tx, receiptPath, "PENDING", recipientEmail, null, now, ct);
        await UpsertCustomerEmailInternalAsync(connection, (SqliteTransaction)tx, recipientEmail, now, ct);

        await tx.CommitAsync(ct);
        return id;
    }

    public async Task MarkEmailSentAsync(long queueId, string receiptPath, string recipientEmail, string archivedPath, CancellationToken ct = default)
    {
        string now = ToIso(DateTime.Now);
        await using var connection = await OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        await using var updateCmd = connection.CreateCommand();
        updateCmd.Transaction = (SqliteTransaction)tx;
        updateCmd.CommandText = """
            UPDATE EmailQueue
            SET Status = 'SENT',
                AttemptCount = AttemptCount + 1,
                LastError = '',
                ArchivedPath = $archivedPath,
                SentAt = $sentAt
            WHERE Id = $id;
            """;
        updateCmd.Parameters.AddWithValue("$id", queueId);
        updateCmd.Parameters.AddWithValue("$archivedPath", archivedPath);
        updateCmd.Parameters.AddWithValue("$sentAt", now);
        await updateCmd.ExecuteNonQueryAsync(ct);

        await UpdateReceiptStatusInternalAsync(connection, (SqliteTransaction)tx, receiptPath, "SENT", recipientEmail, archivedPath, now, ct);
        await tx.CommitAsync(ct);
    }

    public async Task MarkEmailAttemptFailedAsync(
        long queueId,
        string receiptPath,
        string recipientEmail,
        string errorMessage,
        int maxRetryAttempts,
        CancellationToken ct = default)
    {
        string now = ToIso(DateTime.Now);
        await using var connection = await OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        await using var updateCmd = connection.CreateCommand();
        updateCmd.Transaction = (SqliteTransaction)tx;
        updateCmd.CommandText = """
            UPDATE EmailQueue
            SET AttemptCount = AttemptCount + 1,
                Status = CASE WHEN AttemptCount + 1 >= $maxAttempts THEN 'FAILED' ELSE 'PENDING' END,
                LastError = $error
            WHERE Id = $id;
            """;
        updateCmd.Parameters.AddWithValue("$id", queueId);
        updateCmd.Parameters.AddWithValue("$maxAttempts", Math.Max(1, maxRetryAttempts));
        updateCmd.Parameters.AddWithValue("$error", errorMessage);
        await updateCmd.ExecuteNonQueryAsync(ct);

        await UpdateReceiptStatusInternalAsync(connection, (SqliteTransaction)tx, receiptPath, "FAILED", recipientEmail, null, now, ct);
        await tx.CommitAsync(ct);
    }

    public async Task RequeueEmailAsync(long queueId, string receiptPath, string recipientEmail, CancellationToken ct = default)
    {
        string now = ToIso(DateTime.Now);
        await using var connection = await OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = (SqliteTransaction)tx;
        cmd.CommandText = """
            UPDATE EmailQueue
            SET Status = 'PENDING', AttemptCount = 0, LastError = ''
            WHERE Id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", queueId);
        await cmd.ExecuteNonQueryAsync(ct);

        await UpdateReceiptStatusInternalAsync(connection, (SqliteTransaction)tx, receiptPath, "PENDING", recipientEmail, null, now, ct);
        await tx.CommitAsync(ct);
    }

    public async Task<IReadOnlyList<EmailDispatchRecord>> GetPendingEmailsAsync(CancellationToken ct = default)
    {
        return await QueryDispatchRecordsAsync("WHERE Status = 'PENDING'", 200, ct);
    }

    public async Task<IReadOnlyList<EmailDispatchRecord>> GetDispatchHistoryAsync(string? statusFilter = null, int limit = 250, CancellationToken ct = default)
    {
        string where = statusFilter?.ToUpperInvariant() switch
        {
            "SENT" => "WHERE Status = 'SENT'",
            "PENDING_OR_FAILED" => "WHERE Status IN ('PENDING', 'FAILED')",
            _ => string.Empty
        };

        return await QueryDispatchRecordsAsync(where, limit, ct);
    }

    public async Task<int> GetPendingCountAsync(CancellationToken ct = default)
    {
        await using var connection = await OpenConnectionAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM EmailQueue WHERE Status IN ('PENDING', 'FAILED');";
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct));
    }

    public async Task<IReadOnlyList<string>> SearchCustomerEmailsAsync(string? query, int limit = 8, CancellationToken ct = default)
    {
        var results = new List<string>();
        await using var connection = await OpenConnectionAsync(ct);
        await using var cmd = connection.CreateCommand();

        string trimmed = (query ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            cmd.CommandText = """
                SELECT Email
                FROM CustomerEmails
                ORDER BY LastUsedAt DESC, UseCount DESC
                LIMIT $limit;
                """;
        }
        else
        {
            cmd.CommandText = """
                SELECT Email
                FROM CustomerEmails
                WHERE Email LIKE $pattern
                ORDER BY
                    CASE WHEN Email LIKE $prefix THEN 0 ELSE 1 END,
                    UseCount DESC,
                    LastUsedAt DESC
                LIMIT $limit;
                """;
            cmd.Parameters.AddWithValue("$pattern", $"%{trimmed}%");
            cmd.Parameters.AddWithValue("$prefix", $"{trimmed}%");
        }

        cmd.Parameters.AddWithValue("$limit", limit);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(reader.GetString(0));
        }

        return results;
    }

    private async Task<IReadOnlyList<EmailDispatchRecord>> QueryDispatchRecordsAsync(string whereClause, int limit, CancellationToken ct)
    {
        var list = new List<EmailDispatchRecord>();
        await using var connection = await OpenConnectionAsync(ct);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT Id, ReceiptPath, ArchivedPath, OrderNo, RecipientEmail, Status, AttemptCount, LastError, CreatedAt, SentAt
            FROM EmailQueue
            {whereClause}
            ORDER BY Id DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(new EmailDispatchRecord
            {
                Id = reader.GetInt64(0),
                ReceiptPath = reader.GetString(1),
                ArchivedPath = reader.GetString(2),
                OrderNo = reader.GetString(3),
                RecipientEmail = reader.GetString(4),
                Status = reader.GetString(5),
                AttemptCount = reader.GetInt32(6),
                LastError = reader.GetString(7),
                CreatedAt = FromIso(reader.GetString(8)),
                SentAt = reader.IsDBNull(9) ? null : FromIso(reader.GetString(9))
            });
        }

        return list;
    }

    private static async Task UpdateReceiptStatusInternalAsync(
        SqliteConnection connection,
        SqliteTransaction tx,
        string filePath,
        string status,
        string recipientEmail,
        string? archivedPath,
        string updatedAt,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE ReceiptHistory
            SET LastStatus = $status,
                LastRecipientEmail = $recipient,
                ArchivedPath = COALESCE($archived, ArchivedPath),
                AutoPrompted = 1,
                UpdatedAt = $updatedAt
            WHERE FilePath = $filePath;
            """;
        cmd.Parameters.AddWithValue("$status", status);
        cmd.Parameters.AddWithValue("$recipient", recipientEmail);
        cmd.Parameters.AddWithValue("$archived", (object?)archivedPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$updatedAt", updatedAt);
        cmd.Parameters.AddWithValue("$filePath", filePath);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task UpsertCustomerEmailInternalAsync(
        SqliteConnection connection,
        SqliteTransaction tx,
        string email,
        string now,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO CustomerEmails (Email, UseCount, LastUsedAt)
            VALUES ($email, 1, $now)
            ON CONFLICT(Email) DO UPDATE SET
                UseCount = CustomerEmails.UseCount + 1,
                LastUsedAt = excluded.LastUsedAt;
            """;
        cmd.Parameters.AddWithValue("$email", email.Trim());
        cmd.Parameters.AddWithValue("$now", now);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct);
        await using var pragma = connection.CreateCommand();
        pragma.CommandText = "PRAGMA busy_timeout=5000;";
        await pragma.ExecuteNonQueryAsync(ct);
        return connection;
    }

    private static string ToIso(DateTime dt) => dt.ToString("O", CultureInfo.InvariantCulture);

    private static DateTime FromIso(string iso)
    {
        return DateTime.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime parsed)
            ? parsed
            : DateTime.Now;
    }
}
