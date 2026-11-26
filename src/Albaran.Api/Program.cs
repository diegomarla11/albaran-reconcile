using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Albaran.Api;
using Albaran.Core;

var builder = WebApplication.CreateBuilder(args);
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));

var database = builder.Configuration["Warehouse:DatabasePath"] ?? ".data/albaran.db";
var store = new ReceiptStore(Path.GetFullPath(database, builder.Environment.ContentRootPath));
store.Initialize();

var app = builder.Build();

app.MapGet("/api/orders/{number}", (string number) =>
    number == DemoOrder.Create().Number ? Results.Ok(store.GetState()) : Results.NotFound());

app.MapPost("/api/receipts/import", async (HttpRequest request, CancellationToken cancellationToken) =>
{
    if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) ||
        !string.Equals(mediaType.MediaType, "text/csv", StringComparison.OrdinalIgnoreCase))
        return Results.Problem(statusCode: 415, detail: "Envía el contenido del CSV con Content-Type: text/csv.");

    if (request.ContentLength > DeliveryCsv.MaxBytes)
        return Results.Problem(statusCode: 413, detail: "El CSV supera el límite de 64 KiB.");

    string csv;
    try
    {
        csv = await DeliveryCsv.ReadAsync(request.Body, cancellationToken);
    }
    catch (InvalidDataException error)
    {
        var status = error.InnerException is null ? 413 : 400;
        return Results.Problem(statusCode: status, detail: error.Message);
    }

    var entry = store.Import(csv);
    var code = entry.Status switch
    {
        ImportStatus.Accepted => 201,
        ImportStatus.Duplicate => 200,
        ImportStatus.Conflict => 409,
        _ => 422
    };
    return Results.Json(entry, statusCode: code);
});

app.Run();

public partial class Program;
