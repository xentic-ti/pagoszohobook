using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Spagoszohobook.Models;
using Spagoszohobook.Services;

namespace Spagoszohobook.Tests;

// Todas las pruebas usan un HttpMessageHandler falso: no hay llamadas externas ni credenciales.
public class GraphSharePointExplorerServiceTests
{
    private const string SiteId = "contoso.sharepoint.com,11111111-1111-1111-1111-111111111111,22222222-2222-2222-2222-222222222222";
    private const string Drive = "b!abc_DEF-123";
    private const string SiteUrl = "https://contoso.sharepoint.com/sites/finanzas";

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) =>
            new(handler, disposeHandler: false) { BaseAddress = new Uri(GraphDelegated.BaseAddress) };
    }

    // HttpContextAccessor real usa AsyncLocal; un accesor fijo evita perder el contexto entre awaits en las pruebas.
    private sealed class FixedAccessor(HttpContext context) : IHttpContextAccessor
    {
        public HttpContext? HttpContext { get; set; } = context;
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static GraphSharePointExplorerService Create(
        FakeHandler handler, bool authenticated = true, bool graphMode = true, bool configured = true)
    {
        var settings = new Dictionary<string, string?> { ["SharePoint:Provider"] = graphMode ? "Graph" : "Mock" };
        if (configured)
        {
            settings["AzureAd:TenantId"] = "11111111-1111-1111-1111-111111111111";
            settings["AzureAd:ClientId"] = "22222222-2222-2222-2222-222222222222";
            settings["AzureAd:ClientSecret"] = "test-only";
        }
        var status = new GraphAuthStatus(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        var context = new DefaultHttpContext();
        if (authenticated)
            context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("oid", "user-1")], "test"));
        return new GraphSharePointExplorerService(
            new Factory(handler), new FixedAccessor(context),
            new MemoryCache(new MemoryCacheOptions()), status, NullLogger<GraphSharePointExplorerService>.Instance)
        { Delay = (_, _) => Task.CompletedTask };
    }

    private static string SiteJson => "{\"id\":\"" + SiteId + "\",\"displayName\":\"Finanzas\",\"webUrl\":\"" + SiteUrl + "\"}";
    private static string DrivesJson =>
        "{\"value\":[{\"id\":\"" + Drive + "\",\"name\":\"Documentos\",\"driveType\":\"documentLibrary\"},{\"id\":\"b!other\",\"name\":\"Activos\",\"driveType\":\"documentLibrary\"}]}";

    private static HttpResponseMessage SiteOrDrives(HttpRequestMessage req) =>
        req.RequestUri!.ToString().Contains("/drives") ? Json(DrivesJson) : Json(SiteJson);

    private static async Task<GraphSharePointExplorerService> WithSiteAsync(FakeHandler handler)
    {
        var svc = Create(handler);
        var site = await svc.ResolveSiteAsync(SiteUrl + "/Shared Documents", default);
        Assert.True(site.IsSuccess, site.Message);
        var libs = await svc.ListDocumentLibrariesAsync(site.Value!, default);
        Assert.True(libs.IsSuccess, libs.Message);
        return svc;
    }

    [Theory]
    [InlineData("http://contoso.sharepoint.com/sites/x")]
    [InlineData("https://evil.com/sites/x")]
    [InlineData("https://contoso.sharepoint.com.evil.com/sites/x")]
    [InlineData("https://user@contoso.sharepoint.com/sites/x")]
    [InlineData("https://contoso.sharepoint.com/otra/ruta")]
    [InlineData("")]
    public void ParseSiteUrl_RejectsInvalid(string url) =>
        Assert.False(GraphSharePointExplorerService.TryParseSiteUrl(url, out _, out _));

    [Fact]
    public void ParseSiteUrl_ExtractsSitePath()
    {
        Assert.True(GraphSharePointExplorerService.TryParseSiteUrl(
            "https://Contoso.sharepoint.com/sites/Mi Sitio/Lista/Forms", out var host, out var path));
        Assert.Equal("contoso.sharepoint.com", host);
        Assert.Equal("/sites/Mi%20Sitio", path);
    }

    [Theory]
    [InlineData("sites/x?$select=id")]
    [InlineData("https://graph.microsoft.com/v1.0/drives/abc/root/children?$skiptoken=1")]
    public void BuildUri_AllowsRelativeAndGraphNextLink(string value) =>
        Assert.True(GraphSharePointExplorerService.TryBuildUri(value, out _));

    [Theory]
    [InlineData("https://evil.com/v1.0/x")]
    [InlineData("http://graph.microsoft.com/v1.0/x")]
    [InlineData("https://graph.microsoft.com.evil.com/v1.0/x")]
    [InlineData("https://graph.microsoft.com/beta/x")]
    [InlineData("//evil.com/x")]
    [InlineData("")]
    public void BuildUri_RejectsArbitraryAddresses(string value) =>
        Assert.False(GraphSharePointExplorerService.TryBuildUri(value, out _));

    [Fact]
    public async Task Unauthenticated_NeverCallsGraph()
    {
        var handler = new FakeHandler(_ => Json("{}"));
        var result = await Create(handler, authenticated: false).ResolveSiteAsync(SiteUrl, default);
        Assert.Equal(SharePointExplorerStatus.Unauthorized, result.Status);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task MissingConfiguration_ReturnsConfigurationError_WithoutHttp()
    {
        var handler = new FakeHandler(_ => Json("{}"));
        var result = await Create(handler, configured: false).ResolveSiteAsync(SiteUrl, default);
        Assert.Equal(SharePointExplorerStatus.NotConfigured, result.Status);
        Assert.Contains("AzureAd:ClientId", result.Message);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task ListFolderItems_FollowsNextLink_AndKeepsOnlyCompatibleFiles()
    {
        var handler = new FakeHandler(req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.Contains("sites/")) return SiteOrDrives(req);
            if (url.Contains("$skiptoken"))
                return Json("{\"value\":[{\"id\":\"F3\",\"name\":\"b.xml\",\"size\":5,\"file\":{}},{\"id\":\"F4\",\"name\":\"c.docx\",\"size\":5,\"file\":{}}]}");
            if (url.Contains("/children"))
                return Json("{\"value\":[{\"id\":\"D1\",\"name\":\"Sub\",\"folder\":{\"childCount\":2}},"
                    + "{\"id\":\"F1\",\"name\":\"a.PDF\",\"size\":10,\"lastModifiedDateTime\":\"2026-11-01T10:00:00Z\",\"webUrl\":\"https://contoso.sharepoint.com/a.pdf\",\"file\":{}}],"
                    + "\"@odata.nextLink\":\"https://graph.microsoft.com/v1.0/drives/b!abc_DEF-123/root/children?$skiptoken=1\"}");
            return Json("{\"id\":\"ROOT\",\"name\":\"root\",\"folder\":{\"childCount\":3},\"root\":{}}");
        });
        var svc = await WithSiteAsync(handler);

        var result = await svc.ListFolderItemsAsync(Drive, "root", default);

        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal(["a.PDF", "b.xml"], result.Value!.Documents.Select(d => d.Nombre).ToArray());
        Assert.Equal("Sub", Assert.Single(result.Value.Folders).Nombre);
        Assert.Equal("Documentos", Assert.Single(result.Value.Breadcrumb).Nombre);
    }

    [Fact]
    public async Task Drive_NotBelongingToSelectedSite_IsRejected_WithoutHttp()
    {
        var handler = new FakeHandler(SiteOrDrives);
        var svc = await WithSiteAsync(handler);
        var before = handler.Requests.Count;

        var result = await svc.ListFolderItemsAsync("b!ajeno", "root", default);

        Assert.Equal(SharePointExplorerStatus.InvalidInput, result.Status);
        Assert.Equal(before, handler.Requests.Count);
    }

    [Fact]
    public async Task Site_DifferentFromSelected_IsRejectedWhenListingLibraries()
    {
        var handler = new FakeHandler(SiteOrDrives);
        var svc = await WithSiteAsync(handler);
        var result = await svc.ListDocumentLibrariesAsync(new SharePointSiteModel("otro,x,y", "Otro", SiteUrl), default);
        Assert.Equal(SharePointExplorerStatus.InvalidInput, result.Status);
    }

    [Theory]
    [InlineData("../../me")]
    [InlineData("a/b")]
    [InlineData("a?b=1")]
    public async Task MaliciousItemIds_AreRejected(string itemId)
    {
        var svc = await WithSiteAsync(new FakeHandler(SiteOrDrives));
        var result = await svc.FolderExistsAsync(Drive, itemId, default);
        Assert.Equal(SharePointExplorerStatus.InvalidInput, result.Status);
    }

    [Fact]
    public async Task FolderExists_Maps404ToFalse()
    {
        var handler = new FakeHandler(req =>
            req.RequestUri!.ToString().Contains("items/GONE") ? new HttpResponseMessage(HttpStatusCode.NotFound) : SiteOrDrives(req));
        var svc = await WithSiteAsync(handler);
        var result = await svc.FolderExistsAsync(Drive, "GONE", default);
        Assert.True(result.IsSuccess);
        Assert.False(result.Value);
    }

    [Fact]
    public async Task GetFileMetadata_ReturnsDocument()
    {
        var handler = new FakeHandler(req =>
            req.RequestUri!.ToString().Contains("items/F1")
                ? Json("{\"id\":\"F1\",\"name\":\"a.pdf\",\"size\":42,\"webUrl\":\"https://contoso.sharepoint.com/a.pdf\",\"file\":{}}")
                : SiteOrDrives(req));
        var svc = await WithSiteAsync(handler);
        var result = await svc.GetFileMetadataAsync(Drive, "F1", default);
        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal(".pdf", result.Value!.Extension);
        Assert.Equal(42, result.Value.Tamano);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, SharePointExplorerStatus.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, SharePointExplorerStatus.Forbidden)]
    [InlineData(HttpStatusCode.NotFound, SharePointExplorerStatus.NotFound)]
    public async Task ErrorStatuses_AreMapped(HttpStatusCode code, SharePointExplorerStatus expected)
    {
        var result = await Create(new FakeHandler(_ => new HttpResponseMessage(code))).ResolveSiteAsync(SiteUrl, default);
        Assert.Equal(expected, result.Status);
    }

    [Fact]
    public async Task Throttling_RetriesThenSucceeds()
    {
        var calls = 0;
        var handler = new FakeHandler(_ =>
        {
            if (++calls < 3)
            {
                var r = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                r.Headers.RetryAfter = new(TimeSpan.FromSeconds(1));
                return r;
            }
            return Json(SiteJson);
        });
        var result = await Create(handler).ResolveSiteAsync(SiteUrl, default);
        Assert.True(result.IsSuccess);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Throttling_GivesUpAfterMaxAttempts()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.TooManyRequests));
        var result = await Create(handler).ResolveSiteAsync(SiteUrl, default);
        Assert.Equal(SharePointExplorerStatus.Throttled, result.Status);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task TransientServerError_IsRetriedAndReported()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var result = await Create(handler).ResolveSiteAsync(SiteUrl, default);
        Assert.Equal(SharePointExplorerStatus.TransientError, result.Status);
        Assert.Equal(3, handler.Requests.Count);
    }

    [Fact]
    public async Task ResolveSite_RejectsSiteWithDifferentHost()
    {
        var handler = new FakeHandler(_ =>
            Json("{\"id\":\"" + SiteId + "\",\"displayName\":\"X\",\"webUrl\":\"https://otro.sharepoint.com/sites/x\"}"));
        var result = await Create(handler).ResolveSiteAsync(SiteUrl, default);
        Assert.False(result.IsSuccess);
    }
}
