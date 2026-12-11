namespace InventoryManagment.Data;

using Microsoft.Data.Sqlite;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;

// Class containing all info about a component/system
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

// Class with the info about a custom field
public class CustomField
{
    public int Id { get; set; }
    public int ItemId { get; set; }
    public string Field { get; set; } = "";
    public string Value { get; set; } = "";
}

// Class with info about a notification
public class InventoryNotification
{
    public int Id { get; set; }
    public int ItemId { get; set; }
    public string Notification { get; set; } = "";
    public string Date { get; set; } = "";
}

// Class with info about a component file
public class InventoryFile
{
    public int Id { get; set; }
    public int ItemId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";

    // GetFiles returns metadata only. Use GetFile to retrieve the actual bytes.
    public byte[] Data { get; set; } = Array.Empty<byte>();
}


// Main database class. Handles all database operations for this application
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

    // Opens an sql connection to database to do sql operations/queres
    private SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        return connection;
    }

    // SHA-256 is calculated over a JSON representation of the row's values
    private static string GenerateChecksum(params object?[] values)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(values);
        byte[] hash = SHA256.HashData(data);
        return Convert.ToHexString(hash);
    }

    // Validates if the stored and calc checksum are equal throws exception if not
    private static void VerifyChecksum(string storedChecksum, string calculatedChecksum)
    {
        byte[] stored;
        byte[] calculated;

        // Convert to string fail if can't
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

        // Compare
        if (stored.Length != calculated.Length ||
            !CryptographicOperations.FixedTimeEquals(stored, calculated))
        {
            throw new InvalidDataException(
                "Data integrity check failed. A database record may have been modified or corrupted.");
        }
    }

    // Initalizes the database
    private void InitializeDatabase()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        // Command to make tables if they do not exist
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

        // Execute sql command
        command.ExecuteNonQuery();

        EnsureChecksumColumns(connection);
        BackfillMissingChecksums(connection);
    }

    // Checks to make sure all checksums are valid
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


        // Backfill all items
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


        // Backfill all custom fields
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

        // Backfill all notificications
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

        // Backfill all files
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

    // Adds item to database
    public int AddItem(string name, int? parentId = null)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        int id;

        // Add item without checksum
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

        // Add checksum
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

        // Backup database
        CreateBackup();
        return id;
    }

    // Gets item with id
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

        // Read command return
        int itemId = reader.GetInt32(0);
        string name = reader.GetString(1);
        int? parentId = reader.IsDBNull(2) ? null : reader.GetInt32(2);
        string storedChecksum = reader.IsDBNull(3) ? "" : reader.GetString(3);

        // Validate Checksum
        VerifyChecksum(storedChecksum, GenerateChecksum(itemId, name, parentId));

        return new InventoryItem
        {
            Id = itemId,
            Name = name,
            ParentId = parentId
        };
    }

    // Updates an items name
    public bool UpdateItemName(int id, string name)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        int? parentId;

        //Verify item exists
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

        // Update item name and checksum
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

        // Update backup
        if (changed) CreateBackup();
        return changed;
    }

    // Deletes Item
    public bool DeleteItem(int id)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        // Delete item, its existance does not needed to be confirmed
        command.CommandText = "DELETE FROM Items WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id);
        bool changed = command.ExecuteNonQuery() > 0;
        if (changed) CreateBackup();
        return changed;
    }

    // Adds custom field to an component
    public int AddCustomField(int itemId, string field, string value)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        int id;

        // Creates field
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

        // Adds checksum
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

    // Gets custom fields for an component
    // AI generated using GetAllItems() {deleted function} as a base to avoid writed very similar code sql command -> process results
    // Functionality Verified
    public List<CustomField> GetCustomFields(int itemId)
    {
        var fields = new List<CustomField>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();


        // Gets all fields for an item from database
        command.CommandText = """
            SELECT Id, ItemId, Field, Value, Checksum
            FROM CustomFields
            WHERE ItemId = $itemId
            ORDER BY Id;
            """;
        command.Parameters.AddWithValue("$itemId", itemId);

        using var reader = command.ExecuteReader();

        // Takes results and parses to be usable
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

    // Updates a custom field
    // AI generated using UpdateItem() as a base to avoid writed very similar code sql command -> process results
    // Functionality Verified
    public bool UpdateCustomField(int itemId, int fieldId, string field, string value)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        // Update command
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
        // Update backup
        if (changed) CreateBackup();
        return changed;
    }

    // Deletes a custom field
    // AI generated using DeleteItem() as a base to avoid writed very similar code sql command -> process results
    // Functionality Verified
    public bool DeleteCustomField(int itemId, int fieldId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        // Delete sql command
        command.CommandText = """
            DELETE FROM CustomFields
            WHERE Id = $fieldId AND ItemId = $itemId;
            """;
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$fieldId", fieldId);
        bool changed = command.ExecuteNonQuery() > 0;

        // Update backup
        if (changed) CreateBackup();
        return changed;
    }

    // Adds notification to an item
    public int AddNotification(int itemId, string notification, string date)
    {
        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        int id;

        // Add notification SQL command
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

        // Update to add checksum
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
        // Backs up changes
        CreateBackup();
        return id;
    }

    // Gets all notifications for an item
    // AI generated using GetAllItems() {deleted function} as a base to avoid writed very similar code sql command -> process results
    // Functionality Verified
    public List<InventoryNotification> GetNotifications(int itemId)
    {
        var notifications = new List<InventoryNotification>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        // Gat all notifications command
        command.CommandText = """
            SELECT Id, ItemId, Notification, Date, Checksum
            FROM Notifications
            WHERE ItemId = $itemId
            ORDER BY Date;
            """;
        command.Parameters.AddWithValue("$itemId", itemId);


        // Parses return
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

    // Gets all notifications for an item
    // AI generated using GetAllItems() {deleted function} as a base to avoid writed very similar code sql command -> process results
    // Functionality Verified
    public List<InventoryNotification> GetAllNotifications()
    {
        var notifications = new List<InventoryNotification>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        // Get all command
        command.CommandText = """
            SELECT Id, ItemId, Notification, Date, Checksum
            FROM Notifications
            ORDER BY Date;
            """;

        // Parse result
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


    // Update notifications
    // AI generated using UpdateItem() as a base to avoid writed very similar code sql command -> process results
    // Functionality Verified
    public bool UpdateNotification(
        int itemId, int notificationId, string notification, string date)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        // Update command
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

    // Delete notification
    // AI Generated using Delete Item as base to avoid writed very similar code sql command -> process results
    // Functionality Verifyed
    public bool DeleteNotification(int notificationId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        // Delete command
        command.CommandText = """
            DELETE FROM Notifications
            WHERE Id = $notificationId;
            """;
        command.Parameters.AddWithValue("$notificationId", notificationId);
        bool changed = command.ExecuteNonQuery() > 0;

        // Update backup with changes
        if (changed) CreateBackup();
        return changed;
    }

    // Adds a file in byte format default to stream filetype
    public int AddFile(
        int itemId,
        string fileName,
        byte[] fileData,
        string contentType = "application/octet-stream")
    {
        // Verify Filename and data is valid
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(fileData);

        if (string.IsNullOrWhiteSpace(contentType))
            contentType = "application/octet-stream";

        using var connection = OpenConnection();
        using var transaction = connection.BeginTransaction();

        int id;


        // Execute add file command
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

        // Add checksum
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

        // Update backup
        CreateBackup();
        return id;
    }

    // Adds file auto detects file type
    public int AddFile(int itemId, string filePath, string? contentType = null)
    {
        // Verfiy arguments
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        string fullPath = Path.GetFullPath(filePath);
        string fileName = Path.GetFileName(fullPath);

        // Extract file to byte array
        byte[] data = File.ReadAllBytes(fullPath);

        // Get file type if not speciftyed
        if (string.IsNullOrWhiteSpace(contentType))
            contentType = GetContentTypeFromExtension(Path.GetExtension(fileName));

        // Call other function to handle adding the file to database after data is extracted into byte array
        return AddFile(itemId, fileName, data, contentType);
    }

    // Gets all files for a speciftic component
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

    // Gets a file with a specific id
    public InventoryFile? GetFile(int fileId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        // Get command
        command.CommandText = """
            SELECT Id, ItemId, FileName, ContentType, FileData, Checksum
            FROM InventoryFiles
            WHERE Id = $fileId;
            """;
        command.Parameters.AddWithValue("$fileId", fileId);

        using var reader = command.ExecuteReader();
        if (!reader.Read())
            return null;

        // Parse return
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

    // Deletes a file
    public bool DeleteFile(int fileId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        // Delete command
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


    // Gets a files file type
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
    // descendants are not loaded to prevent loading full database at once
    public List<InventoryItem> GetChildren(int parentId)
    {
        var children = new List<InventoryItem>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        // Get children command
        command.CommandText = """
            SELECT Id, Name, ParentId, Checksum
            FROM Items
            WHERE ParentId = $parentId
            ORDER BY Id;
            """;
        command.Parameters.AddWithValue("$parentId", parentId);

        // Parse resutls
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
    public void PopulateItem(InventoryItem item)
    {
        item.Fields = GetCustomFields(item.Id);
        item.Notification = GetNotifications(item.Id);
        item.Files = GetFiles(item.Id);
    }

    // Returns root items only. No descendants or details are loaded.
    // Replacement for GetAllItems()
    public List<InventoryItem> GetAllSystems()
    {
        var systems = new List<InventoryItem>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        // Get all compoents that do not have parrent
        command.CommandText = """
            SELECT Id, Name, ParentId, Checksum
            FROM Items
            WHERE ParentId IS NULL
            ORDER BY Id;
            """;

        // Parse results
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
    public bool VerifyDatabaseIntegrity()
    {
        using var connection = OpenConnection();
        return VerifyDatabaseIntegrity(connection);
    }

    // Verify the entire databse throw error if there is anything wrong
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

        // Verify all items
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

        // Verify all custom fields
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

        // Verfiy all Notifications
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

        // Verify all files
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

    // Creates a backup file if database is in good state
    public void CreateBackup()
    {
        // Never overwrite a known-good backup with data that fails validation.
        VerifyDatabaseIntegrity();

        string temporaryBackupPath = _backupPath + ".tmp";

        // Try to create backup database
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

    // If anything is wrong pulls from backup database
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

    // removes sql temp files for actions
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

    // Exports the database using the backup command to the destination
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


    // Given a database path improts the database
    // Mostly made by hand had issues debugging and used AI as assistant in finishing and debugging
    // had isssue with getting children to link correctly AI adeintied the issues and solved using a dictionary
    // Functionality verifyed
    public void ImportDatabase(string sourcePath)
    {
        // Verify database file
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath))
            throw new FileNotFoundException("The selected database could not be found.");
    
        string fullSourcePath = Path.GetFullPath(sourcePath);
    
        // Make sure if the database actually needs to be imported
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
    
        // Verify all forign keys are valid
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
    
            // Pull all items in import database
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
    
                    // Inssert improrted item into current database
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
    
                    // Update checksum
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
    
                    // Map old ID to the new ID
                    int newItemId = idMap[oldItemId];
                    int newId;
    
                    // Insert imprted custom field into current database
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
                    // map the new id from the old id
                    int newItemId = idMap[reader.GetInt32(0)];
                    string notification = reader.GetString(1);
                    string date = reader.GetString(2);
                    int newId;
    
                    // Insert imprted notification into current database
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
                    // map old id to new id
                    int newItemId = idMap[reader.GetInt32(0)];
                    string fileName = reader.GetString(1);
                    string contentType = reader.GetString(2);
                    byte[] fileData = (byte[])reader["FileData"];
    
                    int newId;
    
                    // Insert imprted file into current database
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

    // Adds test data for debugging
    // Data made by AI, but at least one for each category was made by hand to show the AI how to do it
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

        // Add notifications, one future, one close future, one past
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