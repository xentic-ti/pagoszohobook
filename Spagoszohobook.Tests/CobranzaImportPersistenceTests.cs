using System.Text.Json;
using Spagoszohobook.Services.Cobranzas;

namespace Spagoszohobook.Tests;

public sealed class CobranzaImportPersistenceTests
{
    [Fact]
    public void SnapshotRetainsIncompleteRowsAndSourceWithoutInventingAccountingData()
    {
        var incomplete = new CobranzaImportada(6, null, "CBME-1", "", "Cliente", "POR IDENTIFICAR",
            "", "USD", 160.48m, "Voucher no encontrado");
        var source = new CobranzaImportResult("folder", "/octubre", "flujo.xlsx", "/octubre/cobranzas",
            [incomplete], []) { WorkbookDriveId = "drive", WorkbookItemId = "workbook" };
        var restored = JsonSerializer.Deserialize<CobranzaImportResult>(JsonSerializer.Serialize(source))!;
        Assert.Equal(source.ImportId, restored.ImportId);
        Assert.Equal(source.ImportedAt, restored.ImportedAt);
        Assert.Equal("workbook", restored.WorkbookItemId);
        Assert.Equal("drive", restored.WorkbookDriveId);
        Assert.Equal(source.FolderPath, restored.FolderPath);
        Assert.Equal(incomplete, Assert.Single(restored.Rows));
        Assert.False(restored.Rows[0].EsValida);
        Assert.Null(restored.Validation);
    }
}
