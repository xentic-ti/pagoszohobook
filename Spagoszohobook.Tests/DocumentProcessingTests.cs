using System.Net;
using System.Reflection;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Spagoszohobook.Models;
using Spagoszohobook.Models.Documents;
using Spagoszohobook.Services;
using Spagoszohobook.Services.Documents;

namespace Spagoszohobook.Tests;

// Sin red: HttpMessageHandler falso y fakes de servicios. Ninguna prueba toca SharePoint.
public class DocumentProcessingTests
{
    private const string Drive = "b!abc_DEF-123";

    private sealed class FakeUser(string? key) : IUserContext
    {
        public string? UserKey { get; set; } = key;
        public bool IsAuthenticated => UserKey is not null;
    }

    private sealed class AllowDrive(bool allow = true) : IAuthorizedDriveProvider
    {
        public bool IsAuthorizedDrive(string driveId) => allow;
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpMethod Method, Uri Uri, bool HasAuth)> Calls { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Calls.Add((r.Method, r.RequestUri!, r.Headers.Authorization is not null));
            return Task.FromResult(respond(r));
        }
    }

    private sealed class NamedFactory(RecordingHandler graph, RecordingHandler? preAuth = null) : IHttpClientFactory
    {
        public List<string> Requested { get; } = [];
        public HttpClient CreateClient(string name)
        {
            Requested.Add(name);
            var handler = name == GraphSharePointFileContentService.PreAuthenticatedClient && preAuth is not null ? preAuth : graph;
            return new HttpClient(handler, false) { BaseAddress = new Uri(GraphDelegated.BaseAddress) };
        }
    }

    private static GraphAuthStatus Status() => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["SharePoint:Provider"] = "Graph",
        ["AzureAd:TenantId"] = "11111111-1111-1111-1111-111111111111",
        ["AzureAd:ClientId"] = "22222222-2222-2222-2222-222222222222",
        ["AzureAd:ClientSecret"] = "x"
    }).Build());

    private static GraphSharePointFileContentService Content(NamedFactory f, int maxMb = 1, bool auth = true,
        bool allow = true, bool useBeta = false) =>
        new(f, new AllowDrive(allow), new FakeUser(auth ? "u1" : null), Status(),
            Options.Create(new DocumentProcessingOptions { MaxFileSizeMb = maxMb, UseBetaContentStreamFallback = useBeta }),
            NullLogger<GraphSharePointFileContentService>.Instance)
        { Delay = (_, _) => Task.CompletedTask };

    private static HttpResponseMessage Bytes(byte[] b) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(b) };

    // ------------------------------------------------ Descarga: límites
    [Fact]
    public async Task Download_DeclaredSizeOverLimit_IsRejected()
    {
        var big = new ByteArrayContent(new byte[2 * 1024 * 1024]);
        var h = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = big });
        var r = await Content(new NamedFactory(h), maxMb: 1).DownloadAsync(Drive, "ITEM1", default);
        Assert.False(r.IsSuccess);
        Assert.Equal(SharePointExplorerStatus.InvalidInput, r.Status);
        Assert.Contains("tamaño máximo", r.Message);
    }

    [Fact]
    public async Task Download_StreamingOverLimitWithoutContentLength_IsRejected()
    {
        var content = new StreamContent(new MemoryStream(new byte[2 * 1024 * 1024]));
        content.Headers.ContentLength = null;
        var h = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        var r = await Content(new NamedFactory(h), maxMb: 1).DownloadAsync(Drive, "ITEM1", default);
        Assert.Equal(SharePointExplorerStatus.InvalidInput, r.Status);
    }

    [Fact]
    public async Task Download_WithinLimit_Succeeds_AndOnlyUsesGet()
    {
        var h = new RecordingHandler(_ => Bytes(TestDocuments.Pdf(TestDocuments.InvoiceLines)));
        var r = await Content(new NamedFactory(h)).DownloadAsync(Drive, "ITEM1", default);
        Assert.True(r.IsSuccess, r.Message);
        Assert.All(h.Calls, c => Assert.Equal(HttpMethod.Get, c.Method));
    }

    // ------------------------------------------- Descarga: errores Graph
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, SharePointExplorerStatus.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden, SharePointExplorerStatus.Forbidden)]
    [InlineData(HttpStatusCode.NotFound, SharePointExplorerStatus.NotFound)]
    [InlineData(HttpStatusCode.TooManyRequests, SharePointExplorerStatus.Throttled)]
    [InlineData(HttpStatusCode.ServiceUnavailable, SharePointExplorerStatus.TransientError)]
    public async Task Download_GraphErrors_AreMapped(HttpStatusCode code, SharePointExplorerStatus expected)
    {
        var h = new RecordingHandler(_ => new HttpResponseMessage(code));
        var r = await Content(new NamedFactory(h)).DownloadAsync(Drive, "ITEM1", default);
        Assert.Equal(expected, r.Status);
        if (code == HttpStatusCode.Forbidden) Assert.Contains("Microsoft Graph", r.Message);
    }

    [Fact]
    public async Task Download_SharePointRedirectForbidden_IdentifiesTheFailingStage()
    {
        var graph = new RecordingHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://contoso.sharepoint.com/_layouts/download.aspx?token=abc");
            return response;
        });
        var sharePoint = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var result = await Content(new NamedFactory(graph, sharePoint)).DownloadAsync(Drive, "ITEM1", default);
        Assert.Equal(SharePointExplorerStatus.Forbidden, result.Status);
        Assert.Contains("SharePoint rechazó el enlace", result.Message);
        Assert.Single(sharePoint.Calls);
        Assert.False(sharePoint.Calls[0].HasAuth);
    }

    [Fact]
    public async Task Download_SharePointRedirectForbidden_UsesGraphContentStreamInDevelopment()
    {
        var graph = new RecordingHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/beta/"))
                return Bytes([1, 2, 3]);
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://contoso.sharepoint.com/_layouts/download.aspx?token=abc");
            return response;
        });
        var sharePoint = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var result = await Content(new NamedFactory(graph, sharePoint), useBeta: true)
            .DownloadAsync(Drive, "ITEM1", default);
        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal([1, 2, 3], result.Value);
        Assert.Contains(graph.Calls, x => x.Uri.AbsolutePath.EndsWith("/contentStream"));
        Assert.All(sharePoint.Calls, x => Assert.False(x.HasAuth));
    }

    [Fact]
    public async Task Download_GraphContentStreamFallbackStillEnforcesSizeLimit()
    {
        var graph = new RecordingHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/beta/"))
                return Bytes(new byte[2 * 1024 * 1024]);
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://contoso.sharepoint.com/_layouts/download.aspx?token=abc");
            return response;
        });
        var sharePoint = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var result = await Content(new NamedFactory(graph, sharePoint), maxMb: 1, useBeta: true)
            .DownloadAsync(Drive, "ITEM1", default);
        Assert.Equal(SharePointExplorerStatus.InvalidInput, result.Status);
    }

    [Fact]
    public async Task Download_GraphFallbackErrorReportsCodeWithoutExposingLinkToken()
    {
        var graph = new RecordingHandler(request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("/beta/"))
                return new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    Content = new StringContent("""{"error":{"code":"accessDenied","message":"Sensitive details"}}""")
                };
            var response = new HttpResponseMessage(HttpStatusCode.Redirect);
            response.Headers.Location = new Uri("https://contoso.sharepoint.com/_layouts/download.aspx?UniqueId=123");
            return response;
        });
        var sharePoint = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var result = await Content(new NamedFactory(graph, sharePoint), useBeta: true)
            .DownloadAsync(Drive, "ITEM1", default);
        Assert.Equal(SharePointExplorerStatus.Forbidden, result.Status);
        Assert.Contains("accessDenied", result.Message);
        Assert.Contains("no incluía un token temporal", result.Message);
        Assert.DoesNotContain("Sensitive details", result.Message);
    }

    [Fact]
    public async Task Download_Throttling_RetriesThenSucceeds()
    {
        var n = 0;
        var h = new RecordingHandler(_ => ++n < 3 ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : Bytes([1, 2, 3]));
        var r = await Content(new NamedFactory(h)).DownloadAsync(Drive, "ITEM1", default);
        Assert.True(r.IsSuccess);
        Assert.Equal(3, h.Calls.Count);
    }

    [Fact]
    public async Task Download_Cancellation_Propagates()
    {
        var h = new RecordingHandler(_ => Bytes([1]));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Content(new NamedFactory(h)).DownloadAsync(Drive, "ITEM1", cts.Token));
        Assert.Empty(h.Calls);
    }

    // ----------------------------------------- Descarga: seguridad
    [Fact]
    public async Task Download_Redirect_ToSharePoint_DoesNotSendBearer()
    {
        var graph = new RecordingHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Redirect);
            r.Headers.Location = new Uri("https://contoso.sharepoint.com/_layouts/download.aspx?token=abc");
            return r;
        });
        var pre = new RecordingHandler(_ => Bytes([1, 2, 3]));
        var factory = new NamedFactory(graph, pre);
        var r = await Content(factory).DownloadAsync(Drive, "ITEM1", default);
        Assert.True(r.IsSuccess, r.Message);
        Assert.Contains(GraphSharePointFileContentService.PreAuthenticatedClient, factory.Requested);
        Assert.Single(pre.Calls);
        Assert.False(pre.Calls[0].HasAuth);
    }

    [Theory]
    [InlineData("https://evil.com/file.pdf")]
    [InlineData("http://contoso.sharepoint.com/file.pdf")]
    [InlineData("https://contoso.sharepoint.com.evil.com/file.pdf")]
    public async Task Download_Redirect_ToUnauthorizedHost_IsNotFollowed(string location)
    {
        var graph = new RecordingHandler(_ =>
        {
            var r = new HttpResponseMessage(HttpStatusCode.Redirect);
            r.Headers.Location = new Uri(location);
            return r;
        });
        var pre = new RecordingHandler(_ => Bytes([1]));
        var r = await Content(new NamedFactory(graph, pre)).DownloadAsync(Drive, "ITEM1", default);
        Assert.False(r.IsSuccess);
        Assert.Empty(pre.Calls);
        Assert.Single(graph.Calls);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("root")]
    [InlineData("")]
    public async Task Download_InvalidItemIds_NeverCallGraph(string itemId)
    {
        var h = new RecordingHandler(_ => Bytes([1]));
        var r = await Content(new NamedFactory(h)).DownloadAsync(Drive, itemId, default);
        Assert.Equal(SharePointExplorerStatus.InvalidInput, r.Status);
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task Download_DriveOutsideSelectedSite_NeverCallsGraph()
    {
        var h = new RecordingHandler(_ => Bytes([1]));
        var r = await Content(new NamedFactory(h), allow: false).DownloadAsync(Drive, "ITEM1", default);
        Assert.Equal(SharePointExplorerStatus.InvalidInput, r.Status);
        Assert.Empty(h.Calls);
    }

    [Fact]
    public async Task Download_Unauthenticated_NeverCallsGraph()
    {
        var h = new RecordingHandler(_ => Bytes([1]));
        var r = await Content(new NamedFactory(h), auth: false).DownloadAsync(Drive, "ITEM1", default);
        Assert.Equal(SharePointExplorerStatus.Unauthorized, r.Status);
        Assert.Empty(h.Calls);
    }

    [Fact]
    public void ContentService_ExposesNoWriteOperations()
    {
        var names = typeof(ISharePointFileContentService).GetMethods().Select(m => m.Name).ToArray();
        Assert.Equal(["DownloadAsync", "GetVersionAsync"], names.OrderBy(n => n).ToArray());
        Assert.DoesNotContain(typeof(ISharePointExplorerService).GetMethods(), m =>
            m.Name.Contains("Upload") || m.Name.Contains("Delete") || m.Name.Contains("Move") || m.Name.Contains("Create") || m.Name.Contains("Update"));
    }

    // ---------------------------------- Orquestación (fakes, sin red)
    private sealed class FakeExplorer(IReadOnlyList<SharePointDocumentModel> docs) : ISharePointExplorerService
    {
        public Task<SharePointExplorerResult<SharePointFolderContents>> ListFolderItemsAsync(string driveId, string folderItemId, CancellationToken ct)
        {
            var folder = new SharePointFolderModel("FOLDER1", "Facturas", "/Facturas", driveId, docs.Count);
            return Task.FromResult(SharePointExplorerResult<SharePointFolderContents>.Success(new(folder, [folder], [], docs)));
        }
        public SharePointSiteModel? GetSelectedSite() => null;
        public Task<SharePointExplorerResult<SharePointSiteModel>> ResolveSiteAsync(string u, CancellationToken c) => throw new NotSupportedException();
        public Task<SharePointExplorerResult<IReadOnlyList<SharePointLibraryModel>>> ListDocumentLibrariesAsync(SharePointSiteModel s, CancellationToken c) => throw new NotSupportedException();
        public Task<SharePointExplorerResult<IReadOnlyList<SharePointFolderModel>>> ListFoldersAsync(string d, string f, CancellationToken c) => throw new NotSupportedException();
        public Task<SharePointExplorerResult<SharePointDocumentModel>> GetFileMetadataAsync(string d, string i, CancellationToken c) => throw new NotSupportedException();
        public Task<SharePointExplorerResult<bool>> FolderExistsAsync(string d, string f, CancellationToken c) => throw new NotSupportedException();
    }

    private sealed class FakeContent(Dictionary<string, (long Size, byte[] Bytes)> files) : ISharePointFileContentService
    {
        public int Downloads { get; private set; }
        public Task<SharePointExplorerResult<FileVersion>> GetVersionAsync(string driveId, string itemId, CancellationToken ct) =>
            Task.FromResult(files.TryGetValue(itemId, out var f)
                ? SharePointExplorerResult<FileVersion>.Success(new(driveId, itemId, itemId + ".pdf", f.Size, "etag-" + itemId, null, DateTimeOffset.UtcNow))
                : SharePointExplorerResult<FileVersion>.Failure(SharePointExplorerStatus.NotFound, "No existe."));
        public Task<SharePointExplorerResult<byte[]>> DownloadAsync(string driveId, string itemId, CancellationToken ct)
        {
            Downloads++;
            return Task.FromResult(SharePointExplorerResult<byte[]>.Success(files[itemId].Bytes));
        }
    }

    private static SharePointDocumentModel Listed(string id) => new(id, id + ".pdf", ".pdf", 1000, DateTimeOffset.UtcNow, "https://x", Drive);

    private static (DocumentProcessingService svc, FakeUser user, FakeContent content, InMemoryAnalysisStore store) Build(
        Dictionary<string, (long, byte[])> files, string? userKey = "userA", InMemoryAnalysisStore? sharedStore = null, int maxMb = 10)
    {
        var user = new FakeUser(userKey);
        var content = new FakeContent(files);
        var store = sharedStore ?? new InMemoryAnalysisStore(new MemoryCache(new MemoryCacheOptions()));
        var svc = new DocumentProcessingService(
            new FakeExplorer(files.Keys.Select(Listed).ToList()), content, new PdfPigTextExtractor(), new RuleBasedDocumentClassifier(),
            new RegexInvoiceExtractor(), new RegexDetractionExtractor(), new RegexBankPaymentExtractor(), new DocumentMatchingService(),
            store, new Spagoszohobook.Services.Configuration.MemoryActiveFolderProvider(store, user), user, Options.Create(new DocumentProcessingOptions { MaxFileSizeMb = maxMb }), TimeProvider.System,
            NullLogger<DocumentProcessingService>.Instance);
        return (svc, user, content, store);
    }

    private static Dictionary<string, (long, byte[])> ThreeFiles()
    {
        var i = TestDocuments.Pdf(TestDocuments.InvoiceLines);
        var d = TestDocuments.Pdf(TestDocuments.DetractionLines);
        var b = TestDocuments.Pdf(TestDocuments.BankLines);
        return new() { ["INV"] = (i.Length, i), ["DET"] = (d.Length, d), ["BANK"] = (b.Length, b) };
    }

    [Fact]
    public async Task EndToEnd_AnalyzesFolder_ClassifiesAndLinks()
    {
        var (svc, user, _, store) = Build(ThreeFiles());
        store.SetSelection("userA", new SelectedFolderRef(Drive, "FOLDER1"));

        var result = await svc.AnalyzeSelectedFolderAsync(false, default);

        Assert.True(result.IsSuccess, result.Message);
        var docs = result.Value!.Documents.ToDictionary(d => d.File.ItemId);
        Assert.Equal(DocumentType.Invoice, docs["INV"].Type);
        Assert.Equal(DocumentType.DetractionReceipt, docs["DET"].Type);
        Assert.Equal(DocumentType.BankPaymentReceipt, docs["BANK"].Type);
        Assert.Equal(MatchStatus.Matched, docs["DET"].Match!.Status);
        Assert.Contains(docs["INV"].Match!.Links, l => l.Kind == "Pago bancario" && l.Amount == 431.28m);
        Assert.NotNull(svc.GetDocument(docs["INV"].Id));
    }

    [Fact]
    public async Task Reanalysis_SkipsSameVersion_UnlessForced()
    {
        var (svc, _, content, store) = Build(ThreeFiles());
        store.SetSelection("userA", new SelectedFolderRef(Drive, "FOLDER1"));

        await svc.AnalyzeSelectedFolderAsync(false, default);
        Assert.Equal(3, content.Downloads);

        var second = await svc.AnalyzeSelectedFolderAsync(false, default);
        Assert.Equal(3, content.Downloads);
        Assert.All(second.Value!.Documents, d => Assert.True(d.ReusedFromRegistry));

        await svc.AnalyzeSelectedFolderAsync(true, default);
        Assert.Equal(6, content.Downloads);
    }

    [Fact]
    public async Task OversizedFile_IsNotDownloaded()
    {
        var big = new byte[64];
        var (svc, _, content, store) = Build(new() { ["BIG"] = (50L * 1024 * 1024, big) }, maxMb: 10);
        store.SetSelection("userA", new SelectedFolderRef(Drive, "FOLDER1"));
        var result = await svc.AnalyzeSelectedFolderAsync(false, default);
        Assert.Equal(DocumentProcessingStatus.TooLarge, result.Value!.Documents.Single().Status);
        Assert.Equal(0, content.Downloads);
    }

    [Fact]
    public async Task CorruptScannedAndUnknownFiles_AreReportedIndividually()
    {
        var corrupt = System.Text.Encoding.ASCII.GetBytes("%PDF-1.4 roto roto");
        var scanned = TestDocuments.EmptyPagePdf();
        var unknown = TestDocuments.Pdf(TestDocuments.UnknownLines);
        var (svc, _, _, store) = Build(new()
        {
            ["BAD"] = (corrupt.Length, corrupt), ["SCAN"] = (scanned.Length, scanned), ["UNK"] = (unknown.Length, unknown)
        });
        store.SetSelection("userA", new SelectedFolderRef(Drive, "FOLDER1"));
        var docs = (await svc.AnalyzeSelectedFolderAsync(false, default)).Value!.Documents.ToDictionary(d => d.File.ItemId);
        Assert.Equal(DocumentProcessingStatus.Corrupt, docs["BAD"].Status);
        Assert.Equal(DocumentProcessingStatus.RequiresOcr, docs["SCAN"].Status);
        Assert.Equal(DocumentProcessingStatus.NeedsReview, docs["UNK"].Status);
        Assert.Equal(DocumentType.Unknown, docs["UNK"].Type);
    }

    [Fact]
    public async Task Unauthenticated_CannotAnalyze()
    {
        var (svc, _, content, _) = Build(ThreeFiles(), userKey: null);
        var result = await svc.AnalyzeSelectedFolderAsync(false, default);
        Assert.Equal(SharePointExplorerStatus.Unauthorized, result.Status);
        Assert.Equal(0, content.Downloads);
    }

    [Fact]
    public async Task NoSelection_ReturnsClearMessage()
    {
        var (svc, _, _, _) = Build(ThreeFiles());
        var result = await svc.AnalyzeSelectedFolderAsync(false, default);
        Assert.Equal(SharePointExplorerStatus.InvalidInput, result.Status);
        Assert.Contains("carpeta activa", result.Message);
    }

    [Fact]
    public async Task Results_AreIsolatedPerAuthenticatedUser()
    {
        var shared = new InMemoryAnalysisStore(new MemoryCache(new MemoryCacheOptions()));
        var (svcA, _, _, _) = Build(ThreeFiles(), "userA", shared);
        var (svcB, _, _, _) = Build(ThreeFiles(), "userB", shared);
        shared.SetSelection("userA", new SelectedFolderRef(Drive, "FOLDER1"));

        var run = (await svcA.AnalyzeSelectedFolderAsync(false, default)).Value!;
        var someId = run.Documents[0].Id;

        Assert.NotNull(svcA.GetDocument(someId));
        Assert.Null(svcB.GetCurrentRun());
        Assert.Null(svcB.GetDocument(someId));                 // B no puede abrir el detalle de A
        Assert.Null(shared.GetSelection("userB"));              // ni heredar su carpeta
        Assert.Null(shared.FindReusable("userB", run.Documents[0].File)); // ni su registro de versiones

        var bResult = await svcB.AnalyzeSelectedFolderAsync(false, default);
        Assert.Equal(SharePointExplorerStatus.InvalidInput, bResult.Status); // B sin selección propia no analiza
    }

    [Fact]
    public void ProcessContent_NonPdfBytes_AreUnsupported()
    {
        var (svc, _, _, _) = Build([]);
        var r = svc.ProcessContent(new FileVersion(Drive, "X", "x.pdf", 3, null, null, null), [1, 2, 3]);
        Assert.Equal(DocumentProcessingStatus.Unsupported, r.Status);
    }

    [Fact]
    public void Orchestration_OnlyDependsOnReadInterfaces()
    {
        var ctor = typeof(DocumentProcessingService).GetConstructors().Single();
        var writes = ctor.GetParameters().Where(p => p.ParameterType.Namespace?.StartsWith("Spagoszohobook") == true).SelectMany(p => p.ParameterType.GetMethods(BindingFlags.Public | BindingFlags.Instance))
            .Where(m => System.Text.RegularExpressions.Regex.IsMatch(m.Name, "Upload|Delete|Move|Create|Update|Put|Post|Patch"));
        Assert.Empty(writes);
    }
}
