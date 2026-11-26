namespace Albaran.Core;

public static class Reconciler
{
    public static ImportDecision Import(string csv, Order order, Func<DocumentKey, AcceptedDocument?> findAccepted)
    {
        var (document, error) = DeliveryCsv.Parse(csv);
        if (document is null)
            return new(ImportStatus.Invalid, error!);

        if (findAccepted(document.Key) is { } original)
        {
            return original.CanonicalContent == document.CanonicalContent
                ? new(ImportStatus.Duplicate,
                    "Este albarán ya se aceptó. Puedes consultar la recepción original.",
                    document, original.ReceiptId)
                : new(ImportStatus.Conflict,
                    "El proveedor y el número de albarán ya identifican una recepción con otro contenido.",
                    document, original.ReceiptId);
        }

        var firstLine = document.Lines[0].CsvLine;
        if (document.Order != order.Number)
            return new(ImportStatus.Invalid, $"Línea {firstLine}: el pedido {document.Order} no está disponible.", document);

        if (document.Key.Supplier != order.Supplier)
            return new(ImportStatus.Invalid, $"Línea {firstLine}: el proveedor no coincide con el pedido {order.Number}.", document);

        var pending = order.Lines.ToDictionary(line => line.Sku, line => line.Pending);
        foreach (var line in document.Lines)
        {
            if (!pending.TryGetValue(line.Sku, out var available))
                return new(ImportStatus.Invalid, $"Línea {line.CsvLine}: el artículo {line.Sku} no figura en el pedido.", document);

            if (line.Quantity > available)
            {
                var excess = line.Quantity - available;
                return new(ImportStatus.Excess,
                    $"Línea {line.CsvLine}: exceso de {excess} ud. en {line.Sku}. La línea declara {line.Quantity} y quedan {available} ud. disponibles. Se rechaza el albarán entero.",
                    document);
            }

            pending[line.Sku] = available - line.Quantity;
        }

        var balance = pending.Values.Sum();
        var message = balance == 0
            ? $"Recepción completa. Se aceptaron {document.Quantity} ud. y el saldo pendiente quedó a cero."
            : $"Se aceptaron {document.Quantity} ud. Quedan {balance} ud. pendientes.";

        return new(ImportStatus.Accepted, message, document);
    }
}
