using System.Net.Http.Headers;
using System.Text.Json;

namespace Spagoszohobook.Services;

public sealed record ZohoBooksToken(string AccessToken, string RefreshToken, string ApiDomain, DateTimeOffset ExpiresAt, string UserKey);
public sealed record ZohoBooksOrganization(string Id, string Name);

public sealed class ZohoBooksOAuthService(IConfiguration configuration)
{
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromSeconds(30)
    };
    private static readonly HashSet<string> ApiHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "www.zohoapis.com", "www.zohoapis.eu", "www.zohoapis.in", "www.zohoapis.com.au",
        "www.zohoapis.jp", "www.zohoapis.ca", "www.zohoapis.com.cn", "www.zohoapis.sa", "www.zohoapis.ae"
    };

    public string? ClientId => configuration["ZohoBooks:ClientId"];
    private string? ClientSecret => configuration["ZohoBooks:ClientSecret"];
    public string? RedirectUri => configuration["ZohoBooks:RedirectUri"];
    private string AccountsBaseUrl => configuration["ZohoBooks:AccountsBaseUrl"] ?? "https://accounts.zoho.com";

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId)
        && !string.IsNullOrWhiteSpace(ClientSecret)
        && Uri.TryCreate(RedirectUri, UriKind.Absolute, out var redirect)
        && redirect.Scheme == Uri.UriSchemeHttps
        && Uri.TryCreate(AccountsBaseUrl, UriKind.Absolute, out var accounts)
        && accounts.Scheme == Uri.UriSchemeHttps
        && IsAccountsHost(accounts.Host);

    public string GetAuthorizationUrl(string state)
    {
        var values = new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = ClientId!,
            ["scope"] = "ZohoBooks.settings.READ,ZohoBooks.invoices.READ,ZohoBooks.banking.READ,ZohoBooks.customerpayments.READ,ZohoBooks.customerpayments.CREATE",
            ["redirect_uri"] = RedirectUri!,
            ["access_type"] = "offline",
            ["prompt"] = "consent",
            ["state"] = state
        };
        return AccountsBaseUrl.TrimEnd('/') + "/oauth/v2/auth?" + string.Join("&", values.Select(
            pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
    }

    public async Task<ZohoBooksToken> ExchangeCodeAsync(string code, string userKey, CancellationToken cancellationToken)
    {
        var response = await PostTokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["client_id"] = ClientId!,
            ["client_secret"] = ClientSecret!,
            ["redirect_uri"] = RedirectUri!
        }, cancellationToken);
        var refreshToken = Required(response, "refresh_token");
        return CreateToken(response, refreshToken, userKey);
    }

    public async Task<ZohoBooksToken> RefreshAsync(ZohoBooksToken existing, CancellationToken cancellationToken)
    {
        var response = await PostTokenAsync(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = existing.RefreshToken,
            ["client_id"] = ClientId!,
            ["client_secret"] = ClientSecret!
        }, cancellationToken);
        return CreateToken(response, existing.RefreshToken, existing.UserKey);
    }

    public async Task<IReadOnlyList<ZohoBooksOrganization>> ListOrganizationsAsync(ZohoBooksToken token, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(token.ApiDomain, UriKind.Absolute, out var domain)
            || domain.Scheme != Uri.UriSchemeHttps || !ApiHosts.Contains(domain.Host)
            || domain.AbsolutePath != "/")
            throw new InvalidOperationException("Zoho devolvió un dominio de API no admitido.");

        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(domain, "/books/v3/organizations"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Zoho-oauthtoken", token.AccessToken);
        using var response = await Http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Zoho Books rechazó la consulta de organizaciones (HTTP {(int)response.StatusCode}). Verifica los permisos y la región del cliente OAuth.");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (!json.RootElement.TryGetProperty("organizations", out var organizations)
            || organizations.ValueKind != JsonValueKind.Array)
            throw new InvalidOperationException("Zoho Books no devolvió una lista de organizaciones.");
        return organizations.EnumerateArray().Select(item => new ZohoBooksOrganization(
            Required(item, "organization_id"), Required(item, "name"))).ToArray();
    }

    public static Uri ApiBase(ZohoBooksToken token)
    {
        if (!Uri.TryCreate(token.ApiDomain, UriKind.Absolute, out var domain)
            || domain.Scheme != Uri.UriSchemeHttps || !ApiHosts.Contains(domain.Host)
            || domain.AbsolutePath != "/" || !string.IsNullOrEmpty(domain.UserInfo)
            || !domain.IsDefaultPort || !string.IsNullOrEmpty(domain.Query) || !string.IsNullOrEmpty(domain.Fragment))
            throw new InvalidOperationException("El dominio de API de Zoho no es válido.");
        return domain;
    }

    private async Task<JsonElement> PostTokenAsync(Dictionary<string, string> values, CancellationToken cancellationToken)
    {
        // Zoho recibe los parámetros en la URL del POST. Nunca se registra esta URL.
        var uri = AccountsBaseUrl.TrimEnd('/') + "/oauth/v2/token?" + string.Join("&", values.Select(
            pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
        using var response = await Http.PostAsync(uri, new StringContent(string.Empty), cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Zoho no pudo emitir el token (HTTP {(int)response.StatusCode}). Comprueba el Client ID, Client Secret, región y Redirect URI.");
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        if (json.RootElement.TryGetProperty("error", out _))
            throw new InvalidOperationException("Zoho rechazó la autorización. Comprueba las credenciales, región y Redirect URI.");
        return json.RootElement.Clone();
    }

    private static ZohoBooksToken CreateToken(JsonElement json, string refreshToken, string userKey)
    {
        var expires = json.TryGetProperty("expires_in", out var value) && value.TryGetInt32(out var seconds)
            ? seconds : 3600;
        return new ZohoBooksToken(Required(json, "access_token"), refreshToken,
            Required(json, "api_domain"), DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expires - 60)), userKey);
    }

    private static string Required(JsonElement json, string property) =>
        json.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()! : throw new InvalidOperationException($"La respuesta de Zoho no contiene {property}.");

    private static bool IsAccountsHost(string host) => host is "accounts.zoho.com" or "accounts.zoho.eu"
        or "accounts.zoho.in" or "accounts.zoho.com.au" or "accounts.zoho.jp"
        or "accounts.zoho.ca" or "accounts.zoho.com.cn" or "accounts.zoho.sa" or "accounts.zoho.ae";
}
