using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Spagoszohobook.Services;
using Spagoszohobook.Services.Cobranzas;

namespace Spagoszohobook.Tests;

public sealed class ZohoCobranzasTests
{
    private static CobranzaImportada Row => new(2, new DateOnly(2026, 10, 7), "CBME-181026", "06129044",
        "BUILDING SYSTEMS PERU S.A.C.", "FFF1-2791", "BCP ME", "USD", 160.48m, "")
        { VoucherArchivo = "FFF1-2791 BUILDING SYSTEMS PERU S.A.C. 071026.pdf" };
    private static ZohoInvoice Invoice => new("111", "FFF1-2791", "222", "Building Systems Perú SAC", "USD", 160.48m, "sent");
    private static ZohoBank Bank => new("333", "BCP dólares", "USD");
    private static ZohoBooksToken Token => new("test-token", "test-refresh", "https://www.zohoapis.com", DateTimeOffset.UtcNow.AddHours(1), "user");

    [Fact]
    public void MatchesCustomerDespitePunctuationAndAccentsAndSupportsPartialPayments()
    {
        Assert.True(ZohoCobranzasService.Evaluate(Row, Invoice, Bank, []).Ready);
        var partial = ZohoCobranzasService.Evaluate(Row, Invoice with { Balance = 200 }, Bank, []);
        Assert.True(partial.Ready);
        Assert.Contains("parcial", partial.Message);
    }

    [Theory]
    [InlineData("customer")]
    [InlineData("currency")]
    [InlineData("amount")]
    [InlineData("bank")]
    [InlineData("draft")]
    [InlineData("void")]
    public void BlocksDifferencesThatCouldApplyMoneyToTheWrongInvoice(string problem)
    {
        var invoice = problem switch
        {
            "customer" => Invoice with { Customer = "Otro cliente" },
            "currency" => Invoice with { Currency = "PEN" },
            "amount" => Invoice with { Balance = 100 },
            "draft" or "void" => Invoice with { Status = problem },
            _ => Invoice
        };
        var result = ZohoCobranzasService.Evaluate(Row, invoice, problem == "bank" ? null : Bank, []);
        Assert.False(result.Ready);
        Assert.Equal("revisar", result.Status);
    }

    [Fact]
    public void DistinguishesExistingPaymentFromZeroBalanceAndSuspiciousReference()
    {
        var payment = new ZohoPayment("444", Row.Operacion, "2026-10-07", Row.Importe);
        Assert.Equal("registrado", ZohoCobranzasService.Evaluate(Row, Invoice with { Balance = 0 }, Bank, [payment]).Status);
        Assert.Equal("sin_saldo", ZohoCobranzasService.Evaluate(Row, Invoice with { Balance = 0 }, Bank, []).Status);
        Assert.Equal("revisar", ZohoCobranzasService.Evaluate(Row, Invoice, Bank, [payment with { Amount = 1 }]).Status);
        Assert.Equal("revisar", ZohoCobranzasService.Evaluate(Row, Invoice, Bank, [payment with { Reference = "otra" }]).Status);
        Assert.Equal("no_encontrada", ZohoCobranzasService.Evaluate(Row, null, Bank, []).Status);
    }

    [Fact]
    public async Task QueriesExactInvoiceWithOrganizationAndChecksPaymentsUsingOnlyGet()
    {
        using var handler = new FakeZoho();
        var api = new ZohoCobranzasService(new HttpClient(handler));
        var result = await api.ValidateAsync(Token, "123", [Row], [new(Row.Cuenta, Row.Moneda, Bank.Id)], CancellationToken.None);
        Assert.True(Assert.Single(result).Ready);
        Assert.Equal(4, handler.Requests.Count);
        Assert.Contains(handler.Requests, x => x.Contains("invoice_number=FFF1-2791"));
        Assert.Contains(handler.Requests, x => x.Contains("/invoices/111/payments"));
    }

    [Fact]
    public async Task DoesNotMarkRowsReadyWhenTheirSumExceedsOneInvoicesBalance()
    {
        var api = new ZohoCobranzasService(new HttpClient(new FakeZoho()));
        var second = Row with { Fila = 3, Operacion = "09999", Importe = 50 };
        var result = await api.ValidateAsync(Token, "123", [Row, second], [new(Row.Cuenta, Row.Moneda, Bank.Id)], CancellationToken.None);
        Assert.All(result, x => { Assert.False(x.Ready); Assert.Contains("suma", x.Message); });
    }

    [Fact]
    public async Task BlocksRepeatedBankOperationsEvenWhenInvoiceHasEnoughBalance()
    {
        var api = new ZohoCobranzasService(new HttpClient(new FakeZoho()));
        var first = Row with { Importe = 50 };
        var second = first with { Fila = 3 };
        var result = await api.ValidateAsync(Token, "123", [first, second], [new(Row.Cuenta, Row.Moneda, Bank.Id)], CancellationToken.None);
        Assert.All(result, x => { Assert.False(x.Ready); Assert.Contains("repetida", x.Message); });
    }

    [Fact]
    public async Task DoesNotTurnAuthorizationErrorIntoInvoiceNotFound()
    {
        var api = new ZohoCobranzasService(new HttpClient(new FakeZoho { Denied = true }));
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            api.ValidateAsync(Token, "123", [Row], [], CancellationToken.None));
        Assert.Contains("403", exception.Message);
    }

    [Fact]
    public void RejectsExternalApiHostsBeforeSendingTokens()
    {
        Assert.Throws<InvalidOperationException>(() => ZohoBooksOAuthService.ApiBase(Token with { ApiDomain = "https://evil.example" }));
    }

    [Fact]
    public void RequestsPaymentCreationWithoutInvoiceModificationScopes()
    {
        var oauth = new ZohoBooksOAuthService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ZohoBooks:ClientId"] = "test", ["ZohoBooks:RedirectUri"] = "https://localhost/callback"
        }).Build());
        var url = Uri.UnescapeDataString(oauth.GetAuthorizationUrl("state"));
        Assert.Contains("ZohoBooks.invoices.READ", url);
        Assert.Contains("ZohoBooks.banking.READ", url);
        Assert.Contains("ZohoBooks.customerpayments.CREATE", url);
        Assert.Contains("ZohoBooks.customerpayments.READ", url);
        Assert.DoesNotContain("ZohoBooks.invoices.CREATE", url);
    }

    private sealed class FakeZoho : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];
        public bool Denied { get; init; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("www.zohoapis.com", request.RequestUri!.Host);
            Assert.Contains("organization_id=123", request.RequestUri.Query);
            Assert.Equal("Zoho-oauthtoken", request.Headers.Authorization!.Scheme);
            Requests.Add(request.RequestUri.ToString());
            if (Denied) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            var json = request.RequestUri.AbsolutePath switch
            {
                "/books/v3/bankaccounts" => """
                    {"code":0,"bankaccounts":[{"account_id":"333","account_name":"BCP dólares","currency_code":"USD","account_type":"bank","is_active":true}]}
                    """,
                "/books/v3/invoices" => """
                    {"code":0,"invoices":[{"invoice_id":"111","invoice_number":"FFF1-2791"},{"invoice_id":"999","invoice_number":"FFF1-27910"}],"page_context":{"has_more_page":false}}
                    """,
                "/books/v3/invoices/111" => """
                    {"code":0,"invoice":{"invoice_id":"111","invoice_number":"FFF1-2791","customer_id":"222","customer_name":"Building Systems Perú SAC","currency_code":"USD","balance":160.48,"status":"sent"}}
                    """,
                "/books/v3/invoices/111/payments" => """{"code":0,"payments":[]}""",
                _ => throw new InvalidOperationException("Petición inesperada: " + request.RequestUri.AbsolutePath)
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
