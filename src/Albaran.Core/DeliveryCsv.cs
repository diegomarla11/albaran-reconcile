using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;

namespace Albaran.Core;

public static partial class DeliveryCsv
{
    public const int MaxBytes = 64 * 1024;
    private static readonly string[] Header = ["proveedor", "albaran", "pedido", "sku", "cantidad"];
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static async Task<string> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var buffer = new byte[MaxBytes + 1];
        var size = 0;
        while (size < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(size), cancellationToken);
            if (read == 0) break;
            size += read;
        }

        if (size > MaxBytes)
            throw new InvalidDataException("El CSV supera el límite de 64 KiB.");

        try
        {
            return StrictUtf8.GetString(buffer, 0, size);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("El archivo debe estar codificado en UTF-8.", ex);
        }
    }

    internal static (Delivery? Document, string? Error) Parse(string csv)
    {
        using var reader = new StringReader(csv.TrimStart('\uFEFF'));
        var header = ReadFields(reader.ReadLine() ?? "");
        if (header is null || !header.SequenceEqual(Header, StringComparer.OrdinalIgnoreCase))
            return Error(1, "se esperaba la cabecera proveedor,albaran,pedido,sku,cantidad.");

        var lines = new List<DeliveryLine>();
        DocumentKey? key = null;
        string? order = null;
        var lineNumber = 1;

        while (reader.ReadLine() is { } row)
        {
            lineNumber++;
            if (string.IsNullOrWhiteSpace(row)) continue;
            if (ReadFields(row) is not { Length: 5 } fields)
                return Error(lineNumber, "se esperaban cinco campos CSV separados por comas.");

            var supplier = fields[0].ToUpperInvariant();
            var number = fields[1].ToUpperInvariant();
            var orderNumber = fields[2].ToUpperInvariant();
            var sku = fields[3].ToUpperInvariant();
            if (!Identifier().IsMatch(supplier) || !Identifier().IsMatch(number) ||
                !Identifier().IsMatch(orderNumber) || !Identifier().IsMatch(sku))
                return Error(lineNumber, "proveedor, albarán, pedido y SKU deben tener de 1 a 40 letras ASCII, dígitos, guiones, puntos o guiones bajos.");

            if (!int.TryParse(fields[4], NumberStyles.None, CultureInfo.InvariantCulture, out var quantity) || quantity <= 0)
                return Error(lineNumber, "la cantidad debe ser un número entero positivo.");

            var rowKey = new DocumentKey(supplier, number);
            key ??= rowKey;
            order ??= orderNumber;
            if (key.Value != rowKey || order != orderNumber)
                return Error(lineNumber, "todas las líneas deben compartir proveedor, número de albarán y pedido.");

            lines.Add(new DeliveryLine(lineNumber, sku, quantity));
        }

        return key is { } documentKey && order is not null
            ? (new Delivery(documentKey, order, lines), null)
            : Error(2, "el documento debe incluir al menos una línea de entrega.");
    }

    private static string[]? ReadFields(string row)
    {
        using var parser = new TextFieldParser(new StringReader(row));
        parser.SetDelimiters(",");
        parser.HasFieldsEnclosedInQuotes = true;
        try
        {
            return parser.ReadFields();
        }
        catch (MalformedLineException)
        {
            return null;
        }
    }

    private static (Delivery?, string) Error(int line, string reason) =>
        (null, $"Línea {line}: {reason}");

    [GeneratedRegex(@"\A[A-Z0-9][A-Z0-9._-]{0,39}\z", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();
}
