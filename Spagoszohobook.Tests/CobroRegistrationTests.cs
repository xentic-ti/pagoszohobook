using Spagoszohobook.Services;
using Spagoszohobook.Services.Cobranzas;
using System.Net;
using System.Text;
using System.Text.Json;

namespace Spagoszohobook.Tests;

public sealed class CobroRegistrationTests
{
    private static readonly CobranzaImportada Row = new(2, new DateOnly(2026, 10, 7), "CBME-18", "06129044",
        "Cliente", "FFF1-2791", "BCP", "USD", 160.48m, "")
        { VoucherArchivo = "voucher.pdf", VoucherDriveId = "drive", VoucherItemId = "item" };
    private static readonly CobroIntent Intent = new("123", "Demo", Row, "111", "222", "333", "BCP USD", "banktransfer");
    private static readonly ZohoBooksToken Token = new("test", "refresh", "https://www.zohoapis.com", DateTimeOffset.UtcNow.AddHours(1), "user");

    [Fact]
    public async Task StoresPaymentBeforeAttachmentAndDoubleSubmissionDoesNotCreateAnotherPayment()
    {
        var f = new Fixture();
        var first = await f.Service.RegisterAsync(Intent, "user", Token, default);
        var again = await f.Service.RegisterAsync(Intent, "user", Token, default);
        Assert.Equal("Completo", first.State);
        Assert.Equal("444", again.PaymentId);
        Assert.Equal(1, f.Api.Creates);
        Assert.Equal(1, f.Api.Attachments);
        Assert.True(f.Api.PaymentSavedBeforeAttachment);
        Assert.Contains("Creando", f.Journal.States);
        Assert.Contains("PagoCreado", f.Journal.States);
    }

    [Fact]
    public async Task RejectedAttachmentCanBeRetriedAfterRestartWithoutCreatingPaymentAgain()
    {
        var f = new Fixture();
        f.Api.RejectAttachment = true;
        var failed = await f.Service.RegisterAsync(Intent, "user", Token, default);
        Assert.Equal("AdjuntoPendiente", failed.State);
        Assert.Equal("444", failed.PaymentId);
        f.Api.RejectAttachment = false;
        var restarted = new CobroRegistrationService(f.Journal, f.Validator, f.Api, f.Pdf);
        var done = await restarted.RegisterAsync(Intent, "user", Token, default);
        Assert.Equal("Completo", done.State);
        Assert.Equal(1, f.Api.Creates);
        Assert.Equal(2, f.Api.Attachments);
        Assert.Equal(1, f.Validator.Calls);
    }

    [Fact]
    public async Task AmbiguousCreationIsRecoveredInsteadOfReposted()
    {
        var f = new Fixture();
        f.Api.CreateTimeout = true;
        var pending = await f.Service.RegisterAsync(Intent, "user", Token, default);
        Assert.Equal("Revision", pending.State);
        Assert.Null(pending.PaymentId);
        f.Api.Recovered = "444";
        var recovered = await f.Service.RegisterAsync(Intent, "user", Token, default);
        Assert.Equal("Completo", recovered.State);
        Assert.Equal(1, f.Api.Creates);
    }

    [Fact]
    public async Task AmbiguousCreationWithoutProofIsNeverAutomaticallyRepeated()
    {
        var f = new Fixture();
        f.Api.CreateTimeout = true;
        await f.Service.RegisterAsync(Intent, "user", Token, default);
        var retry = await f.Service.RegisterAsync(Intent, "user", Token, default);
        Assert.Equal("Revision", retry.State);
        Assert.Equal(1, f.Api.Creates);
        Assert.Equal(0, f.Api.Attachments);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PdfFailureOrChangedBalanceStopsBeforeCreatingPayment(bool pdfFailure)
    {
        var f = new Fixture();
        f.Pdf.Fails = pdfFailure;
        f.Validator.Ready = pdfFailure;
        var result = await f.Service.RegisterAsync(Intent, "user", Token, default);
        Assert.Equal("Preparado", result.State);
        Assert.Equal(0, f.Api.Creates);
    }

    [Fact]
    public async Task ChangedPdfAfterConfirmationStopsBeforeCreatingPayment()
    {
        var f = new Fixture();
        var result = await f.Service.RegisterAsync(Intent with { ExpectedPdfHash = "different" }, "user", Token, default);
        Assert.Equal("Preparado", result.State);
        Assert.Contains("PDF cambió", result.Message);
        Assert.Equal(0, f.Api.Creates);
    }

    [Fact]
    public async Task UnknownAttachmentResultIsCheckedAndNotBlindlyReuploaded()
    {
        var f = new Fixture();
        f.Api.AttachmentTimeout = true;
        var first = await f.Service.RegisterAsync(Intent, "user", Token, default);
        Assert.Equal("Adjuntando", first.State);
        f.Api.Presence = AttachmentPresence.Unknown;
        var unknown = await f.Service.RegisterAsync(Intent, "user", Token, default);
        Assert.Equal("Adjuntando", unknown.State);
        Assert.Equal(1, f.Api.Attachments);
        f.Api.Presence = AttachmentPresence.Matching;
        var verified = await f.Service.RegisterAsync(Intent, "user", Token, default);
        Assert.Equal("Completo", verified.State);
        Assert.Equal(1, f.Api.Attachments);
    }

    [Fact]
    public async Task ChangedAmountForSameBankOperationIsBlockedAcrossImports()
    {
        var f = new Fixture();
        await f.Service.RegisterAsync(Intent, "user", Token, default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.RegisterAsync(
            Intent with { Row = Row with { Importe = 999, Fila = 9 } }, "user", Token, default));
        Assert.Equal(1, f.Api.Creates);
        Assert.NotEqual(CobroRegistrationService.Key(Intent), CobroRegistrationService.Key(Intent with { OrganizationId = "999" }));
    }

    [Fact]
    public async Task WrongSessionCannotRegisterPayment()
    {
        var f = new Fixture();
        await Assert.ThrowsAsync<InvalidOperationException>(() => f.Service.RegisterAsync(Intent, "another-user", Token, default));
        Assert.Equal(0, f.Api.Creates);
    }

    [Fact]
    public async Task NewConfirmationUpdatesBalanceMetadataOnlyBeforeARequestHasBeenSent()
    {
        var f = new Fixture();
        var stale = Intent with { InvoiceBalance = 999m };
        var first = await f.Service.RegisterAsync(stale, "user", Token, default);
        Assert.Equal("Preparado", first.State);
        Assert.Equal(0, f.Api.Creates);
        var updated = await f.Service.RegisterAsync(Intent with { InvoiceBalance = Row.Importe }, "user", Token, default);
        Assert.Equal("Completo", updated.State);
        Assert.Equal(Row.Importe, updated.Intent.InvoiceBalance);
        Assert.Equal(1, f.Api.Creates);
    }

    [Fact]
    public async Task ApiSendsOnePaymentWithCorrectApplicationAccountAndReference()
    {
        using var handler = new CaptureHandler();
        var api = new ZohoCobroApi(new HttpClient(handler));
        var id = await api.CreateAsync(Token, Intent, FakeValidator.Invoice, "key", default);
        Assert.Equal("444", id);
        using var json = JsonDocument.Parse(handler.Body!);
        Assert.Equal("banktransfer", json.RootElement.GetProperty("payment_mode").GetString());
        Assert.Equal(Row.Importe, json.RootElement.GetProperty("amount").GetDecimal());
        Assert.Equal(Row.Operacion, json.RootElement.GetProperty("reference_number").GetString());
        Assert.Equal("333", json.RootElement.GetProperty("account_id").GetString());
        Assert.Equal("111", json.RootElement.GetProperty("invoices")[0].GetProperty("invoice_id").GetString());
        Assert.Equal(Row.Importe, json.RootElement.GetProperty("invoices")[0].GetProperty("amount_applied").GetDecimal());
        Assert.Contains("XENTIC:key", json.RootElement.GetProperty("description").GetString());
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ApiDoesNotAutomaticallyRepeatPaymentPostOnServerFailure()
    {
        using var handler = new CaptureHandler { Fail = true };
        var api = new ZohoCobroApi(new HttpClient(handler));
        await Assert.ThrowsAsync<InvalidOperationException>(() => api.CreateAsync(Token, Intent, FakeValidator.Invoice, "key", default));
        Assert.Equal(1, handler.Calls);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string? Body { get; private set; }
        public bool Fail { get; init; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("/books/v3/customerpayments", request.RequestUri!.AbsolutePath);
            Assert.Contains("organization_id=123", request.RequestUri.Query);
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(Fail ? HttpStatusCode.InternalServerError : HttpStatusCode.Created)
                { Content = new StringContent("""{"code":0,"payment":{"payment_id":"444"}}""", Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Fixture
    {
        public MemoryJournal Journal { get; } = new();
        public FakeValidator Validator { get; } = new();
        public FakePdf Pdf { get; } = new();
        public FakeApi Api { get; }
        public CobroRegistrationService Service { get; }
        public Fixture() { Api = new(Journal); Service = new(Journal, Validator, Api, Pdf); }
    }
    private sealed class FakeValidator : IZohoCobroValidator
    {
        public static ZohoInvoice Invoice => new("111", Row.Documento, "222", Row.Cliente, "USD", Row.Importe, "sent");
        public bool Ready { get; set; } = true;
        public int Calls { get; private set; }
        public Task<IReadOnlyList<CobranzaValidation>> ValidateAsync(ZohoBooksToken token, string org, IReadOnlyList<CobranzaImportada> rows,
            IReadOnlyList<BankMapping> maps, CancellationToken ct)
        { Calls++; return Task.FromResult<IReadOnlyList<CobranzaValidation>>([new(rows[0].Fila, Ready ? "listo" : "revisar", "Saldo revisado", Invoice, "333", "BCP USD")]); }
    }
    private sealed class FakePdf : ICobroPdfSource
    {
        public bool Fails { get; set; }
        public Task<byte[]> DownloadAsync(CobranzaImportada row, CancellationToken ct) =>
            Fails ? throw new InvalidOperationException("SharePoint 403") : Task.FromResult(Encoding.UTF8.GetBytes("%PDF-test"));
    }
    private sealed class FakeApi(MemoryJournal journal) : IZohoCobroApi
    {
        public int Creates { get; private set; }
        public int Attachments { get; private set; }
        public bool PaymentSavedBeforeAttachment { get; private set; }
        public bool RejectAttachment { get; set; }
        public bool AttachmentTimeout { get; set; }
        public bool CreateTimeout { get; set; }
        public string? Recovered { get; set; }
        public AttachmentPresence Presence { get; set; } = AttachmentPresence.Missing;
        public Task<string> CreateAsync(ZohoBooksToken token, CobroIntent intent, ZohoInvoice invoice, string key, CancellationToken ct)
        { Creates++; Assert.Equal("Creando", journal.Entries[key].State); return CreateTimeout ? throw new TaskCanceledException() : Task.FromResult("444"); }
        public Task<string?> RecoverAsync(ZohoBooksToken token, CobroIntent intent, string key, CancellationToken ct) => Task.FromResult(Recovered);
        public Task<AttachmentPresence> InspectAttachmentAsync(ZohoBooksToken token, CobroIntent intent, string id, string fileName, CancellationToken ct) => Task.FromResult(Presence);
        public Task AttachAsync(ZohoBooksToken token, CobroIntent intent, string id, byte[] pdf, string fileName, CancellationToken ct)
        {
            Attachments++;
            PaymentSavedBeforeAttachment = journal.Entries[CobroRegistrationService.Key(intent)].PaymentId == id;
            if (RejectAttachment) throw new ZohoRejectedException("HTTP 403");
            if (AttachmentTimeout) throw new TaskCanceledException();
            return Task.CompletedTask;
        }
    }
    private sealed class MemoryJournal : ICobroJournal
    {
        public Dictionary<string, CobroEntry> Entries { get; } = [];
        public List<string> States { get; } = [];
        public Task<ICobroLease> LockAsync(string key, CancellationToken ct) => Task.FromResult<ICobroLease>(new Lease(this, key));
        public Task<IReadOnlyList<CobroEntry>> ListAsync(string user, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<CobroEntry>>(Entries.Values.Where(x => x.User == user).ToArray());
        private sealed class Lease(MemoryJournal store, string key) : ICobroLease
        {
            public Task<CobroEntry?> ReadAsync(CancellationToken ct) => Task.FromResult(store.Entries.GetValueOrDefault(key));
            public Task SaveAsync(CobroEntry entry, CancellationToken ct)
            { store.Entries[key] = entry; store.States.Add(entry.State); return Task.CompletedTask; }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
