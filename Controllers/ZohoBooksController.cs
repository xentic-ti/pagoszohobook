using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Mvc;
using Spagoszohobook.Services;

namespace Spagoszohobook.Controllers;

public class ZohoBooksController(ZohoBooksOAuthService zoho, GraphAuthStatus authStatus) : Controller
{
    private const string StateKey = "ZohoBooks:State";
    private const string StateUserKey = "ZohoBooks:StateUser";
    private const string TokenKey = "ZohoBooks:Token";

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken cancellationToken)
    {
        if (!authStatus.SignInAvailable || !zoho.IsConfigured)
            return View(new ZohoBooksPageModel { IsConfigured = zoho.IsConfigured, SignInAvailable = authStatus.SignInAvailable });
        if (User.Identity?.IsAuthenticated != true)
            return Challenge(OpenIdConnectDefaults.AuthenticationScheme);

        var model = new ZohoBooksPageModel { IsConfigured = true, SignInAvailable = true };
        var token = GetToken();
        if (token is null) return View(model);
        try
        {
            if (token.ExpiresAt <= DateTimeOffset.UtcNow)
            {
                token = await zoho.RefreshAsync(token, cancellationToken);
                HttpContext.Session.SetString(TokenKey, JsonSerializer.Serialize(token));
            }
            model.Organizations = await zoho.ListOrganizationsAsync(token, cancellationToken);
            model.IsConnected = true;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
        {
            model.Message = ex is TaskCanceledException ? "La consulta a Zoho agotó el tiempo de espera." : ex.Message;
        }
        return View(model);
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Connect()
    {
        if (!authStatus.SignInAvailable || !zoho.IsConfigured) return RedirectToAction(nameof(Index));
        if (User.Identity?.IsAuthenticated != true) return Challenge(OpenIdConnectDefaults.AuthenticationScheme);
        var state = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        HttpContext.Session.SetString(StateKey, state);
        HttpContext.Session.SetString(StateUserKey, UserKey()!);
        return Redirect(zoho.GetAuthorizationUrl(state));
    }

    [HttpGet]
    public async Task<IActionResult> Callback(string? code, string? state, string? error, CancellationToken cancellationToken)
    {
        if (!authStatus.SignInAvailable || !zoho.IsConfigured) return RedirectToAction(nameof(Index));
        if (User.Identity?.IsAuthenticated != true) return Challenge(OpenIdConnectDefaults.AuthenticationScheme);
        var expected = HttpContext.Session.GetString(StateKey);
        var expectedUser = HttpContext.Session.GetString(StateUserKey);
        HttpContext.Session.Remove(StateKey);
        HttpContext.Session.Remove(StateUserKey);
        if (expected is null || state is null || !CryptographicOperations.FixedTimeEquals(
                System.Text.Encoding.UTF8.GetBytes(expected), System.Text.Encoding.UTF8.GetBytes(state))
            || expectedUser != UserKey())
            return BadRequest("La respuesta de Zoho no corresponde a esta sesión. Inicia la conexión nuevamente.");
        if (!string.IsNullOrEmpty(error) || string.IsNullOrEmpty(code))
        {
            TempData["ZohoError"] = "Zoho no autorizó el acceso. Inicia la conexión nuevamente.";
            return RedirectToAction(nameof(Index));
        }
        try
        {
            var token = await zoho.ExchangeCodeAsync(code, UserKey()!, cancellationToken);
            var organizations = await zoho.ListOrganizationsAsync(token, cancellationToken);
            HttpContext.Session.SetString(TokenKey, JsonSerializer.Serialize(token));
            TempData["ZohoSuccess"] = $"Conexión verificada. Organizaciones disponibles: {organizations.Count}.";
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or JsonException)
        {
            TempData["ZohoError"] = ex is TaskCanceledException ? "Zoho no respondió a tiempo." : ex.Message;
        }
        return RedirectToAction(nameof(Index));
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public IActionResult Disconnect()
    {
        HttpContext.Session.Remove(TokenKey);
        HttpContext.Session.Remove(StateKey);
        HttpContext.Session.Remove(StateUserKey);
        return RedirectToAction(nameof(Index));
    }

    private ZohoBooksToken? GetToken()
    {
        var json = HttpContext.Session.GetString(TokenKey);
        if (json is null) return null;
        try
        {
            var token = JsonSerializer.Deserialize<ZohoBooksToken>(json);
            return token?.UserKey == UserKey() ? token : null;
        }
        catch (JsonException)
        {
            HttpContext.Session.Remove(TokenKey);
            return null;
        }
    }

    private string? UserKey() => User.FindFirstValue("http://schemas.microsoft.com/identity/claims/objectidentifier")
        ?? User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.Identity?.Name;
}

public sealed class ZohoBooksPageModel
{
    public bool IsConfigured { get; set; }
    public bool SignInAvailable { get; set; }
    public bool IsConnected { get; set; }
    public IReadOnlyList<ZohoBooksOrganization> Organizations { get; set; } = [];
    public string? Message { get; set; }
}
