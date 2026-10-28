using Microsoft.Data.Sqlite;

public class InventoryItem
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int? ParentId { get; set; }
    public List<InventoryItem> Children { get; set; } = new List<InventoryItem>();
    public List<CustomField> Fields { get; set; } = new List<CustomField>();
    public List<InventoryNotification> Notification { get; set; } = new List<InventoryNotification>();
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

    private void InitializeDatabase()
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            CREATE TABLE IF NOT EXISTS Items (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL,
                ParentId INTEGER NULL,
                FOREIGN KEY (ParentId)
                    REFERENCES Items(Id)
                    ON DELETE CASCADE
            );
            
            CREATE TABLE IF NOT EXISTS CustomFields (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ItemId INTEGER NOT NULL,
                Field TEXT NOT NULL,
                Value TEXT NOT NULL DEFAULT '',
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
                FOREIGN KEY (ItemId)
                    REFERENCES Items(Id)
                    ON DELETE CASCADE
            );
            """;

        command.ExecuteNonQuery();
    }

    public int AddItem(string name, int? parentId = null)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            INSERT INTO Items (Name, ParentId)
            VALUES ($name, $parentId);
            SELECT last_insert_rowid();
            """;

        command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue(
            "$parentId", (object?)parentId ?? DBNull.Value);

        return Convert.ToInt32(command.ExecuteScalar());
    }

    public InventoryItem? GetItem(int id)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, Name, ParentId
            FROM Items
            WHERE Id = $id;
            """;

        command.Parameters.AddWithValue("$id", id);

        using var reader = command.ExecuteReader();

        if (!reader.Read())
            return null;

        return new InventoryItem
        {
            Id = reader.GetInt32(0),
            Name = reader.GetString(1),
            ParentId = reader.IsDBNull(2)
                ? null
                : reader.GetInt32(2)
        };
    }

    public List<InventoryItem> GetAllItems()
    {
        var items = new List<InventoryItem>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, Name, ParentId
            FROM Items
            ORDER BY Id;
            """;

        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            items.Add(new InventoryItem
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                ParentId = reader.IsDBNull(2)
                    ? null
                    : reader.GetInt32(2)
            });
        }

        return items;
    }

    public bool UpdateItemName(int id, string name)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            UPDATE Items
            SET Name = $name
            WHERE Id = $id;
            """;

        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$name", name);

        return command.ExecuteNonQuery() > 0;
    }

    public bool DeleteItem(int id)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            DELETE FROM Items
            WHERE Id = $id;
            """;

        command.Parameters.AddWithValue("$id", id);

        return command.ExecuteNonQuery() > 0;
    }


    public int AddCustomField(int itemId, string field, string value)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            INSERT INTO CustomFields (ItemId, Field, Value)
            VALUES ($itemId, $field, $value);
            SELECT last_insert_rowid();
            """;

        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$field", field);
        command.Parameters.AddWithValue("$value", value);

        return Convert.ToInt32(command.ExecuteScalar());
    }

    public List<CustomField> GetCustomFields(int itemId)
    {
        var fields = new List<CustomField>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, ItemId, Field, Value
            FROM CustomFields
            WHERE ItemId = $itemId
            ORDER BY Id;
            """;

        command.Parameters.AddWithValue("$itemId", itemId);

        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            fields.Add(new CustomField
            {
                Id = reader.GetInt32(0),
                ItemId = reader.GetInt32(1),
                Field = reader.GetString(2),
                Value = reader.GetString(3)
            });
        }

        return fields;
    }

    public bool UpdateCustomField(
        int itemId, int fieldId, string field, string value)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            UPDATE CustomFields
            SET Field = $field, Value = $value
            WHERE Id = $fieldId AND ItemId = $itemId;
            """;

        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$fieldId", fieldId);
        command.Parameters.AddWithValue("$field", field);
        command.Parameters.AddWithValue("$value", value);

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


    public int AddNotification(
        int itemId, string notification, string date)
    {
        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            INSERT INTO Notifications (ItemId, Notification, Date)
            VALUES ($itemId, $notification, $date);
            SELECT last_insert_rowid();
            """;

        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$notification", notification);
        command.Parameters.AddWithValue("$date", date);

        return Convert.ToInt32(command.ExecuteScalar());
    }

    public List<InventoryNotification> GetNotifications(int itemId)
    {
        var notifications = new List<InventoryNotification>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, ItemId, Notification, Date
            FROM Notifications
            WHERE ItemId = $itemId
            ORDER BY Date;
            """;

        command.Parameters.AddWithValue("$itemId", itemId);

        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            notifications.Add(new InventoryNotification
            {
                Id = reader.GetInt32(0),
                ItemId = reader.GetInt32(1),
                Notification = reader.GetString(2),
                Date = reader.GetString(3)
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
            SET Notification = $notification, Date = $date
            WHERE Id = $notificationId AND ItemId = $itemId;
            """;

        command.Parameters.AddWithValue("$itemId", itemId);
        command.Parameters.AddWithValue("$notificationId", notificationId);
        command.Parameters.AddWithValue("$notification", notification);
        command.Parameters.AddWithValue("$date", date);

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


    public List<InventoryItem> GetChildren(int parentId)
    {
        var children = new List<InventoryItem>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, Name, ParentId
            FROM Items
            WHERE ParentId = $parentId
            ORDER BY Id;
            """;

        command.Parameters.AddWithValue("$parentId", parentId);

        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            children.Add(new InventoryItem
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                ParentId = reader.IsDBNull(2)
                    ? null
                    : reader.GetInt32(2)
            });
        }

        return children;
    }


    public void PopulateItem(InventoryItem item)
    {
        item.Fields = GetCustomFields(item.Id);
        item.Notification = GetNotifications(item.Id);

        item.Children = GetChildren(item.Id);
    }


    public List<InventoryItem> GetAllSystems()
    {
        var systems = new List<InventoryItem>();

        using var connection = OpenConnection();
        using var command = connection.CreateCommand();

        command.CommandText = """
            SELECT Id, Name, ParentId
            FROM Items
            WHERE ParentId IS NULL
            ORDER BY Id;
            """;

        using var reader = command.ExecuteReader();

        while (reader.Read())
        {
            systems.Add(new InventoryItem
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                ParentId = null
            });
        }

        foreach (var system in systems)
        {
            PopulateItem(system);
        }

        return systems;
    }
}
