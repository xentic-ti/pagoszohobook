using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Identity.Web;

namespace Spagoszohobook.Services;

/// <summary>Implementación de ISharePointExplorerService seleccionada de forma explícita.</summary>
public enum SharePointProvider
{
    Mock = 0,
    Graph = 1
}

public sealed class SharePointProviderOptions
{
    public const string SectionName = "SharePoint";

    /// <summary>Por defecto Mock. Solo "Graph" activa la implementación real.</summary>
    public SharePointProvider Provider { get; set; } = SharePointProvider.Mock;
}

/// <summary>Constantes de Microsoft Graph con autenticación delegada (mismos permisos que SistemaTDR-Graph).</summary>
public static class GraphDelegated
{
    public const string BaseAddress = "https://graph.microsoft.com/v1.0/";
    public const string HttpClientName = "MicrosoftGraph";
    public const string AzureAdSection = "AzureAd";
    public const string PolicyName = "SharePointAccess";

    public static readonly string[] Scopes = ["User.Read", "Sites.ReadWrite.All", "Files.ReadWrite.All"];
}

/// <summary>
/// Estado calculado una vez al arrancar: modo del proveedor y validez de la configuración de inicio de sesión.
/// Nunca contiene valores de secretos, solo nombres de claves.
/// </summary>
public sealed class GraphAuthStatus
{
    public bool IsGraphMode { get; }
    public bool IsAzureAdConfigured { get; }
    public string? ConfigurationError { get; }
    /// <summary>True si la UI debe ofrecer inicio/cierre de sesión.</summary>
    public bool SignInAvailable => IsGraphMode && IsAzureAdConfigured;

    public GraphAuthStatus(IConfiguration configuration)
    {
        var provider = configuration.GetValue<SharePointProvider?>(
            $"{SharePointProviderOptions.SectionName}:Provider") ?? SharePointProvider.Mock;
        IsGraphMode = provider == SharePointProvider.Graph;

        var section = configuration.GetSection(GraphDelegated.AzureAdSection);
        var problems = new List<string>();
        if (!Guid.TryParse(section["TenantId"], out _)) problems.Add("AzureAd:TenantId (GUID)");
        if (!Guid.TryParse(section["ClientId"], out _)) problems.Add("AzureAd:ClientId (GUID)");
        if (string.IsNullOrWhiteSpace(section["ClientSecret"])
            && !section.GetSection("ClientCertificates").GetChildren().Any())
            problems.Add("AzureAd:ClientSecret (User Secrets)");

        IsAzureAdConfigured = problems.Count == 0;
        ConfigurationError = IsAzureAdConfigured
            ? null
            : "Configuración de inicio de sesión de Microsoft Entra ID incompleta. Falta definir: "
              + string.Join(", ", problems) + ".";
    }
}

public interface IGraphTokenProvider
{
    /// <summary>Token delegado del usuario autenticado. Requiere sesión; nunca usa client credentials.</summary>
    Task<string> GetAccessTokenAsync(CancellationToken cancellationToken);
}

public sealed class DelegatedGraphTokenProvider(
    IServiceProvider services,
    IHttpContextAccessor httpContextAccessor,
    GraphAuthStatus status) : IGraphTokenProvider
{
    public async Task<string> GetAccessTokenAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!status.IsGraphMode || !status.IsAzureAdConfigured)
            throw new InvalidOperationException(status.ConfigurationError ?? "La conexión real con Graph no está activada.");
        if (httpContextAccessor.HttpContext?.User.Identity?.IsAuthenticated != true)
            throw new InvalidOperationException("Se requiere un usuario autenticado para obtener un token de Microsoft Graph.");

        // El token queda en la caché en memoria de Microsoft Identity Web; no se persiste ni se registra.
        // ITokenAcquisition solo existe si el inicio de sesión está registrado: se resuelve aquí, tras las comprobaciones.
        var tokenAcquisition = services.GetRequiredService<ITokenAcquisition>();
        return await tokenAcquisition.GetAccessTokenForUserAsync(GraphDelegated.Scopes);
    }
}

/// <summary>Adjunta el token delegado a las solicitudes del HttpClient de Graph.</summary>
public sealed class GraphDelegatedAuthHandler(IGraphTokenProvider tokenProvider) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Solo se permite el host fijo de Graph; no se aceptan direcciones arbitrarias.
        if (request.RequestUri is null
            || !string.Equals(request.RequestUri.Host, "graph.microsoft.com", StringComparison.OrdinalIgnoreCase)
            || request.RequestUri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException("Dirección no permitida para Microsoft Graph.");

        var token = await tokenProvider.GetAccessTokenAsync(cancellationToken);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await base.SendAsync(request, cancellationToken);
    }
}

public sealed class SharePointAccessRequirement : IAuthorizationRequirement;

/// <summary>
/// Modo demostración: acceso libre (no hay datos reales). Modo Graph: exige SIEMPRE un usuario autenticado,
/// incluso si falta configuración (en ese caso el desafío lo atiende NotConfiguredAuthHandler).
/// </summary>
public sealed class SharePointAccessHandler(GraphAuthStatus status) : AuthorizationHandler<SharePointAccessRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, SharePointAccessRequirement requirement)
    {
        if (!status.IsGraphMode || context.User.Identity?.IsAuthenticated == true)
            context.Succeed(requirement);
        return Task.CompletedTask;
    }
}

/// <summary>Esquema de reserva: con Graph activo pero sin configuración de Entra, bloquea con un mensaje claro.</summary>
public sealed class NotConfiguredAuthHandler(
    Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options,
    ILoggerFactory logger, System.Text.Encodings.Web.UrlEncoder encoder, GraphAuthStatus status)
    : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "SharePointNotConfigured";

    protected override Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync() =>
        Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());

    protected override async Task HandleChallengeAsync(Microsoft.AspNetCore.Authentication.AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        Response.ContentType = "text/plain; charset=utf-8";
        await Response.WriteAsync((status.ConfigurationError ?? "Inicio de sesión no configurado.")
            + " La conexión con SharePoint permanece desactivada.");
    }

    protected override Task HandleForbiddenAsync(Microsoft.AspNetCore.Authentication.AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status403Forbidden;
        return Task.CompletedTask;
    }
}
