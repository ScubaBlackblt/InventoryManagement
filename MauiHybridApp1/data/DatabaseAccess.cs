namespace InventoryManagment.Data;

using Microsoft.Data.Sqlite;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

public class InventoryItem
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int? ParentId { get; set; }
    public List<InventoryItem> Children { get; set; } = new();
    public List<CustomField> Fields { get; set; } = new();
    public List<InventoryNotification> Notification { get; set; } = new();
    public List<InventoryFile> Files { get; set; } = new();
}

public class CustomField
{
    public int Id { get; set; }
    public int ItemId { get; set; }
    public string Field { get; set; } = "";
    public string Value { get; set; } = "";
}

public class InventoryNotification
{
    public int Id { get; set; }
    public int ItemId { get; set; }
    public string Notification { get; set; } = "";
    public string Date { get; set; } = "";
}

public class InventoryFile
{
    public int Id { get; set; }
    public int ItemId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";

    // GetFiles returns metadata only. Use GetFile to retrieve the actual bytes.
    public byte[] Data { get; set; } = Array.Empty<byte>();
}

public class InventoryDatabase
{
    private readonly string _connectionString;
    public readonly string _databasePath;
    private readonly string _backupPath;

    public InventoryDatabase(string databasePath)
    {
        _databasePath = Path.GetFullPath(databasePath);
        _backupPath = Path.Combine(
            Path.GetDirectoryName(_databasePath)!,
            Path.GetFileNameWithoutExtension(_databasePath) + "_Backup.db");

        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            ForeignKeys = true
        }.ToString();

        // Check the existing primary BEFORE running migrations/backfilling
        // checksums. Otherwise, a missing checksum could be regenerated from
        // damaged data and incorrectly make that data appear valid.
        if (File.Exists(_backupPath))
        {
            try
            {
                VerifyDatabaseIntegrity();
            }
            catch
            {
                if (!RestoreBackup())
                    throw new InvalidDataException(
                        "The primary database is invalid and no usable backup was found.");
            }
        }

        // For a brand-new database (or an older schema), initialize/migrate it.
        InitializeDatabase();

        // Establish the first recovery point after initialization.
        if (!File.Exists(_backupPath))
            CreateBackup();
    }

    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    // SHA-256 is calculated over a JSON representation of the row's values.
    // Include the primary key and every data column so changes to any of them
    // are detected.
    private static string GenerateChecksum(params object?[] values)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(values);
        byte[] hash = SHA256.HashData(data);
        return Convert.ToHexString(hash);
    }

    private static void VerifyChecksum(string storedChecksum, string calculatedChecksum)
    {
        byte[] stored;
        byte[] calculated;

        try
        {
            stored = Convert.FromHexString(storedChecksum);
            calculated = Convert.FromHexString(calculatedChecksum);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException(
                "Data integrity check failed: the stored checksum is invalid.", ex);
        }

        if (stored.Length != calculated.Length ||
            !CryptographicOperations.FixedTimeEquals(stored, calculated))
        {
            throw new InvalidDataException(
                "Data integrity check failed. A database record may have been modified or corrupted.");
        }
    }

    private void InitializeDatabase()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            CREATE TABLE IF NOT EXISTS Items (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL,
                ParentId INTEGER NULL,
                Checksum TEXT,
                FOREIGN KEY (ParentId)
                    REFERENCES Items(Id)
                    ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS CustomFields (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ItemId INTEGER NOT NULL,
                Field TEXT NOT NULL,
                Value TEXT NOT NULL DEFAULT '',
                Checksum TEXT,
                FOREIGN KEY (ItemId)
                    REFERENCES Items(Id)
                    ON DELETE CASCADE,
                UNIQUE (ItemId, Field)
            );

            CREATE TABLE IF NOT EXISTS Notifications (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ItemId INTEGER NOT NULL,
                Notification TEXT NOT NULL,
                Date TEXT NOT NULL,
                Checksum TEXT,
                FOREIGN KEY (ItemId)
                    REFERENCES Items(Id)
                    ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS InventoryFiles (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ItemId INTEGER NOT NULL,
                FileName TEXT NOT NULL,
                ContentType TEXT NOT NULL DEFAULT 'application/octet-stream',
                FileData BLOB NOT NULL,
                Checksum TEXT,
                FOREIGN KEY (ItemId)
                    REFERENCES Items(Id)
                    ON DELETE CASCADE
            );
            """;

        command.ExecuteNonQuery();

        EnsureChecksumColumns(connection);
        BackfillMissingChecksums(connection);
    }

    // CREATE TABLE IF NOT EXISTS does not add columns to existing tables.
    private static void EnsureChecksumColumns(SqliteConnection connection)
    {
        EnsureChecksumColumn(connection, "Items");
        EnsureChecksumColumn(connection, "CustomFields");
        EnsureChecksumColumn(connection, "Notifications");
        EnsureChecksumColumn(connection, "InventoryFiles");
    }

    private static void EnsureChecksumColumn(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table});";

        bool hasChecksum = false;

        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (reader.GetString(1).Equals("Checksum", StringComparison.OrdinalIgnoreCase))
                {
                    hasChecksum = true;
                    break;
                }
            }
        }

        if (!hasChecksum)
        {
            using var alterCommand = connection.CreateCommand();
            alterCommand.CommandText = $"ALTER TABLE {table} ADD COLUMN Checksum TEXT;";
            alterCommand.ExecuteNonQuery();
        }
    }

    // Backfill one missing checksum at a time so a large database is not
    // loaded into memory. Existing non-null checksums are never overwritten.
    private static void BackfillMissingChecksums(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();

        while (true)
        {
            int id;
            string name;
            int? parentId;

            using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT Id, Name, ParentId
                    FROM Items
                    WHERE Checksum IS NULL OR Checksum = ''
                    LIMIT 1;
                    """;

                using var reader = select.ExecuteReader();
                if (!reader.Read())
                    break;

                id = reader.GetInt32(0);
                name = reader.GetString(1);
                parentId = reader.IsDBNull(2) ? null : reader.GetInt32(2);
            }

            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE Items SET Checksum = $checksum WHERE Id = $id;";
            update.Parameters.AddWithValue("$checksum", GenerateChecksum(id, name, parentId));
            update.Parameters.AddWithValue("$id", id);
            update.ExecuteNonQuery();
        }

        while (true)
        {
            int id, itemId;
            string field, value;

            using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT Id, ItemId, Field, Value
                    FROM CustomFields
                    WHERE Checksum IS NULL OR Checksum = ''
                    LIMIT 1;
                    """;

                using var reader = select.ExecuteReader();
                if (!reader.Read())
                    break;

                id = reader.GetInt32(0);
                itemId = reader.GetInt32(1);
                field = reader.GetString(2);
                value = reader.GetString(3);
            }

            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE CustomFields SET Checksum = $checksum WHERE Id = $id;";
            update.Parameters.AddWithValue("$checksum", GenerateChecksum(id, itemId, field, value));
            update.Parameters.AddWithValue("$id", id);
            update.ExecuteNonQuery();
        }

        while (true)
        {
            int id, itemId;
            string notification, date;

            using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT Id, ItemId, Notification, Date
                    FROM Notifications
                    WHERE Checksum IS NULL OR Checksum = ''
                    LIMIT 1;
                    """;

                using var reader = select.ExecuteReader();
                if (!reader.Read())
                    break;

                id = reader.GetInt32(0);
                itemId = reader.GetInt32(1);
                notification = reader.GetString(2);
                date = reader.GetString(3);
            }

            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE Notifications SET Checksum = $checksum WHERE Id = $id;";
            update.Parameters.AddWithValue("$checksum", GenerateChecksum(id, itemId, notification, date));
            update.Parameters.AddWithValue("$id", id);
            update.ExecuteNonQuery();
        }

        // Existing files are migrated with a checksum based on their complete
        // metadata and contents. Existing non-empty checksums are never replaced.
        while (true)
        {
            int id, itemId;
            string fileName, contentType;
            byte[] fileData;

            using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT Id, ItemId, FileName, ContentType, FileData
                    FROM InventoryFiles
                    WHERE Checksum IS NULL OR Checksum = ''
                    LIMIT 1;
                    """;

                using var reader = select.ExecuteReader();
                if (!reader.Read())
                    break;

                id = reader.GetInt32(0);
                itemId = reader.GetInt32(1);
                fileName = reader.GetString(2);
                contentType = reader.GetString(3);
                fileData = (byte[])reader["FileData"];
            }

            using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = "UPDATE InventoryFiles SET Checksum = $checksum WHERE Id = $id;";
            update.Parameters.AddWithValue("$checksum",
                GenerateChecksum(id, itemId, fileName, contentType, fileData));
            update.Parameters.AddWithValue("$id", id);
            update.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    public int AddItem(string name, int? parentId = null)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        int id;

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO Items (Name, ParentId, Checksum)
                VALUES ($name, $parentId, '');
                SELECT last_insert_rowid();
                """;
            command.Parameters.AddWithValue("$name", name);
            command.Parameters.AddWithValue("$parentId", (object?)parentId ?? DBNull.Value);
            id = Convert.ToInt32(command.ExecuteScalar());
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE Items
                SET Checksum = $checksum
                WHERE Id = $id;
                """;
            command.Parameters.AddWithValue("$checksum", GenerateChecksum(id, name, parentId));
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
        CreateBackup();
        return id;
    }

    public InventoryItem? GetItem(int id)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, Name, ParentId, Checksum
            FROM Items
            WHERE Id = $id;
            """;
        command.Parameters.AddWithValue("$id", id);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        int itemId = reader.GetInt32(0);
        string name = reader.GetString(1);
        int? parentId = reader.IsDBNull(2) ? null : reader.GetInt32(2);
        string storedChecksum = reader.IsDBNull(3) ? "" : reader.GetString(3);

        VerifyChecksum(storedChecksum, GenerateChecksum(itemId, name, parentId));

        return new InventoryItem
        {
            Id = itemId,
            Name = name,
            ParentId = parentId
        };
    }

    public List<InventoryItem> GetAllItems()
    {
        var items = new List<InventoryItem>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, Name, ParentId, Checksum
            FROM Items
            ORDER BY Id;
            """;

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            int id = reader.GetInt32(0);
            string name = reader.GetString(1);
            int? parentId = reader.IsDBNull(2) ? null : reader.GetInt32(2);
            string storedChecksum = reader.IsDBNull(3) ? "" : reader.GetString(3);

            VerifyChecksum(storedChecksum, GenerateChecksum(id, name, parentId));

            items.Add(new InventoryItem
            {
                Id = id,
                Name = name,
                ParentId = parentId
            });
        }

        return items;
    }

    public bool UpdateItemName(int id, string name)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        int? parentId;

        using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT ParentId FROM Items WHERE Id = $id;";
            select.Parameters.AddWithValue("$id", id);

            object? result = select.ExecuteScalar();
            if (result == null)
                return false;

            parentId = result == DBNull.Value ? null : Convert.ToInt32(result);
        }

        using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = """
            UPDATE Items
            SET Name = $name, Checksum = $checksum
            WHERE Id = $id;
            """;
        update.Parameters.AddWithValue("$id", id);
        update.Parameters.AddWithValue("$name", name);
        update.Parameters.AddWithValue("$checksum", GenerateChecksum(id, name, parentId));

        bool changed = update.ExecuteNonQuery() > 0;
        transaction.Commit();
        if (changed) CreateBackup();
        return changed;
    }

    public bool DeleteItem(int id)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Items WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id);
        bool changed = command.ExecuteNonQuery() > 0;
        if (changed) CreateBackup();
        return changed;
    }

    public int AddCustomField(int itemId, string field, string value)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        int id;

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO CustomFields (ItemId, Field, Value, Checksum)
                VALUES ($itemId, $field, $value, '');
                SELECT last_insert_rowid();
                """;
            command.Parameters.AddWithValue("$itemId", itemId);
            command.Parameters.AddWithValue("$field", field);
            command.Parameters.AddWithValue("$value", value);
            id = Convert.ToInt32(command.ExecuteScalar());
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "UPDATE CustomFields SET Checksum = $checksum WHERE Id = $id;";
            command.Parameters.AddWithValue("$checksum", GenerateChecksum(id, itemId, field, value));
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
        CreateBackup();
        return id;
    }

    public List<CustomField> GetCustomFields(int itemId)
    {
        var fields = new List<CustomField>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, ItemId, Field, Value, Checksum
            FROM CustomFields
            WHERE ItemId = $itemId
            ORDER BY Id;
            """;
        command.Parameters.AddWithValue("$itemId", itemId);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            int id = reader.GetInt32(0);
            int ownerId = reader.GetInt32(1);
            string field = reader.GetString(2);
            string value = reader.GetString(3);
            string storedChecksum = reader.IsDBNull(4) ? "" : reader.GetString(4);

            VerifyChecksum(storedChecksum, GenerateChecksum(id, ownerId, field, value));

            fields.Add(new CustomField
            {
                Id = id,
                ItemId = ownerId,
                Field = field,
                Value = value
            });
        }

        return fields;
    }

    public bool UpdateCustomField(int itemId, int fieldId, string field, string value)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            UPDATE CustomFields
            SET Field = $field, Value = $value, Checksum = $checksum
            WHERE Id = $fieldId AND ItemId = $itemId;
            """;
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$fieldId", fieldId);
        command.Parameters.AddWithValue("$field", field);
        command.Parameters.AddWithValue("$value", value);
        command.Parameters.AddWithValue("$checksum",
            GenerateChecksum(fieldId, itemId, field, value));

        bool changed = command.ExecuteNonQuery() > 0;
        if (changed) CreateBackup();
        return changed;
    }

    public bool DeleteCustomField(int itemId, int fieldId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM CustomFields
            WHERE Id = $fieldId AND ItemId = $itemId;
            """;
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$fieldId", fieldId);
        bool changed = command.ExecuteNonQuery() > 0;
        if (changed) CreateBackup();
        return changed;
    }

    public int AddNotification(int itemId, string notification, string date)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        int id;

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO Notifications (ItemId, Notification, Date, Checksum)
                VALUES ($itemId, $notification, $date, '');
                SELECT last_insert_rowid();
                """;
            command.Parameters.AddWithValue("$itemId", itemId);
            command.Parameters.AddWithValue("$notification", notification);
            command.Parameters.AddWithValue("$date", date);
            id = Convert.ToInt32(command.ExecuteScalar());
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "UPDATE Notifications SET Checksum = $checksum WHERE Id = $id;";
            command.Parameters.AddWithValue("$checksum",
                GenerateChecksum(id, itemId, notification, date));
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
        CreateBackup();
        return id;
    }

    public List<InventoryNotification> GetNotifications(int itemId)
    {
        var notifications = new List<InventoryNotification>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, ItemId, Notification, Date, Checksum
            FROM Notifications
            WHERE ItemId = $itemId
            ORDER BY Date;
            """;
        command.Parameters.AddWithValue("$itemId", itemId);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            int id = reader.GetInt32(0);
            int ownerId = reader.GetInt32(1);
            string notification = reader.GetString(2);
            string date = reader.GetString(3);
            string storedChecksum = reader.IsDBNull(4) ? "" : reader.GetString(4);

            VerifyChecksum(storedChecksum,
                GenerateChecksum(id, ownerId, notification, date));

            notifications.Add(new InventoryNotification
            {
                Id = id,
                ItemId = ownerId,
                Notification = notification,
                Date = date
            });
        }

        return notifications;
    }

    public List<InventoryNotification> GetAllNotifications()
    {
        var notifications = new List<InventoryNotification>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, ItemId, Notification, Date, Checksum
            FROM Notifications
            ORDER BY Date;
            """;

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            int id = reader.GetInt32(0);
            int ownerId = reader.GetInt32(1);
            string notification = reader.GetString(2);
            string date = reader.GetString(3);
            string storedChecksum = reader.IsDBNull(4) ? "" : reader.GetString(4);

            VerifyChecksum(storedChecksum,
                GenerateChecksum(id, ownerId, notification, date));

            notifications.Add(new InventoryNotification
            {
                Id = id,
                ItemId = ownerId,
                Notification = notification,
                Date = date
            });
        }

        return notifications;
    }

    public bool UpdateNotification(
        int itemId, int notificationId, string notification, string date)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            UPDATE Notifications
            SET Notification = $notification, Date = $date, Checksum = $checksum
            WHERE Id = $notificationId AND ItemId = $itemId;
            """;
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$notificationId", notificationId);
        command.Parameters.AddWithValue("$notification", notification);
        command.Parameters.AddWithValue("$date", date);
        command.Parameters.AddWithValue("$checksum",
            GenerateChecksum(notificationId, itemId, notification, date));

        bool changed = command.ExecuteNonQuery() > 0;
        if (changed) CreateBackup();
        return changed;
    }

    public bool DeleteNotification(int notificationId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM Notifications
            WHERE Id = $notificationId;
            """;
        command.Parameters.AddWithValue("$notificationId", notificationId);
        bool changed = command.ExecuteNonQuery() > 0;
        if (changed) CreateBackup();
        return changed;
    }

    /// <summary>
    /// Stores a file's complete contents in SQLite and associates it with an item.
    /// The content type is optional; unknown file types use application/octet-stream.
    /// </summary>
    public int AddFile(
        int itemId,
        string fileName,
        byte[] fileData,
        string contentType = "application/octet-stream")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(fileData);

        if (string.IsNullOrWhiteSpace(contentType))
            contentType = "application/octet-stream";

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        int id;

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                INSERT INTO InventoryFiles
                    (ItemId, FileName, ContentType, FileData, Checksum)
                VALUES
                    ($itemId, $fileName, $contentType, $fileData, '');
                SELECT last_insert_rowid();
                """;

            command.Parameters.AddWithValue("$itemId", itemId);
            command.Parameters.AddWithValue("$fileName", fileName);
            command.Parameters.AddWithValue("$contentType", contentType);
            command.Parameters.Add("$fileData", SqliteType.Blob).Value = fileData;

            id = Convert.ToInt32(command.ExecuteScalar());
        }

        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                UPDATE InventoryFiles
                SET Checksum = $checksum
                WHERE Id = $id;
                """;
            command.Parameters.AddWithValue("$checksum",
                GenerateChecksum(id, itemId, fileName, contentType, fileData));
            command.Parameters.AddWithValue("$id", id);
            command.ExecuteNonQuery();
        }

        transaction.Commit();
        CreateBackup();
        return id;
    }

    /// <summary>
    /// Adds a file from a path. The file is copied into the database;
    /// the original file can subsequently be moved or deleted.
    /// </summary>
    public int AddFile(int itemId, string filePath, string? contentType = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        string fullPath = Path.GetFullPath(filePath);
        string fileName = Path.GetFileName(fullPath);
        byte[] data = File.ReadAllBytes(fullPath);

        if (string.IsNullOrWhiteSpace(contentType))
            contentType = GetContentTypeFromExtension(Path.GetExtension(fileName));

        return AddFile(itemId, fileName, data, contentType);
    }

    /// <summary>
    /// Returns file metadata for an item without returning file contents.
    /// Each file's checksum is still verified against its stored contents.
    /// Use GetFile(itemId, fileId) to retrieve a file's bytes.
    /// </summary>
    public List<InventoryFile> GetFiles(int itemId)
    {
        var files = new List<InventoryFile>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, ItemId, FileName, ContentType, FileData, Checksum
            FROM InventoryFiles
            WHERE ItemId = $itemId
            ORDER BY Id;
            """;
        command.Parameters.AddWithValue("$itemId", itemId);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            int id = reader.GetInt32(0);
            int ownerId = reader.GetInt32(1);
            string fileName = reader.GetString(2);
            string contentType = reader.GetString(3);
            byte[] fileData = (byte[])reader["FileData"];
            string storedChecksum = reader.IsDBNull(5) ? "" : reader.GetString(5);

            VerifyChecksum(storedChecksum,
                GenerateChecksum(id, ownerId, fileName, contentType, fileData));

            files.Add(new InventoryFile
            {
                Id = id,
                ItemId = ownerId,
                FileName = fileName,
                ContentType = contentType
            });
        }

        return files;
    }

    /// <summary>
    /// Retrieves one file, including its contents, after verifying its checksum.
    /// Returns null if the file does not belong to the specified item or does not exist.
    /// </summary>
    public InventoryFile? GetFile(int fileId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, ItemId, FileName, ContentType, FileData, Checksum
            FROM InventoryFiles
            WHERE Id = $fileId;
            """;
        command.Parameters.AddWithValue("$fileId", fileId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        int id = reader.GetInt32(0);
        int ownerId = reader.GetInt32(1);
        string fileName = reader.GetString(2);
        string contentType = reader.GetString(3);
        byte[] fileData = (byte[])reader["FileData"];
        string storedChecksum = reader.IsDBNull(5) ? "" : reader.GetString(5);

        VerifyChecksum(storedChecksum,
            GenerateChecksum(id, ownerId, fileName, contentType, fileData));

        return new InventoryFile
        {
            Id = id,
            ItemId = ownerId,
            FileName = fileName,
            ContentType = contentType,
            Data = fileData
        };
    }

    public bool DeleteFile(int fileId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            DELETE FROM InventoryFiles
            WHERE Id = $fileId;
            """;
        command.Parameters.AddWithValue("$fileId", fileId);

        bool changed = command.ExecuteNonQuery() > 0;
        if (changed)
            CreateBackup();

        return changed;
    }

    private static string GetContentTypeFromExtension(string extension)
    {
        return extension.ToLowerInvariant() switch
        {
            ".pdf" => "application/pdf",
            ".txt" => "text/plain",
            ".csv" => "text/csv",
            ".json" => "application/json",
            ".xml" => "application/xml",
            ".zip" => "application/zip",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".gif" => "image/gif",
            ".bmp" => "image/bmp",
            ".webp" => "image/webp",
            ".doc" => "application/msword",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xls" => "application/vnd.ms-excel",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".ppt" => "application/vnd.ms-powerpoint",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            _ => "application/octet-stream"
        };
    }

    // Returns only immediate children. Their fields, notifications, files, and
    // descendants are not loaded.
    public List<InventoryItem> GetChildren(int parentId)
    {
        var children = new List<InventoryItem>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, Name, ParentId, Checksum
            FROM Items
            WHERE ParentId = $parentId
            ORDER BY Id;
            """;
        command.Parameters.AddWithValue("$parentId", parentId);

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            int id = reader.GetInt32(0);
            string name = reader.GetString(1);
            int? childParentId = reader.IsDBNull(2) ? null : reader.GetInt32(2);
            string storedChecksum = reader.IsDBNull(3) ? "" : reader.GetString(3);

            VerifyChecksum(storedChecksum,
                GenerateChecksum(id, name, childParentId));

            children.Add(new InventoryItem
            {
                Id = id,
                Name = name,
                ParentId = childParentId
            });
        }

        return children;
    }

    // Populates only this item's fields, notifications, and file metadata.
    // Children are intentionally not fetched; call GetChildren(item.Id) when needed.
    public void PopulateItem(InventoryItem item)
    {
        item.Fields = GetCustomFields(item.Id);
        item.Notification = GetNotifications(item.Id);
        item.Files = GetFiles(item.Id);
    }

    // Returns root items only. No descendants or details are loaded.
    public List<InventoryItem> GetAllSystems()
    {
        var systems = new List<InventoryItem>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, Name, ParentId, Checksum
            FROM Items
            WHERE ParentId IS NULL
            ORDER BY Id;
            """;

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            int id = reader.GetInt32(0);
            string name = reader.GetString(1);
            int? parentId = reader.IsDBNull(2) ? null : reader.GetInt32(2);
            string storedChecksum = reader.IsDBNull(3) ? "" : reader.GetString(3);

            VerifyChecksum(storedChecksum, GenerateChecksum(id, name, parentId));

            systems.Add(new InventoryItem
            {
                Id = id,
                Name = name,
                ParentId = parentId
            });
        }

        return systems;
    }

    // Checks SQLite's internal structure and every row checksum.
    // This overload is also used to validate a backup before trusting it.
    public bool VerifyDatabaseIntegrity()
    {
        using var connection = OpenConnection();
        return VerifyDatabaseIntegrity(connection);
    }

    private static bool VerifyDatabaseIntegrity(SqliteConnection connection)
    {
        using (var integrityCommand = connection.CreateCommand())
        {
            integrityCommand.CommandText = "PRAGMA integrity_check;";
            string? result = Convert.ToString(integrityCommand.ExecuteScalar());

            if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    $"SQLite integrity check failed: {result ?? "No result"}");
            }
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Id, Name, ParentId, Checksum FROM Items ORDER BY Id;";
            using var reader = command.ExecuteReader();

            while (reader.Read())
            {
                int id = reader.GetInt32(0);
                string name = reader.GetString(1);
                int? parentId = reader.IsDBNull(2) ? null : reader.GetInt32(2);
                string checksum = reader.IsDBNull(3) ? "" : reader.GetString(3);

                VerifyChecksum(checksum, GenerateChecksum(id, name, parentId));
            }
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Id, ItemId, Field, Value, Checksum FROM CustomFields ORDER BY Id;";
            using var reader = command.ExecuteReader();

            while (reader.Read())
            {
                int id = reader.GetInt32(0);
                int itemId = reader.GetInt32(1);
                string field = reader.GetString(2);
                string value = reader.GetString(3);
                string checksum = reader.IsDBNull(4) ? "" : reader.GetString(4);

                VerifyChecksum(checksum, GenerateChecksum(id, itemId, field, value));
            }
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT Id, ItemId, Notification, Date, Checksum FROM Notifications ORDER BY Id;";
            using var reader = command.ExecuteReader();

            while (reader.Read())
            {
                int id = reader.GetInt32(0);
                int itemId = reader.GetInt32(1);
                string notification = reader.GetString(2);
                string date = reader.GetString(3);
                string checksum = reader.IsDBNull(4) ? "" : reader.GetString(4);

                VerifyChecksum(checksum,
                    GenerateChecksum(id, itemId, notification, date));
            }
        }

        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT Id, ItemId, FileName, ContentType, FileData, Checksum
                FROM InventoryFiles
                ORDER BY Id;
                """;
            using var reader = command.ExecuteReader();

            while (reader.Read())
            {
                int id = reader.GetInt32(0);
                int itemId = reader.GetInt32(1);
                string fileName = reader.GetString(2);
                string contentType = reader.GetString(3);
                byte[] fileData = (byte[])reader["FileData"];
                string checksum = reader.IsDBNull(5) ? "" : reader.GetString(5);

                VerifyChecksum(checksum,
                    GenerateChecksum(id, itemId, fileName, contentType, fileData));
            }
        }

        return true;
    }

    /// <summary>
    /// Creates a consistent SQLite snapshot in a temporary file, verifies it,
    /// and only then replaces the previous known-good backup.
    /// Call this after a complete logical write operation has committed.
    /// </summary>
    public void CreateBackup()
    {
        // Never overwrite a known-good backup with data that fails validation.
        VerifyDatabaseIntegrity();

        string temporaryBackupPath = _backupPath + ".tmp";

        try
        {
            if (File.Exists(temporaryBackupPath))
                File.Delete(temporaryBackupPath);

            using (var source = OpenConnection())
            using (var destination = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = temporaryBackupPath,
                    ForeignKeys = true
                }.ToString()))
            {
                destination.Open();
                source.BackupDatabase(destination);
            }

            // Validate the new snapshot before promoting it to the backup.
            using (var backupConnection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = temporaryBackupPath,
                    ForeignKeys = true
                }.ToString()))
            {
                backupConnection.Open();
                VerifyDatabaseIntegrity(backupConnection);
            }

            // Release pooled SQLite connections before replacing database files.
            SqliteConnection.ClearAllPools();

            // Replace the previous backup with the validated snapshot.
            File.Move(temporaryBackupPath, _backupPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryBackupPath))
                File.Delete(temporaryBackupPath);
        }
    }

    /// <summary>
    /// Restores the primary database from the backup only if the backup itself
    /// passes SQLite integrity_check and all row checksums.
    /// Ensure the application has closed other database connections first.
    /// </summary>
    public bool RestoreBackup()
    {
        if (!File.Exists(_backupPath))
            return false;

        // Validate the backup before using it as a recovery source.
        using (var backupConnection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = _backupPath,
                ForeignKeys = true,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString()))
        {
            backupConnection.Open();
            VerifyDatabaseIntegrity(backupConnection);
        }

        string restorePath = _databasePath + ".restore";

        try
        {
            if (File.Exists(restorePath))
                File.Delete(restorePath);

            // Build a restored copy first, leaving the current primary untouched
            // until the backup has been copied successfully.
            using (var backupConnection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = _backupPath,
                    ForeignKeys = true,
                    Mode = SqliteOpenMode.ReadOnly
                }.ToString()))
            using (var restoredConnection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = restorePath,
                    ForeignKeys = true
                }.ToString()))
            {
                backupConnection.Open();
                restoredConnection.Open();
                backupConnection.BackupDatabase(restoredConnection);
            }

            // Validate the restored copy before replacing the primary.
            using (var restoredConnection = new SqliteConnection(
                new SqliteConnectionStringBuilder
                {
                    DataSource = restorePath,
                    ForeignKeys = true,
                    Mode = SqliteOpenMode.ReadOnly
                }.ToString()))
            {
                restoredConnection.Open();
                VerifyDatabaseIntegrity(restoredConnection);
            }

            // No other connections to the primary database should be open here.
            DeleteSqliteSidecarFiles(_databasePath);
            File.Move(restorePath, _databasePath, overwrite: true);

            // Confirm the actual primary database is healthy after replacement.
            VerifyDatabaseIntegrity();
            return true;
        }
        finally
        {
            if (File.Exists(restorePath))
                File.Delete(restorePath);
        }
    }

    private static void DeleteSqliteSidecarFiles(string databasePath)
    {
        string[] sidecars =
        {
            databasePath + "-wal",
            databasePath + "-shm",
            databasePath + "-journal"
        };

        foreach (string sidecar in sidecars)
        {
            if (File.Exists(sidecar))
                File.Delete(sidecar);
        }
    }

    public void ExportDatabase(string destinationPath)
    {
        string fullPath = Path.GetFullPath(destinationPath);

        using (var source = OpenConnection())
        using (var destination = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = fullPath,
                ForeignKeys = true
            }.ToString()))
        {
            destination.Open();

            source.BackupDatabase(destination);
        }

        // Verify the exported database.
        using var verifyConnection = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = fullPath,
                ForeignKeys = true,
                Mode = SqliteOpenMode.ReadOnly
            }.ToString());

        verifyConnection.Open();
        VerifyDatabaseIntegrity(verifyConnection);
    }

    public void ImportDatabase(string sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            throw new FileNotFoundException("The selected database could not be found.");
    
        string fullSourcePath = Path.GetFullPath(sourcePath);
    
        if (string.Equals(fullSourcePath, _databasePath, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(fullSourcePath, _backupPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "You cannot import the active database or its backup.");
        }
    
        // Open the uploaded database as read-only.
        using var source = new SqliteConnection(
            new SqliteConnectionStringBuilder
            {
                DataSource = fullSourcePath,
                Mode = SqliteOpenMode.ReadOnly,
                ForeignKeys = true
            }.ToString());
    
        source.Open();
    
        // Validate its integrity and checksums before importing anything.
        VerifyDatabaseIntegrity(source);
    
        using (var check = source.CreateCommand())
        {
            check.CommandText = "PRAGMA foreign_key_check;";
    
            using var reader = check.ExecuteReader();
    
            if (reader.Read())
                throw new InvalidDataException(
                    "The uploaded database contains invalid item references.");
        }
    
        // Load the uploaded item hierarchy.
        var items = new List<(int Id, string Name, int? ParentId)>();
    
        using (var command = source.CreateCommand())
        {
            command.CommandText = """
                SELECT Id, Name, ParentId
                FROM Items
                ORDER BY Id;
                """;
    
            using var reader = command.ExecuteReader();
    
            while (reader.Read())
            {
                items.Add((
                    reader.GetInt32(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? null : reader.GetInt32(2)
                ));
            }
        }
    
        // Preserve the current database before importing.
        CreateBackup();
    
        using var target = OpenConnection();
        using var transaction = target.BeginTransaction();
    
        // Maps uploaded item IDs to their newly generated IDs.
        var idMap = new Dictionary<int, int>();
    
        try
        {
            // Import items parent-first so their hierarchy is preserved.
            var pending = new List<(int Id, string Name, int? ParentId)>(items);
    
            while (pending.Count > 0)
            {
                bool addedItem = false;
    
                for (int i = pending.Count - 1; i >= 0; i--)
                {
                    var item = pending[i];
    
                    // Wait until the parent has been imported.
                    if (item.ParentId.HasValue &&
                        !idMap.ContainsKey(item.ParentId.Value))
                    {
                        continue;
                    }
    
                    int? newParentId = item.ParentId.HasValue
                        ? idMap[item.ParentId.Value]
                        : null;
    
                    int newId;
    
                    using (var insert = target.CreateCommand())
                    {
                        insert.Transaction = transaction;
                        insert.CommandText = """
                            INSERT INTO Items (Name, ParentId, Checksum)
                            VALUES ($name, $parentId, '');
                            SELECT last_insert_rowid();
                            """;
    
                        insert.Parameters.AddWithValue("$name", item.Name);
                        insert.Parameters.AddWithValue(
                            "$parentId",
                            (object?)newParentId ?? DBNull.Value);
    
                        newId = Convert.ToInt32(insert.ExecuteScalar());
                    }
    
                    using (var update = target.CreateCommand())
                    {
                        update.Transaction = transaction;
                        update.CommandText = """
                            UPDATE Items
                            SET Checksum = $checksum
                            WHERE Id = $id;
                            """;
    
                        update.Parameters.AddWithValue(
                            "$checksum",
                            GenerateChecksum(newId, item.Name, newParentId));
    
                        update.Parameters.AddWithValue("$id", newId);
                        update.ExecuteNonQuery();
                    }
    
                    idMap.Add(item.Id, newId);
                    pending.RemoveAt(i);
                    addedItem = true;
                }
    
                if (!addedItem)
                {
                    throw new InvalidDataException(
                        "The uploaded database contains an invalid item hierarchy.");
                }
            }
    
            // Import custom fields.
            using (var command = source.CreateCommand())
            {
                command.CommandText = """
                    SELECT ItemId, Field, Value
                    FROM CustomFields;
                    """;
    
                using var reader = command.ExecuteReader();
    
                while (reader.Read())
                {
                    int oldItemId = reader.GetInt32(0);
                    string field = reader.GetString(1);
                    string value = reader.GetString(2);
    
                    int newItemId = idMap[oldItemId];
                    int newId;
    
                    using (var insert = target.CreateCommand())
                    {
                        insert.Transaction = transaction;
                        insert.CommandText = """
                            INSERT INTO CustomFields
                                (ItemId, Field, Value, Checksum)
                            VALUES
                                ($itemId, $field, $value, '');
                            SELECT last_insert_rowid();
                            """;
    
                        insert.Parameters.AddWithValue("$itemId", newItemId);
                        insert.Parameters.AddWithValue("$field", field);
                        insert.Parameters.AddWithValue("$value", value);
    
                        newId = Convert.ToInt32(insert.ExecuteScalar());
                    }
    
                    using var update = target.CreateCommand();
                    update.Transaction = transaction;
                    update.CommandText = """
                        UPDATE CustomFields
                        SET Checksum = $checksum
                        WHERE Id = $id;
                        """;
    
                    update.Parameters.AddWithValue(
                        "$checksum",
                        GenerateChecksum(newId, newItemId, field, value));
    
                    update.Parameters.AddWithValue("$id", newId);
                    update.ExecuteNonQuery();
                }
            }
    
            // Import notifications.
            using (var command = source.CreateCommand())
            {
                command.CommandText = """
                    SELECT ItemId, Notification, Date
                    FROM Notifications;
                    """;
    
                using var reader = command.ExecuteReader();
    
                while (reader.Read())
                {
                    int newItemId = idMap[reader.GetInt32(0)];
                    string notification = reader.GetString(1);
                    string date = reader.GetString(2);
                    int newId;
    
                    using (var insert = target.CreateCommand())
                    {
                        insert.Transaction = transaction;
                        insert.CommandText = """
                            INSERT INTO Notifications
                                (ItemId, Notification, Date, Checksum)
                            VALUES
                                ($itemId, $notification, $date, '');
                            SELECT last_insert_rowid();
                            """;
    
                        insert.Parameters.AddWithValue("$itemId", newItemId);
                        insert.Parameters.AddWithValue("$notification", notification);
                        insert.Parameters.AddWithValue("$date", date);
    
                        newId = Convert.ToInt32(insert.ExecuteScalar());
                    }
    
                    using var update = target.CreateCommand();
                    update.Transaction = transaction;
                    update.CommandText = """
                        UPDATE Notifications
                        SET Checksum = $checksum
                        WHERE Id = $id;
                        """;
    
                    update.Parameters.AddWithValue(
                        "$checksum",
                        GenerateChecksum(newId, newItemId, notification, date));
    
                    update.Parameters.AddWithValue("$id", newId);
                    update.ExecuteNonQuery();
                }
            }
    
            // Import attached files, including their actual contents.
            using (var command = source.CreateCommand())
            {
                command.CommandText = """
                    SELECT ItemId, FileName, ContentType, FileData
                    FROM InventoryFiles;
                    """;
    
                using var reader = command.ExecuteReader();
    
                while (reader.Read())
                {
                    int newItemId = idMap[reader.GetInt32(0)];
                    string fileName = reader.GetString(1);
                    string contentType = reader.GetString(2);
                    byte[] fileData = (byte[])reader["FileData"];
    
                    int newId;
    
                    using (var insert = target.CreateCommand())
                    {
                        insert.Transaction = transaction;
                        insert.CommandText = """
                            INSERT INTO InventoryFiles
                                (ItemId, FileName, ContentType, FileData, Checksum)
                            VALUES
                                ($itemId, $fileName, $contentType, $fileData, '');
                            SELECT last_insert_rowid();
                            """;
    
                        insert.Parameters.AddWithValue("$itemId", newItemId);
                        insert.Parameters.AddWithValue("$fileName", fileName);
                        insert.Parameters.AddWithValue("$contentType", contentType);
                        insert.Parameters.Add("$fileData", SqliteType.Blob).Value = fileData;
    
                        newId = Convert.ToInt32(insert.ExecuteScalar());
                    }
    
                    using var update = target.CreateCommand();
                    update.Transaction = transaction;
                    update.CommandText = """
                        UPDATE InventoryFiles
                        SET Checksum = $checksum
                        WHERE Id = $id;
                        """;
    
                    update.Parameters.AddWithValue(
                        "$checksum",
                        GenerateChecksum(
                            newId, newItemId, fileName, contentType, fileData));
    
                    update.Parameters.AddWithValue("$id", newId);
                    update.ExecuteNonQuery();
                }
            }
    
            // Commit all imported records together.
            transaction.Commit();
        }
        catch
        {
            // Disposing the uncommitted transaction rolls back the import.
            throw;
        }
    
        // Verify and back up the merged database.
        VerifyDatabaseIntegrity();
        CreateBackup();
    }

    public void AddTestData()
    {
        // Prevent adding duplicate test systems.
        if (GetAllSystems().Any(x => x.Name == "TEST - Gaming PC"))
            return;

        // Create root systems.
        int pc = AddItem("TEST - Gaming PC");
        int car = AddItem("TEST - 2015 Chevy Equinox");
        int phone = AddItem("TEST - Smartphone");

        // Add PC components.
        AddItem("CPU", pc);
        AddItem("GPU", pc);
        AddItem("RAM", pc);
        AddItem("Storage", pc);

        // Add car components.
        AddItem("Engine", car);
        AddItem("Battery", car);
        AddItem("Tires", car);

        // Add custom fields.
        AddCustomField(pc, "Purchase Date", "2025-05-07");
        AddCustomField(pc, "Purchase Cost", "1800");
        AddCustomField(pc, "Serial Number", "TEST-PC-001");

        // Add notification.
        AddNotification(
            pc,
            "Replace thermal paste",
            "2027-05-07"
        );
        AddNotification(
            pc,
            "Replace thermal paste",
            "2026-12-07"
        );
        AddNotification(
            pc,
            "Replace thermal paste",
            "2025-05-07"
        );
    }
}