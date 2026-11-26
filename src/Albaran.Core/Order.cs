namespace Albaran.Core;

public sealed record Order(string Number, string Supplier, IReadOnlyList<OrderLine> Lines)
{
    public int Ordered => Lines.Sum(line => line.Ordered);
    public int Received => Lines.Sum(line => line.Received);
    public int Pending => Ordered - Received;
}

public sealed record OrderLine(string Sku, string Name, int Ordered, int Received = 0)
{
    public int Pending => Ordered - Received;
}

public enum ImportStatus { Accepted, Duplicate, Conflict, Excess, Invalid }

public readonly record struct DocumentKey(string Supplier, string Number);

public sealed record DeliveryLine(int CsvLine, string Sku, int Quantity);

public sealed record Delivery(DocumentKey Key, string Order, IReadOnlyList<DeliveryLine> Lines)
{
    public long Quantity => Lines.Sum(line => (long)line.Quantity);

    // Los identificadores se validan antes de formar esta representación.
    public string CanonicalContent => Order + "\n" + string.Join("\n", Lines
        .OrderBy(line => line.Sku, StringComparer.Ordinal)
        .ThenBy(line => line.Quantity)
        .Select(line => FormattableString.Invariant($"{line.Sku},{line.Quantity}")));
}

public sealed record AcceptedDocument(Guid ReceiptId, string CanonicalContent);

public sealed record ImportEntry(
    Guid Id, DateTimeOffset Timestamp, ImportStatus Status, string Message,
    string? Supplier, string? DocumentNumber, long? Declared, int Applied, Guid? OriginalReceiptId);

public sealed record ImportDecision(
    ImportStatus Status, string Message, Delivery? Document = null, Guid? OriginalReceiptId = null)
{
    public ImportEntry ToEntry(Guid id, DateTimeOffset timestamp) =>
        new(id, timestamp, Status, Message, Document?.Key.Supplier, Document?.Key.Number,
            Document?.Quantity, Status == ImportStatus.Accepted ? (int)Document!.Quantity : 0,
            OriginalReceiptId);
}

public static class DemoOrder
{
    public static Order Create() => new("PED-2026-014", "SUM-01",
        [new("CJ-240", "Caja plegable 40 × 30 cm", 100)]);

    public const string InitialCsv = """
        proveedor,albaran,pedido,sku,cantidad
        SUM-01,ALB-0185,PED-2026-014,CJ-240,60
        """;

    public static readonly DateTimeOffset InitialDate = new(2026, 11, 24, 9, 15, 0, TimeSpan.Zero);
    public static readonly Guid InitialId = Guid.Parse("7e16046d-534a-439b-93a4-46b90be1056b");
}
