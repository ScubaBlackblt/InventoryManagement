using Microsoft.Data.Sqlite;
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

public class InventoryDatabase
{
    private readonly string _connectionString;

    public InventoryDatabase(string databasePath)
    {
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            ForeignKeys = true
        }.ToString();

        InitializeDatabase();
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
        return changed;
    }

    public bool DeleteItem(int id)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Items WHERE Id = $id;";
        command.Parameters.AddWithValue("$id", id);
        return command.ExecuteNonQuery() > 0;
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

        return command.ExecuteNonQuery() > 0;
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
        return command.ExecuteNonQuery() > 0;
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

        return command.ExecuteNonQuery() > 0;
    }

    public bool DeleteNotification(int itemId, int notificationId)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = """
            DELETE FROM Notifications
            WHERE Id = $notificationId AND ItemId = $itemId;
            """;
        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$notificationId", notificationId);
        return command.ExecuteNonQuery() > 0;
    }

    // Returns only immediate children. Their fields, notifications, and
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

    // Populates only this item's fields and notifications. Children are
    // intentionally not fetched; call GetChildren(item.Id) when needed.
    public void PopulateItem(InventoryItem item)
    {
        item.Fields = GetCustomFields(item.Id);
        item.Notification = GetNotifications(item.Id);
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

    // Checks every row without retaining the whole database in memory.
    // Returns true when all rows pass; throws InvalidDataException on failure.
    public bool VerifyDatabaseIntegrity()
    {
        using var connection = OpenConnection();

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

        return true;
    }
}