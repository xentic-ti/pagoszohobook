using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Microsoft.Identity.Web;
using Microsoft.Identity.Web.UI;
using Microsoft.EntityFrameworkCore;
using Spagoszohobook.Data;
using Spagoszohobook.Services;
using Spagoszohobook.Services.Configuration;
using Spagoszohobook.Services.Documents;
using Spagoszohobook.Services.Cobranzas;

var builder = WebApplication.CreateBuilder(args);

// Estado de autenticación calculado desde la configuración (sin secretos).
var authStatus = new GraphAuthStatus(builder.Configuration);
builder.Services.AddSingleton(authStatus);
builder.Services.Configure<SharePointProviderOptions>(builder.Configuration.GetSection(SharePointProviderOptions.SectionName));

var mvc = builder.Services.AddControllersWithViews();

// Inicio de sesión OpenID Connect (flujo de código, usuario delegado). Solo se registra si el modo Graph está
// activado explícitamente Y la configuración de Entra ID es válida; en modo demostración no hay autenticación.
if (authStatus.SignInAvailable)
{
    builder.Services
        .AddAuthentication(OpenIdConnectDefaults.AuthenticationScheme)
        .AddMicrosoftIdentityWebApp(builder.Configuration.GetSection(GraphDelegated.AzureAdSection))
        .EnableTokenAcquisitionToCallDownstreamApi(GraphDelegated.Scopes)
        .AddInMemoryTokenCaches(); // los tokens solo viven en memoria; nunca en archivos ni base de datos
    mvc.AddMicrosoftIdentityUI(); // /MicrosoftIdentity/Account/SignIn y /SignOut
}
else if (authStatus.IsGraphMode)
{
    // Graph activo sin configuración de Entra: todo acceso real queda bloqueado con un mensaje claro.
    builder.Services
        .AddAuthentication(NotConfiguredAuthHandler.SchemeName)
        .AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, NotConfiguredAuthHandler>(
            NotConfiguredAuthHandler.SchemeName, _ => { });
}

// Fase 6: persistencia de configuración de SharePoint. La cadena vive en User Secrets (ConnectionStrings:Spagoszohobook).
// Sin cadena la aplicación sigue funcionando, solo que sin guardar. No se usan migraciones ni EnsureCreated.
var spagoszohobookConnection = builder.Configuration.GetConnectionString("Spagoszohobook");
if (!string.IsNullOrWhiteSpace(spagoszohobookConnection))
{
    builder.Services.AddDbContext<SpagoszohobookDbContext>(o => o.UseSqlServer(spagoszohobookConnection));
    builder.Services.AddScoped<ISharePointConfigurationStore, SqlSharePointConfigurationStore>();
}
else
{
    builder.Services.AddSingleton<ISharePointConfigurationStore, UnavailableSharePointConfigurationStore>();
}
builder.Services.AddScoped<ISharePointConfigurationService, SharePointConfigurationService>();
// /Documentos trabaja solo con la carpeta activa: SQL + Graph en modo real, memoria en modo demostración.
builder.Services.AddScoped<IActiveFolderProvider>(sp => authStatus.IsGraphMode
    ? (IActiveFolderProvider)sp.GetRequiredService<ISharePointConfigurationService>()
    : ActivatorUtilities.CreateInstance<MemoryActiveFolderProvider>(sp));

builder.Services.AddMemoryCache();
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession(options =>
{
    options.Cookie.HttpOnly = true;
    options.Cookie.IsEssential = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.IdleTimeout = TimeSpan.FromHours(2);
});
builder.Services.AddScoped<ZohoBooksOAuthService>();
builder.Services.AddScoped<ZohoBooksSessionService>();
builder.Services.AddScoped<ICobroJournal, SqlCobroJournal>();
builder.Services.AddScoped<SqlCobranzaImports>();
builder.Services.AddScoped<ICobroPdfSource, SharePointCobroPdfSource>();
builder.Services.AddScoped<CobroRegistrationService>();
builder.Services.AddScoped<IZohoCobroValidator>(sp => sp.GetRequiredService<ZohoCobranzasService>());
builder.Services.AddHttpClient<IZohoCobroApi, ZohoCobroApi>(client => client.Timeout = TimeSpan.FromSeconds(60))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient<ZohoCobranzasService>(client => client.Timeout = TimeSpan.FromSeconds(30))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddSingleton<FlujoEfectivoReader>();
builder.Services.AddScoped<SharePointCobranzasImportService>();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<IAuthorizationHandler, SharePointAccessHandler>();
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(GraphDelegated.PolicyName, p => p.AddRequirements(new SharePointAccessRequirement()));

builder.Services.AddScoped<IGraphTokenProvider, DelegatedGraphTokenProvider>();
builder.Services.AddTransient<GraphDelegatedAuthHandler>();

// HttpClient de Graph: dirección base fija y token delegado del usuario.
builder.Services.AddHttpClient(GraphDelegated.HttpClientName, client =>
{
    client.BaseAddress = new Uri(GraphDelegated.BaseAddress);
    client.Timeout = TimeSpan.FromSeconds(30);
}).AddHttpMessageHandler<GraphDelegatedAuthHandler>();

// Fase 4: descarga temporal de archivos (solo lectura). El cliente autenticado NO sigue redirecciones automáticamente:
// el servicio las valida y la URL pre-autenticada de SharePoint se pide con un cliente SIN token.
builder.Services.AddHttpClient(GraphSharePointFileContentService.AuthenticatedClient, client =>
{
    client.BaseAddress = new Uri(GraphDelegated.BaseAddress);
    client.Timeout = TimeSpan.FromSeconds(60);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
  .AddHttpMessageHandler<GraphDelegatedAuthHandler>();
builder.Services.AddHttpClient(GraphSharePointFileContentService.PreAuthenticatedClient, client =>
{
    client.Timeout = TimeSpan.FromSeconds(60);
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

builder.Services.Configure<DocumentProcessingOptions>(builder.Configuration.GetSection(DocumentProcessingOptions.SectionName));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<IPdfTextExtractor, PdfPigTextExtractor>();
builder.Services.AddSingleton<IDocumentClassifier, RuleBasedDocumentClassifier>();
builder.Services.AddSingleton<IInvoiceExtractor, RegexInvoiceExtractor>();
builder.Services.AddSingleton<IDetractionExtractor, RegexDetractionExtractor>();
builder.Services.AddSingleton<IBankPaymentExtractor, RegexBankPaymentExtractor>();
builder.Services.AddSingleton<IDocumentMatchingService, DocumentMatchingService>();
builder.Services.AddSingleton<IAnalysisStore, InMemoryAnalysisStore>();
builder.Services.AddScoped<IUserContext, HttpUserContext>();
builder.Services.AddScoped<IAuthorizedDriveProvider>(sp => sp.GetRequiredService<GraphSharePointExplorerService>());
builder.Services.AddScoped<ISharePointFileContentService, GraphSharePointFileContentService>();
builder.Services.AddScoped<IDocumentProcessingService, DocumentProcessingService>();

builder.Services.AddSingleton<MockSharePointExplorerService>();
builder.Services.AddScoped<GraphSharePointExplorerService>();
// Mock por defecto; Graph solo si SharePoint:Provider = "Graph" de forma explícita.
builder.Services.AddScoped<ISharePointExplorerService>(sp =>
    sp.GetRequiredService<GraphAuthStatus>().IsGraphMode
        ? sp.GetRequiredService<GraphSharePointExplorerService>()
        : sp.GetRequiredService<MockSharePointExplorerService>());

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseRouting();

if (authStatus.IsGraphMode) app.UseAuthentication();
app.UseSession();
app.UseAuthorization();

app.MapStaticAssets();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();

app.Run();

public partial class Program;
