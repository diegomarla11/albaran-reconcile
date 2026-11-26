using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Albaran.Api;
using Albaran.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using static Albaran.Tests.ReconciliationTests;

namespace Albaran.Tests;

public sealed class SqliteImportTests : IDisposable
{
    private const string OrderUrl = "/api/orders/PED-2026-014";
    private const string ImportUrl = "/api/receipts/import";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private readonly string folder = Path.Combine(Path.GetTempPath(), "albaran-" + Guid.NewGuid().ToString("N"));
    private readonly WebApplicationFactory<Program> factory;
    private string Database => Path.Combine(folder, "test.db");

    public SqliteImportTests()
    {
        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("Warehouse:DatabasePath", Database));
    }

    [Fact]
    public async Task SeedsPartialReceiptAndPersistsExactClosureAcrossRestarts()
    {
        using var client = factory.CreateClient();
        var initial = await GetState(client);
        Assert.Equal(100, initial.Order.Ordered);
        Assert.Equal(60, initial.Order.Received);
        Assert.Equal(40, initial.Order.Pending);
        Assert.Equal("ALB-0185", Assert.Single(initial.History).DocumentNumber);
        AssertStored(60, 1, 1);

        var close = await Import(client, Csv("ALB-0186", 40));
        Assert.Equal(HttpStatusCode.Created, close.Code);
        Assert.Equal(40, close.Entry.Applied);
        AssertStored(100, 2, 2);
        var reopened = new ReceiptStore(Database);
        reopened.Initialize();
        var final = reopened.GetState();
        Assert.Equal(100, final.Order.Received);
        Assert.Equal(0, final.Order.Pending);
        Assert.Equal(new[] { 40, 60 }, final.History.Select(item => item.Applied));
        AssertStored(100, 2, 2);
    }

    [Fact]
    public async Task RecordsDuplicateAndConflictWithTheOriginalReceiptId()
    {
        using var client = factory.CreateClient();
        var first = await Import(client, Csv("ALB-0186", 40));
        var duplicate = await Import(client, Csv("ALB-0186", 40));
        var conflict = await Import(client, Csv("ALB-0186", 39));

        Assert.Equal(HttpStatusCode.Created, first.Code);
        Assert.Equal(HttpStatusCode.OK, duplicate.Code);
        Assert.Equal(HttpStatusCode.Conflict, conflict.Code);
        Assert.Equal(ImportStatus.Duplicate, duplicate.Entry.Status);
        Assert.Equal(ImportStatus.Conflict, conflict.Entry.Status);
        Assert.Equal(first.Entry.Id, duplicate.Entry.OriginalReceiptId);
        Assert.Equal(first.Entry.Id, conflict.Entry.OriginalReceiptId);
        Assert.Equal(0, duplicate.Entry.Applied);
        Assert.Equal(0, conflict.Entry.Applied);
        AssertStored(100, 2, 4);
    }

    [Fact]
    public async Task RejectsExcessThenAllowsCorrectedDelivery()
    {
        using var client = factory.CreateClient();
        var rejected = await Import(client, Csv("ALB-0187", 45));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.Code);
        Assert.Equal(ImportStatus.Excess, rejected.Entry.Status);
        Assert.Equal(45, rejected.Entry.Declared);
        Assert.Contains("exceso de 5 ud.", rejected.Entry.Message);
        Assert.Equal(0, rejected.Entry.Applied);
        AssertStored(60, 1, 2);

        Assert.Equal(HttpStatusCode.Created, (await Import(client, Csv("ALB-0187", 40))).Code);
        AssertStored(100, 2, 3);
    }

    [Theory]
    [InlineData("SIN-SKU,15", ImportStatus.Invalid, "no figura")]
    [InlineData("CJ-240,-15", ImportStatus.Invalid, "entero positivo")]
    [InlineData("CJ-240,16", ImportStatus.Excess, "exceso de 1 ud.")]
    public async Task InvalidSecondLineRollsBackTheWholeDocument(string line, ImportStatus status, string reason)
    {
        using var client = factory.CreateClient();
        var result = await Import(client, Csv("ALB-0188", 25) + "\nSUM-01,ALB-0188,PED-2026-014," + line);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, result.Code);
        Assert.Equal(status, result.Entry.Status);
        Assert.StartsWith("Línea 3:", result.Entry.Message);
        Assert.Contains(reason, result.Entry.Message);
        Assert.Equal(0, result.Entry.Applied);
        Assert.Equal(60, (await GetState(client)).Order.Received);
        AssertStored(60, 1, 2);
    }

    [Fact]
    public async Task ConcurrentIdenticalRequestsSaveOnlyOneReceipt()
    {
        using var client = factory.CreateClient();
        var csv = Csv("ALB-0186", 40);
        var results = await ImportConcurrently(client, csv, csv);

        var accepted = Assert.Single(results, result => result.Code == HttpStatusCode.Created);
        var duplicate = Assert.Single(results, result => result.Code == HttpStatusCode.OK);
        Assert.Equal(ImportStatus.Duplicate, duplicate.Entry.Status);
        Assert.Equal(accepted.Entry.Id, duplicate.Entry.OriginalReceiptId);
        AssertStored(100, 2, 3);
    }

    [Fact]
    public async Task ConcurrentDifferentReceiptsCannotUseTheSamePendingBalance()
    {
        using var client = factory.CreateClient();
        var results = await ImportConcurrently(client, Csv("ALB-0186", 40), Csv("ALB-0187", 40));

        Assert.Single(results, result => result.Code == HttpStatusCode.Created);
        var rejected = Assert.Single(results, result => result.Code == HttpStatusCode.UnprocessableEntity);
        Assert.Equal(ImportStatus.Excess, rejected.Entry.Status);
        AssertStored(100, 2, 3);
    }

    [Fact]
    public async Task SqliteItselfEnforcesUniqueSupplierAndDocumentNumber()
    {
        using var client = factory.CreateClient();
        var initial = Assert.Single((await GetState(client)).History);
        using var connection = OpenDatabase();
        using var command = connection.CreateCommand();
        var id = Guid.NewGuid();
        command.CommandText = """
            INSERT INTO import_attempts (id, order_number, timestamp, status, message, applied)
            VALUES ($id, 'PED-2026-014', '2026-11-26', 'Accepted', 'test', 0);
            INSERT INTO receipt_documents (id, supplier, number, order_number, canonical_content)
            SELECT $id, supplier, number, order_number, canonical_content
            FROM receipt_documents WHERE id = $original;
            """;
        using var transaction = connection.BeginTransaction();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", id);
        command.Parameters.AddWithValue("$original", initial.Id);
        var error = Assert.Throws<SqliteException>(() => command.ExecuteNonQuery());
        Assert.Equal(2067, error.SqliteExtendedErrorCode);
        transaction.Rollback();
        AssertStored(60, 1, 1);
    }

    [Fact]
    public async Task DatabaseWriteFailureRollsBackReceiptAndAuditEntry()
    {
        using var client = factory.CreateClient();
        using (var connection = OpenDatabase())
        using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                CREATE TRIGGER reject_test_line BEFORE INSERT ON receipt_lines
                BEGIN SELECT RAISE(ABORT, 'test rollback'); END;
                """;
            command.ExecuteNonQuery();
        }

        var store = new ReceiptStore(Database);
        Assert.Throws<SqliteException>(() => store.Import(Csv("ALB-0186", 40)));
        Assert.Equal(60, (await GetState(client)).Order.Received);
        AssertStored(60, 1, 1);
    }

    [Fact]
    public async Task RejectsOversizedCsvBeforeWritingAnything()
    {
        using var client = factory.CreateClient();
        using var response = await client.PostAsync(ImportUrl,
            new StringContent(new string('1', DeliveryCsv.MaxBytes + 1), Encoding.UTF8, "text/csv"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        AssertStored(60, 1, 1);
    }

    private void AssertStored(int quantity, int documents, int attempts)
    {
        using var connection = OpenDatabase();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT (SELECT SUM(quantity) FROM receipt_lines),
                   (SELECT COUNT(*) FROM receipt_documents),
                   (SELECT COUNT(*) FROM import_attempts),
                   (SELECT SUM(applied) FROM import_attempts);
            """;
        using var row = command.ExecuteReader();
        Assert.True(row.Read());
        Assert.Equal(quantity, row.GetInt32(0));
        Assert.Equal(documents, row.GetInt32(1));
        Assert.Equal(attempts, row.GetInt32(2));
        Assert.Equal(quantity, row.GetInt32(3));
    }

    private SqliteConnection OpenDatabase()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Database,
            Mode = SqliteOpenMode.ReadWrite,
            ForeignKeys = true,
            Pooling = false
        }.ToString());
        connection.Open();
        return connection;
    }

    private static async Task<OrderState> GetState(HttpClient client) =>
        (await client.GetFromJsonAsync<OrderState>(OrderUrl, Json))!;

    private static async Task<(HttpStatusCode Code, ImportEntry Entry)> Import(HttpClient client, string csv)
    {
        using var content = new StringContent(csv, Encoding.UTF8, "text/csv");
        using var response = await client.PostAsync(ImportUrl, content);
        var entry = await response.Content.ReadFromJsonAsync<ImportEntry>(Json);
        return (response.StatusCode, entry!);
    }

    private static async Task<(HttpStatusCode Code, ImportEntry Entry)[]> ImportConcurrently(
        HttpClient client, string first, string second)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new CountdownEvent(2);

        Task<(HttpStatusCode, ImportEntry)> Send(string csv) => Task.Run(async () =>
        {
            ready.Signal();
            await start.Task;
            return await Import(client, csv);
        });

        using (ready)
        {
            var firstRequest = Send(first);
            var secondRequest = Send(second);
            var bothReady = ready.Wait(TimeSpan.FromSeconds(10));
            start.SetResult();
            var results = await Task.WhenAll(firstRequest, secondRequest);
            Assert.True(bothReady);
            return results;
        }
    }

    public void Dispose()
    {
        factory.Dispose();
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
    }
}
