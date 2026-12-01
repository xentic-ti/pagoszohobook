using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Identity.Web;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Spagoszohobook.Models;
using Spagoszohobook.Services;
using Spagoszohobook.Services.Cobranzas;
using Spagoszohobook.Services.Documents;

namespace Spagoszohobook.Controllers;

[Authorize(Policy = GraphDelegated.PolicyName)]
[AuthorizeForScopes(Scopes = ["User.Read", "Sites.ReadWrite.All", "Files.ReadWrite.All"])]
public sealed class CobranzasController(
    GraphAuthStatus authStatus, IUserContext user,
    SharePointCobranzasImportService importer, IMemoryCache cache,
    ZohoBooksSessionService zohoSession, ZohoBooksOAuthService zohoOAuth, ZohoCobranzasService zoho,
    CobroRegistrationService registration, ICobroJournal journal, SqlCobranzaImports imports) : Controller
{

    [HttpGet]
    public async Task<IActionResult> Index(string? folderId, string? voucher, string? operacion, string? cliente, string? estado,
        CancellationToken cancellationToken, string? organizationId = null)
    {
        if (!authStatus.IsGraphMode || !user.IsAuthenticated || string.IsNullOrWhiteSpace(user.UserKey))
            return View(new CobranzasPageModel { Error = "Inicia sesión y activa Microsoft Graph para leer cobranzas de SharePoint." });
        var (contents, listError) = await importer.BrowseAsync(folderId, cancellationToken);
        IReadOnlyList<CobranzaImportResult> savedImports = [];
        string? importError = null;
        try { savedImports = await imports.ListAsync(user.UserKey!, cancellationToken); }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException) { importError = "No se pudieron consultar las importaciones guardadas en SQL."; }
        var cached = cache.Get<CobranzaImportResult>(CacheKey()) ?? savedImports.FirstOrDefault(x => x.FolderId == contents?.CurrentFolder.ItemId);
        if (cached is not null) cache.Set(CacheKey(), cached, TimeSpan.FromHours(2));
        var snapshot = cached is not null && contents is not null && cached.FolderId == contents.CurrentFolder.ItemId
            ? cached : null;
        var all = snapshot?.Rows ?? [];
        IReadOnlyList<CobroEntry> registrations = [];
        string? registrationMessage = null;
        try { registrations = await journal.ListAsync(user.UserKey!, cancellationToken); }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        { registrationMessage = ex is SqlException ? "No se pudo consultar el historial de pagos en SQL Server. El registro de pagos requiere esta conexión." : ex.Message; }
        IReadOnlyList<ZohoBooksOrganization> organizations = [];
        IReadOnlyList<ZohoBank> banks = [];
        string? zohoMessage = null;
        if (all.Count > 0)
        {
            try
            {
                var token = await zohoSession.GetAsync(cancellationToken);
                if (token is null) zohoMessage = "Conecta con Zoho Books para validar las facturas y las cuentas de depósito.";
                else
                {
                    organizations = await zohoOAuth.ListOrganizationsAsync(token, cancellationToken);
                    organizationId ??= snapshot?.Validation?.OrganizationId
                        ?? (organizations.Count == 1 ? organizations[0].Id : null);
                    if (organizationId is not null && organizations.Any(x => x.Id == organizationId))
                        banks = await zoho.BanksAsync(token, organizationId, cancellationToken);
                    else organizationId = null;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException or SqlException)
            { zohoMessage = ex is TaskCanceledException ? "Zoho no respondió a tiempo." : ex.Message; }
        }
        var validation = snapshot?.Validation is { } checkedBatch && checkedBatch.OrganizationId == organizationId ? checkedBatch : null;
        var mappings = all.Select(x => (x.Cuenta, x.Moneda)).Distinct().Select(x => new BankMapping(x.Cuenta, x.Moneda,
            validation?.Mappings.FirstOrDefault(m => m.Account == x.Cuenta && m.Currency == x.Moneda)?.BankId ?? "")).ToArray();
        var filtered = all.Where(x =>
            (string.IsNullOrWhiteSpace(voucher) || x.Voucher.Contains(voucher, StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrWhiteSpace(operacion) || x.Operacion.Contains(operacion, StringComparison.OrdinalIgnoreCase)) &&
            (string.IsNullOrWhiteSpace(cliente) || x.Cliente.Contains(cliente, StringComparison.OrdinalIgnoreCase)) &&
            (estado switch
            {
                "observado" => !x.EsValida || validation?.Rows.Any(v => v.Row == x.Fila && !v.Ready && v.Status != "registrado") == true,
                "pendiente" => x.EsValida && validation?.Rows.Any(v => v.Row == x.Fila) != true,
                "listo" => validation?.Rows.Any(v => v.Row == x.Fila && v.Ready) == true,
                "registrado" => validation?.Rows.Any(v => v.Row == x.Fila && v.Status == "registrado") == true,
                _ => true
            })).Take(200).ToArray();
        return View(new CobranzasPageModel
        {
            Imports = savedImports, ImportError = importError,
            Contents = contents,
            Registrations = registrations, RegistrationMessage = registrationMessage,
            ImportId = snapshot?.ImportId,
            Organizations = organizations, OrganizationId = organizationId,
            Banks = banks, Mappings = mappings, Validation = validation, ZohoMessage = zohoMessage,
            FolderId = contents?.CurrentFolder.ItemId ?? folderId ?? "root",
            SourceName = snapshot?.Excel ?? "",
            SourcePath = snapshot?.FolderPath ?? "",
            VoucherFolderPath = snapshot?.VoucherFolderPath ?? "",
            VoucherFiles = snapshot?.VoucherFiles ?? [],
            Rows = filtered,
            Total = all.Count,
            Pending = all.Count(x => x.EsValida && validation?.Rows.Any(v => v.Row == x.Fila) != true),
            Ready = validation?.Rows.Count(x => x.Ready) ?? 0,
            AlreadyRegistered = validation?.Rows.Count(x => x.Status == "registrado") ?? 0,
            Observed = validation is null ? all.Count(x => !x.EsValida) : validation.Rows.Count(x => !x.Ready && x.Status != "registrado"),
            Voucher = voucher,
            Operacion = operacion,
            Cliente = cliente,
            Estado = estado,
            Message = TempData["CobranzasMessage"] as string,
            Error = (TempData["CobranzasError"] as string) ?? listError
        });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Importar(
        string? folderId, string? workbookId, string? voucherFolderId, CancellationToken cancellationToken)
    {
        if (!authStatus.IsGraphMode || !user.IsAuthenticated || string.IsNullOrWhiteSpace(user.UserKey))
            return RedirectToAction(nameof(Index));
        try
        {
            var (result, error) = await importer.ImportAsync(folderId, workbookId, voucherFolderId, cancellationToken);
            if (result is null) TempData["CobranzasError"] = error;
            else
            {
                await imports.SaveAsync(user.UserKey!, result, cancellationToken);
                cache.Set(CacheKey(), result, TimeSpan.FromHours(2));
                TempData["CobranzasMessage"] = $"Se leyeron {result.Rows.Count} cobranzas de {result.FolderPath}. Revisa los comprobantes y observaciones.";
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException or SqlException or InvalidOperationException)
        {
            TempData["CobranzasError"] = ex is SqlException ? "No se pudo guardar la importación en SQL. Revisa la conexión y vuelve a analizar." : ex is InvalidDataException or InvalidOperationException ? ex.Message : "El Excel de SharePoint no tiene un formato válido.";
        }
        return RedirectToAction(nameof(Index), new { folderId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RetomarImportacion(Guid importId, CancellationToken ct)
    {
        var saved = (await imports.ListAsync(user.UserKey!, ct)).SingleOrDefault(x => x.ImportId == importId);
        if (saved is null) return NotFound();
        // La validación guardada es informativa; PrepararPago vuelve a consultar Zoho.
        cache.Set(CacheKey(), saved, TimeSpan.FromHours(2));
        return RedirectToAction(nameof(Index), new { folderId = saved.FolderId, organizationId = saved.Validation?.OrganizationId });
    }

    private async Task<CobranzaImportResult?> GetImportAsync(Guid id, CancellationToken ct)
    {
        var current = cache.Get<CobranzaImportResult>(CacheKey());
        if (current?.ImportId == id) return current;
        var saved = (await imports.ListAsync(user.UserKey!, ct)).SingleOrDefault(x => x.ImportId == id);
        if (saved is not null) cache.Set(CacheKey(), saved, TimeSpan.FromHours(2));
        return saved;
    }

    private string CacheKey() => "Cobranzas:Importacion:" + user.UserKey;

    [HttpGet]
    public async Task<IActionResult> PrepararPago(Guid importId, int rowNumber, string organizationId,
        string paymentMode = "banktransfer", CancellationToken cancellationToken = default)
    {
        string? folderId = null;
        try
        {
            var snapshot = await GetImportAsync(importId, cancellationToken)
                ?? throw new InvalidOperationException("La importación expiró. Vuelve a leer y validar el Excel.");
            folderId = snapshot.FolderId;
            if (snapshot.ImportId != importId || snapshot.Validation?.OrganizationId != organizationId)
                throw new InvalidOperationException("La importación o la organización cambió. Vuelve a validar.");
            var check = snapshot.Validation.Rows.SingleOrDefault(x => x.Row == rowNumber);
            if (check?.Ready != true || check.Invoice is null || check.BankId is null)
                throw new InvalidOperationException("Solo se pueden registrar filas listas para registrar.");
            if (paymentMode is not ("banktransfer" or "bankremittance" or "check" or "cash" or "others"))
                throw new InvalidOperationException("Selecciona una forma de pago válida.");
            var token = await AuthorizedToken(organizationId, cancellationToken);
            var row = snapshot.Rows.Single(x => x.Fila == rowNumber);
            var fresh = (await zoho.ValidateAsync(token, organizationId, [row], snapshot.Validation.Mappings, cancellationToken)).Single();
            if (!fresh.Ready || fresh.Invoice?.Id != check.Invoice.Id || fresh.BankId != check.BankId)
                throw new InvalidOperationException("La factura requiere otra revisión: " + fresh.Message);
            await journal.ListAsync(user.UserKey!, cancellationToken); // SQL debe estar listo antes de confirmar.
            var pdf = await registration.ReadPdfAsync(row, cancellationToken);
            var bank = (await zoho.BanksAsync(token, organizationId, cancellationToken)).Single(x => x.Id == fresh.BankId);
            var intent = new CobroIntent(organizationId, snapshot.Validation.OrganizationName, row,
                fresh.Invoice.Id, fresh.Invoice.CustomerId, fresh.BankId!, fresh.BankName!, paymentMode,
                fresh.Invoice.ExchangeRate, CobroRegistrationService.Hash(pdf), InvoiceTotal: fresh.Invoice.Total,
                InvoiceDate: fresh.Invoice.IssueDate, BankNumber: bank.Number, BankInstitution: bank.Institution,
                InvoiceBalance: fresh.Invoice.Balance);
            intent = await journal.PrepareAsync(intent, cancellationToken);
            var confirmationId = Guid.NewGuid();
            cache.Set(ConfirmationKey(confirmationId), intent, TimeSpan.FromMinutes(10));
            return View("ConfirmarPago", new ConfirmarCobroModel(confirmationId, intent, fresh.Invoice.Balance, folderId, importId));
        }
        catch (Exception ex) when (PaymentError(ex))
        { TempData["CobranzasError"] = PaymentMessage(ex); }
        return RedirectToAction(nameof(Index), new { folderId, organizationId });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RegistrarPago(Guid confirmationId, bool confirmed, string? issuerRuc, string? notes, CancellationToken cancellationToken)
    {
        if (!confirmed) return BadRequest("Confirma los datos del pago antes de continuar.");
        var intent = cache.Get<CobroIntent>(ConfirmationKey(confirmationId));
        if (intent is null)
        {
            TempData["CobranzasError"] = "La confirmación expiró o ya fue utilizada. Revisa el historial antes de preparar el pago otra vez.";
            return RedirectToAction(nameof(Index));
        }
        if (string.IsNullOrWhiteSpace(intent.IssuerRuc)) intent = intent with { IssuerRuc = issuerRuc?.Trim() };
        intent = intent with { Notes = notes?.Trim() };
        cache.Remove(ConfirmationKey(confirmationId));
        return await RunRegistration(intent, cancellationToken);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ReintentarPago(string key, CancellationToken cancellationToken)
    {
        CobroIntent? intent = null;
        try
        {
            if (key.Length != 64 || !key.All(Uri.IsHexDigit)) return BadRequest();
            await using (var lease = await journal.LockAsync(key, cancellationToken))
            {
                var entry = await lease.ReadAsync(cancellationToken);
                if (entry is null || entry.User != user.UserKey) return NotFound();
                intent = entry.Intent;
            }
        }
        catch (Exception ex) when (PaymentError(ex))
        { TempData["CobranzasError"] = PaymentMessage(ex); }
        return intent is null ? RedirectToAction(nameof(Index)) : await RunRegistration(intent, cancellationToken);
    }

    private async Task<IActionResult> RunRegistration(CobroIntent intent, CancellationToken ct)
    {
        try
        {
            var token = await AuthorizedToken(intent.OrganizationId, ct);
            var result = await registration.RegisterAsync(intent, user.UserKey!, token, ct);
            TempData[result.State == "Completo" ? "CobranzasMessage" : "CobranzasError"] = result.Message;
            var snapshot = cache.Get<CobranzaImportResult>(CacheKey());
            if (snapshot?.Validation is { } validation && validation.OrganizationId == intent.OrganizationId)
            {
                var changed = validation.Rows.Select(x => snapshot.Rows.Any(r => r.Fila == x.Row && r.Operacion == intent.Row.Operacion
                    && r.Fecha == intent.Row.Fecha && r.Cuenta == intent.Row.Cuenta)
                    ? x with { Status = result.PaymentId is not null ? "registrado" : "revisar", Message = result.Message, PaymentId = result.PaymentId }
                    : x).ToArray();
                var updated = snapshot with { Validation = validation with { Rows = changed } };
                await imports.SaveAsync(user.UserKey!, updated, ct);
                cache.Set(CacheKey(), updated, TimeSpan.FromHours(2));
            }
        }
        catch (Exception ex) when (PaymentError(ex))
        { TempData["CobranzasError"] = PaymentMessage(ex); }
        var current = cache.Get<CobranzaImportResult>(CacheKey());
        return RedirectToAction(nameof(Index), new { folderId = current?.FolderId, organizationId = intent.OrganizationId });
    }

    private async Task<ZohoBooksToken> AuthorizedToken(string organizationId, CancellationToken ct)
    {
        if (!user.IsAuthenticated || user.UserKey is null) throw new InvalidOperationException("Inicia sesión antes de registrar pagos.");
        var token = await zohoSession.GetAsync(ct) ?? throw new InvalidOperationException("Conecta y autoriza de nuevo Zoho Books para registrar pagos.");
        if (!(await zohoOAuth.ListOrganizationsAsync(token, ct)).Any(x => x.Id == organizationId))
            throw new InvalidOperationException("No tienes acceso a la organización indicada.");
        return token;
    }
    private string ConfirmationKey(Guid id) => "Cobro:Confirmacion:" + user.UserKey + ":" + id;
    private static bool PaymentError(Exception ex) => ex is SqlException or HttpRequestException or OperationCanceledException
        or InvalidOperationException or JsonException or KeyNotFoundException;
    private static string PaymentMessage(Exception ex) => ex is SqlException { Number: 50001 } ? ex.Message : ex is SqlException
        ? "No se pudo guardar o consultar el registro SQL. Revisa el historial antes de reintentar; no se volverá a crear un pago ya confirmado."
        : ex is OperationCanceledException ? "La operación se interrumpió. Revisa su resultado en el historial antes de continuar." : ex.Message;

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> ValidarZoho(string? folderId, Guid importId, string organizationId,
        List<BankMapping> mappings, CancellationToken cancellationToken)
    {
        if (!user.IsAuthenticated || user.UserKey is null) return RedirectToAction(nameof(Index));
        var snapshot = await GetImportAsync(importId, cancellationToken);
        if (snapshot is null || snapshot.ImportId != importId || snapshot.FolderId != folderId)
        {
            TempData["CobranzasError"] = "La importación cambió o expiró. Vuelve a leer el Excel antes de validar.";
            return RedirectToAction(nameof(Index), new { folderId });
        }
        try
        {
            var token = await zohoSession.GetAsync(cancellationToken)
                ?? throw new InvalidOperationException("Conecta primero con Zoho Books.");
            var organizations = await zohoOAuth.ListOrganizationsAsync(token, cancellationToken);
            var organization = organizations.SingleOrDefault(x => x.Id == organizationId)
                ?? throw new InvalidOperationException("Selecciona una organización autorizada de Zoho.");
            var expected = snapshot.Rows.Select(x => (x.Cuenta, x.Moneda)).Distinct().ToHashSet();
            if (mappings.GroupBy(x => (x.Account, x.Currency)).Any(g => g.Count() > 1)
                || mappings.Any(x => !expected.Contains((x.Account, x.Currency))))
                throw new InvalidOperationException("La selección de cuentas no corresponde a esta importación.");
            var rows = await zoho.ValidateAsync(token, organizationId, snapshot.Rows, mappings, cancellationToken);
            if (cache.Get<CobranzaImportResult>(CacheKey())?.ImportId != importId)
                throw new InvalidOperationException("Se cargó otro Excel mientras se validaba. Repite la validación con la importación actual.");
            var batch = new ZohoValidationBatch(importId, organizationId, organization.Name, DateTimeOffset.UtcNow, mappings, rows);
            await imports.SaveAsync(user.UserKey!, snapshot with { Validation = batch }, cancellationToken);
            cache.Set(CacheKey(), snapshot with { Validation = batch }, TimeSpan.FromHours(2));
            TempData["CobranzasMessage"] = $"Validación completada: {rows.Count(x => x.Ready)} listas para registrar de {rows.Count}. No se registraron pagos.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException or SqlException)
        { TempData["CobranzasError"] = ex is TaskCanceledException ? "Zoho no respondió a tiempo. Puedes repetir la validación." : ex.Message; }
        return RedirectToAction(nameof(Index), new { folderId, organizationId });
    }
}

public sealed class CobranzasPageModel
{
    public IReadOnlyList<CobranzaImportResult> Imports { get; init; } = [];
    public string? ImportError { get; init; }
    public IReadOnlyList<CobroEntry> Registrations { get; init; } = [];
    public string? RegistrationMessage { get; init; }
    public Guid? ImportId { get; init; }
    public string? OrganizationId { get; init; }
    public IReadOnlyList<ZohoBooksOrganization> Organizations { get; init; } = [];
    public IReadOnlyList<ZohoBank> Banks { get; init; } = [];
    public IReadOnlyList<BankMapping> Mappings { get; init; } = [];
    public ZohoValidationBatch? Validation { get; init; }
    public string? ZohoMessage { get; init; }
    public SharePointFolderContents? Contents { get; init; }
    public string FolderId { get; init; } = "root";
    public string SourceName { get; init; } = "";
    public string SourcePath { get; init; } = "";
    public string VoucherFolderPath { get; init; } = "";
    public IReadOnlyList<string> VoucherFiles { get; init; } = [];
    public IReadOnlyList<CobranzaImportada> Rows { get; init; } = [];
    public int Total { get; init; }
    public int Pending { get; init; }
    public int Ready { get; init; }
    public int AlreadyRegistered { get; init; }
    public int Observed { get; init; }
    public string? Voucher { get; init; }
    public string? Operacion { get; init; }
    public string? Cliente { get; init; }
    public string? Estado { get; init; }
    public string? Message { get; init; }
    public string? Error { get; init; }
}

public sealed record ConfirmarCobroModel(Guid ConfirmationId, CobroIntent Intent, decimal Balance, string FolderId, Guid ImportId);
