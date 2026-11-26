using System.Globalization;
using Albaran.Core;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Forms;

namespace Albaran.Demo.Pages;

public partial class Home
{
    [Inject] private HttpClient Http { get; set; } = default!;

    private Order order = DemoOrder.Create();
    private readonly List<ImportEntry> history = [];
    private readonly Dictionary<DocumentKey, AcceptedDocument> accepted = [];
    private ImportEntry? outcome;
    private string? fileError;
    private string? notice;
    private bool busy;
    private int fileVersion;
    private int Percent => 100 * order.Received / order.Ordered;

    protected override void OnInitialized() => Restore();

    private Task ImportClosing() => ImportStream(() => Http.GetStreamAsync("samples/recepcion-40.csv"));
    private Task ImportExcess() => ImportStream(() => Http.GetStreamAsync("samples/exceso-45.csv"));

    private async Task ImportFile(InputFileChangeEventArgs args)
    {
        if (args.File.Size > DeliveryCsv.MaxBytes)
        {
            outcome = null;
            notice = null;
            fileError = "El CSV supera el límite de 64 KiB.";
        }
        else
        {
            await ImportStream(() => Task.FromResult(args.File.OpenReadStream(DeliveryCsv.MaxBytes)));
        }

        fileVersion++;
    }

    private async Task ImportStream(Func<Task<Stream>> open)
    {
        if (busy) return;
        busy = true;
        outcome = null;
        fileError = null;
        notice = null;
        try
        {
            await using var stream = await open();
            var csv = await DeliveryCsv.ReadAsync(stream);
            outcome = Apply(csv, Guid.NewGuid(), DateTimeOffset.UtcNow);
        }
        catch (InvalidDataException error)
        {
            fileError = error.Message;
        }
        catch (Exception error) when (error is IOException or HttpRequestException)
        {
            fileError = "No se pudo abrir el archivo. Vuelve a intentar la importación.";
        }
        finally
        {
            busy = false;
        }
    }

    private ImportEntry Apply(string csv, Guid id, DateTimeOffset timestamp)
    {
        var decision = Reconciler.Import(csv, order, key => accepted.GetValueOrDefault(key));
        var entry = decision.ToEntry(id, timestamp);
        if (decision.Status == ImportStatus.Accepted)
        {
            var document = decision.Document!;
            var quantities = document.Lines.GroupBy(line => line.Sku)
                .ToDictionary(group => group.Key, group => group.Sum(line => line.Quantity));
            order = order with
            {
                Lines = order.Lines.Select(line => line with
                {
                    Received = line.Received + quantities.GetValueOrDefault(line.Sku)
                }).ToArray()
            };
            accepted.Add(document.Key, new(id, document.CanonicalContent));
        }

        history.Insert(0, entry);
        return entry;
    }

    private void Reset()
    {
        Restore();
        notice = "Ejemplo reiniciado. Quedan 40 ud. pendientes.";
    }

    private void Restore()
    {
        order = DemoOrder.Create();
        accepted.Clear();
        history.Clear();
        outcome = null;
        fileError = null;
        notice = null;
        fileVersion++;
        Apply(DemoOrder.InitialCsv, DemoOrder.InitialId, DemoOrder.InitialDate);
    }

    private static string Anchor(Guid id) => $"recepcion-{id:N}";
    private static string DateLabel(DateTimeOffset timestamp) =>
        timestamp.UtcDateTime.ToString("dd MMM yyyy · HH:mm 'UTC'", CultureInfo.GetCultureInfo("es-ES"));

    private static string StatusLabel(ImportStatus status) => status switch
    {
        ImportStatus.Accepted => "Aceptado",
        ImportStatus.Duplicate => "Duplicado",
        ImportStatus.Conflict => "Conflicto",
        ImportStatus.Excess => "Exceso",
        _ => "Inválido"
    };

    private static string Tone(ImportStatus status) => status switch
    {
        ImportStatus.Accepted => "positive",
        ImportStatus.Duplicate => "neutral",
        _ => "attention"
    };
}
