using System.Globalization;
using Albaran.Core;
using Microsoft.Data.Sqlite;

namespace Albaran.Api;

public sealed record OrderState(Order Order, IReadOnlyList<ImportEntry> History);

public sealed class ReceiptStore(string databasePath)
{
    private readonly string connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
        ForeignKeys = true,
        DefaultTimeout = 10
    }.ToString();

    public void Initialize()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(databasePath)!);
        using var db = Open();
        using (var wal = db.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode = WAL;";
            wal.ExecuteScalar();
        }

        using var tx = db.BeginTransaction(deferred: false);
        using var schema = Command(tx, """
            CREATE TABLE IF NOT EXISTS orders (
                number TEXT PRIMARY KEY,
                supplier TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS order_lines (
                order_number TEXT NOT NULL REFERENCES orders(number),
                sku TEXT NOT NULL,
                name TEXT NOT NULL,
                ordered INTEGER NOT NULL CHECK (ordered > 0),
                PRIMARY KEY (order_number, sku)
            );
            CREATE TABLE IF NOT EXISTS import_attempts (
                sequence INTEGER PRIMARY KEY,
                id TEXT NOT NULL UNIQUE,
                order_number TEXT NOT NULL REFERENCES orders(number),
                timestamp TEXT NOT NULL,
                status TEXT NOT NULL,
                message TEXT NOT NULL,
                supplier TEXT,
                document_number TEXT,
                declared INTEGER,
                applied INTEGER NOT NULL CHECK (applied >= 0),
                original_receipt_id TEXT REFERENCES receipt_documents(id)
            );
            CREATE TABLE IF NOT EXISTS receipt_documents (
                id TEXT PRIMARY KEY REFERENCES import_attempts(id),
                supplier TEXT NOT NULL,
                number TEXT NOT NULL,
                order_number TEXT NOT NULL REFERENCES orders(number),
                canonical_content TEXT NOT NULL,
                UNIQUE (supplier, number),
                UNIQUE (id, order_number)
            );
            CREATE TABLE IF NOT EXISTS receipt_lines (
                receipt_id TEXT NOT NULL,
                order_number TEXT NOT NULL,
                sku TEXT NOT NULL,
                quantity INTEGER NOT NULL CHECK (quantity > 0),
                PRIMARY KEY (receipt_id, sku),
                FOREIGN KEY (receipt_id, order_number) REFERENCES receipt_documents(id, order_number),
                FOREIGN KEY (order_number, sku) REFERENCES order_lines(order_number, sku)
            );
            CREATE INDEX IF NOT EXISTS receipt_lines_by_order ON receipt_lines(order_number, sku);
            """);
        schema.ExecuteNonQuery();

        var order = DemoOrder.Create();
        using var insertOrder = Command(tx, """
            INSERT INTO orders (number, supplier) VALUES ($number, $supplier)
            ON CONFLICT (number) DO NOTHING;
            """, ("$number", order.Number), ("$supplier", order.Supplier));

        if (insertOrder.ExecuteNonQuery() == 1)
        {
            foreach (var line in order.Lines)
            {
                using var insertLine = Command(tx, """
                    INSERT INTO order_lines (order_number, sku, name, ordered)
                    VALUES ($order, $sku, $name, $ordered);
                    """, ("$order", order.Number), ("$sku", line.Sku), ("$name", line.Name), ("$ordered", line.Ordered));
                insertLine.ExecuteNonQuery();
            }

            var seed = Import(tx, DemoOrder.InitialCsv, DemoOrder.InitialId, DemoOrder.InitialDate);
            if (seed.Status != ImportStatus.Accepted)
                throw new InvalidOperationException(seed.Message);
        }

        tx.Commit();
    }

    public OrderState GetState()
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var order = ReadOrder(tx);
        var entries = new List<ImportEntry>();
        using var command = Command(tx, """
            SELECT id, timestamp, status, message, supplier, document_number, declared, applied, original_receipt_id
            FROM import_attempts WHERE order_number = $order ORDER BY sequence DESC;
            """, ("$order", order.Number));
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                entries.Add(new(
                    reader.GetGuid(0), DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture),
                    Enum.Parse<ImportStatus>(reader.GetString(2)), reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetInt64(6), reader.GetInt32(7),
                    reader.IsDBNull(8) ? null : reader.GetGuid(8)));
            }
        }

        tx.Commit();
        return new(order, entries);
    }

    public ImportEntry Import(string csv)
    {
        using var db = Open();

        // BEGIN IMMEDIATE adquiere el bloqueo de escritura antes de leer el saldo.
        using var tx = db.BeginTransaction(deferred: false);
        var entry = Import(tx, csv, Guid.NewGuid(), DateTimeOffset.UtcNow);
        tx.Commit();
        return entry;
    }

    private static ImportEntry Import(SqliteTransaction tx, string csv, Guid id, DateTimeOffset timestamp)
    {
        var order = ReadOrder(tx);
        var decision = Reconciler.Import(csv, order, key => FindAccepted(tx, key));
        var entry = decision.ToEntry(id, timestamp);

        using var attempt = Command(tx, """
            INSERT INTO import_attempts
                (id, order_number, timestamp, status, message, supplier, document_number, declared, applied, original_receipt_id)
            VALUES ($id, $order, $timestamp, $status, $message, $supplier, $number, $declared, $applied, $original);
            """, ("$id", id), ("$order", order.Number), ("$timestamp", timestamp.ToString("O")),
            ("$status", entry.Status.ToString()), ("$message", entry.Message), ("$supplier", entry.Supplier),
            ("$number", entry.DocumentNumber), ("$declared", entry.Declared), ("$applied", entry.Applied),
            ("$original", entry.OriginalReceiptId));
        attempt.ExecuteNonQuery();

        if (decision.Status == ImportStatus.Accepted)
        {
            var document = decision.Document!;
            using var receipt = Command(tx, """
                INSERT INTO receipt_documents (id, supplier, number, order_number, canonical_content)
                VALUES ($id, $supplier, $number, $order, $content);
                """, ("$id", id), ("$supplier", document.Key.Supplier), ("$number", document.Key.Number),
                ("$order", order.Number), ("$content", document.CanonicalContent));
            receipt.ExecuteNonQuery();

            foreach (var sku in document.Lines.GroupBy(line => line.Sku))
            {
                using var line = Command(tx, """
                    INSERT INTO receipt_lines (receipt_id, order_number, sku, quantity)
                    VALUES ($id, $order, $sku, $quantity);
                    """, ("$id", id), ("$order", order.Number), ("$sku", sku.Key),
                    ("$quantity", sku.Sum(item => item.Quantity)));
                line.ExecuteNonQuery();
            }
        }

        return entry;
    }

    private static Order ReadOrder(SqliteTransaction tx)
    {
        var seed = DemoOrder.Create();
        using var supplier = Command(tx, "SELECT supplier FROM orders WHERE number = $order;", ("$order", seed.Number));
        var supplierCode = (string)supplier.ExecuteScalar()!;
        using var command = Command(tx, """
            SELECT l.sku, l.name, l.ordered, COALESCE(SUM(r.quantity), 0)
            FROM order_lines l
            LEFT JOIN receipt_lines r ON r.order_number = l.order_number AND r.sku = l.sku
            WHERE l.order_number = $order
            GROUP BY l.sku, l.name, l.ordered
            ORDER BY l.sku;
            """, ("$order", seed.Number));
        using var reader = command.ExecuteReader();
        var lines = new List<OrderLine>();
        while (reader.Read())
            lines.Add(new(reader.GetString(0), reader.GetString(1), reader.GetInt32(2), reader.GetInt32(3)));

        return new(seed.Number, supplierCode, lines);
    }

    private static AcceptedDocument? FindAccepted(SqliteTransaction tx, DocumentKey key)
    {
        using var command = Command(tx, """
            SELECT id, canonical_content FROM receipt_documents WHERE supplier = $supplier AND number = $number;
            """, ("$supplier", key.Supplier), ("$number", key.Number));
        using var reader = command.ExecuteReader();
        return reader.Read() ? new(reader.GetGuid(0), reader.GetString(1)) : null;
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static SqliteCommand Command(SqliteTransaction tx, string sql, params (string Name, object? Value)[] values)
    {
        var command = tx.Connection!.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);

        return command;
    }
}
