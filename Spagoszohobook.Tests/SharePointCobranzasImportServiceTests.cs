using System.IO.Compression;
using System.Text;
using System.Net;
using System.Text.Json;
using Spagoszohobook.Models;
using Spagoszohobook.Models.Documents;
using Spagoszohobook.Services;
using Spagoszohobook.Services.Cobranzas;
using Spagoszohobook.Services.Configuration;
using Spagoszohobook.Services.Documents;

namespace Spagoszohobook.Tests;

public sealed class SharePointCobranzasImportServiceTests
{
    [Fact]
    public async Task BrowsesSelectedFolderInsteadOfAssumingTempPath()
    {
        var explorer = new Explorer();
        var service = new SharePointCobranzasImportService(new ActiveFolder(), explorer, new NoDownload(), new FlujoEfectivoReader());
        var (root, error) = await service.BrowseAsync(null, CancellationToken.None);
        var (selected, selectedError) = await service.BrowseAsync("date-id", CancellationToken.None);

        Assert.Null(error);
        Assert.Null(selectedError);
        Assert.Equal("temp", Assert.Single(root!.Folders).Nombre);
        Assert.Equal("2026-10-07", selected!.CurrentFolder.Nombre);
        Assert.Equal(["root", "date-id"], explorer.Visited);
    }

    [Fact]
    public async Task ReadsSelectedExcelThroughGraphWithoutDownloadingOrUploadingFile()
    {
        object[] header = ["Fecha de operación", "", "", "", "", "", "Numero de operación", "Cliente/Proveedor", "", "Número de documento", "", "", "", "", "", "", "Número de voucher"];
        object[] data = [46297, "", "", 0, 100.50m, "", 123, "Cliente A", "", "FFF1-100", "BCP", "Cobranza", "", "", "", "", "CBME-1"];
        var text = data.Select(x => Convert.ToString(x, System.Globalization.CultureInfo.InvariantCulture) ?? "").ToArray();
        text[6] = "00123";
        var json = JsonSerializer.Serialize(new { rowIndex = 0, columnIndex = 0,
            values = new[] { header, data }, text = new[] { header.Select(x => x.ToString()).ToArray(), text } });
        var factory = new GraphFactory(json);
        var service = new SharePointCobranzasImportService(new ActiveFolder(), new Explorer(),
            new NoDownload(), new FlujoEfectivoReader(), factory);

        var (result, error) = await service.ImportAsync("date-id", "excel-id", "date-id", CancellationToken.None);

        Assert.Null(error);
        Assert.Equal("flujo.xlsx", result!.Excel);
        var row = Assert.Single(result.Rows);
        Assert.Equal("00123", row.Operacion);
        Assert.Equal(100.50m, row.Importe);
        Assert.Equal("CBME-1.pdf", row.VoucherArchivo);
        Assert.True(row.EsValida);
        Assert.Contains("/items/excel-id/workbook/worksheets/Tabla_FlujoEfectivoXENTIC/usedRange", factory.Request!.AbsolutePath);
        Assert.Equal(HttpMethod.Get, factory.Method);
    }

    private sealed class GraphFactory(string json) : HttpMessageHandler, IHttpClientFactory
    {
        public Uri? Request { get; private set; }
        public HttpMethod? Method { get; private set; }
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(GraphDelegated.HttpClientName, name);
            return new HttpClient(this) { BaseAddress = new Uri(GraphDelegated.BaseAddress) };
        }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Request = request.RequestUri;
            Method = request.Method;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class ActiveFolder : IActiveFolderProvider
    {
        public Task<ActiveFolderResult> GetVerifiedActiveAsync(CancellationToken ct) =>
            Task.FromResult(new ActiveFolderResult(ActiveFolderState.Ready, "",
                new SelectedFolderRef("drive-id", "bank-documents-id")));
    }

    private sealed class Explorer : ISharePointExplorerService
    {
        public List<string> Visited { get; } = [];
        public Task<SharePointExplorerResult<SharePointFolderContents>> ListFolderItemsAsync(
            string driveId, string folderItemId, CancellationToken ct)
        {
            Assert.Equal("drive-id", driveId);
            Visited.Add(folderItemId);
            var folder = folderItemId switch
            {
                "root" => new SharePointFolderModel("root-id", "Documentos", "/", driveId, null),
                "date-id" => new SharePointFolderModel("date-id", "2026-10-07", "/temp/2026-10-07", driveId, null),
                _ => new SharePointFolderModel("temp-id", "temp", "/temp", driveId, null)
            };
            IReadOnlyList<SharePointFolderModel> children = folderItemId == "root"
                ? [new SharePointFolderModel("temp-id", "temp", "/temp", driveId, null)]
                : [new SharePointFolderModel("date-id", "2026-10-07", "/temp/2026-10-07", driveId, null)];
            IReadOnlyList<SharePointDocumentModel> files = folderItemId == "date-id"
                ? [new SharePointDocumentModel("excel-id", "flujo.xlsx", ".xlsx", 100, DateTimeOffset.UtcNow,
                    "https://example.sharepoint.com/flujo.xlsx", driveId),
                   new SharePointDocumentModel("pdf-id", "CBME-1.pdf", ".pdf", 100, DateTimeOffset.UtcNow,
                    "https://example.sharepoint.com/CBME-1.pdf", driveId)] : [];
            return Task.FromResult(SharePointExplorerResult<SharePointFolderContents>.Success(
                new SharePointFolderContents(folder, [], children, files)));
        }

        public Task<SharePointExplorerResult<SharePointSiteModel>> ResolveSiteAsync(string siteUrl, CancellationToken ct) => throw new NotImplementedException();
        public SharePointSiteModel? GetSelectedSite() => throw new NotImplementedException();
        public Task<SharePointExplorerResult<IReadOnlyList<SharePointLibraryModel>>> ListDocumentLibrariesAsync(SharePointSiteModel site, CancellationToken ct) => throw new NotImplementedException();
        public Task<SharePointExplorerResult<IReadOnlyList<SharePointFolderModel>>> ListFoldersAsync(string driveId, string folderItemId, CancellationToken ct) => throw new NotImplementedException();
        public Task<SharePointExplorerResult<SharePointDocumentModel>> GetFileMetadataAsync(string driveId, string itemId, CancellationToken ct) => throw new NotImplementedException();
        public Task<SharePointExplorerResult<bool>> FolderExistsAsync(string driveId, string folderItemId, CancellationToken ct) => throw new NotImplementedException();
    }

    private sealed class NoDownload : ISharePointFileContentService
    {
        public Task<SharePointExplorerResult<FileVersion>> GetVersionAsync(string driveId, string itemId, CancellationToken ct) => throw new NotImplementedException();
        public Task<SharePointExplorerResult<byte[]>> DownloadAsync(string driveId, string itemId, CancellationToken ct) => throw new NotImplementedException();
    }
}
