using Albaran.Core;

namespace Albaran.Tests;

public sealed class ReconciliationTests
{
    private const string Header = "proveedor,albaran,pedido,sku,cantidad";
    private static readonly Order PartlyReceived = DemoOrder.Create() with
    {
        Lines = [new("CJ-240", "Caja plegable", 100, 60)]
    };

    [Theory]
    [InlineData(60, 40)]
    [InlineData(100, 0)]
    public void AcceptsPartialOrExactDelivery(int quantity, int pending)
    {
        var decision = Reconciler.Import(Csv("ALB-0185", quantity), DemoOrder.Create(), _ => null);
        var entry = decision.ToEntry(Guid.NewGuid(), DateTimeOffset.UtcNow);

        Assert.Equal(ImportStatus.Accepted, decision.Status);
        Assert.Equal(quantity, entry.Applied);
        Assert.Contains(pending == 0 ? "Recepción completa" : $"Quedan {pending}", decision.Message);
    }

    [Fact]
    public void ReportsExcessAndAppliesZero()
    {
        var decision = Reconciler.Import(Csv("ALB-0187", 45), PartlyReceived, _ => null);
        Assert.Equal(ImportStatus.Excess, decision.Status);
        Assert.Contains("Línea 2: exceso de 5 ud.", decision.Message);
        Assert.Equal(0, decision.ToEntry(Guid.NewGuid(), DateTimeOffset.UtcNow).Applied);
    }

    [Theory]
    [InlineData("CJ-240,0", "entero positivo")]
    [InlineData("DESCONOCIDO,10", "no figura en el pedido")]
    [InlineData("CJ-240,31", "exceso de 1 ud.")]
    [InlineData("CJ-240,10,otro", "cinco campos")]
    [InlineData("CJ-240,\"10", "cinco campos")]
    public void AppliesZeroWhenSecondLineFails(string secondLine, string reason)
    {
        var csv = Csv("ALB-0186", 10) + "\r\n\r\nSUM-01,ALB-0186,PED-2026-014," + secondLine;
        var decision = Reconciler.Import(csv, PartlyReceived, _ => null);

        Assert.StartsWith("Línea 4:", decision.Message);
        Assert.Contains(reason, decision.Message);
        Assert.Equal(0, decision.ToEntry(Guid.NewGuid(), DateTimeOffset.UtcNow).Applied);
    }

    [Fact]
    public void ComparesNormalizedContentAndPreservesLineQuantities()
    {
        var csv = Csv("ALB-0186", 10) + "\nSUM-01,ALB-0186,PED-2026-014,CJ-240,30";
        var accepted = Reconciler.Import(csv, PartlyReceived, _ => null);
        var original = new AcceptedDocument(Guid.NewGuid(), accepted.Document!.CanonicalContent);

        var equivalent = "\uFEFF" + Header + "\r\n\"sum-01\",alb-0186,ped-2026-014,cj-240,030\r\n" +
            "SUM-01,ALB-0186,PED-2026-014,CJ-240,10\r\n";
        var duplicate = Reconciler.Import(equivalent, PartlyReceived, _ => original);
        var conflict = Reconciler.Import(Csv("ALB-0186", 40), PartlyReceived, _ => original);

        Assert.Equal(ImportStatus.Duplicate, duplicate.Status);
        Assert.Equal(ImportStatus.Conflict, conflict.Status);
        Assert.Equal(original.ReceiptId, duplicate.OriginalReceiptId);
        Assert.Equal(original.ReceiptId, conflict.OriginalReceiptId);
    }

    [Fact]
    public void ValidatesSeparateBalancesAcrossSkus()
    {
        var order = PartlyReceived with { Lines = [.. PartlyReceived.Lines, new("PAL-1", "Palé", 10)] };
        var csv = Csv("ALB-0186", 40) + "\nSUM-01,ALB-0186,PED-2026-014,PAL-1,10";
        var decision = Reconciler.Import(csv, order, _ => null);

        Assert.Equal(ImportStatus.Accepted, decision.Status);
        Assert.Equal(50, decision.ToEntry(Guid.NewGuid(), DateTimeOffset.UtcNow).Applied);
        Assert.Contains("Recepción completa", decision.Message);
    }

    internal static string Csv(string number, int quantity) =>
        $"{Header}\nSUM-01,{number},PED-2026-014,CJ-240,{quantity}";
}
