using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Spagoszohobook.Services.Cobranzas;

namespace Spagoszohobook.Tests;

// Usa únicamente 01/02/03 en una base temporal LocalDB. Nunca la base del usuario.
public sealed class SqlCobroJournalTests(TempDatabaseFixture fixture) : IClassFixture<TempDatabaseFixture>
{
    private SqlCobroJournal Store() => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
        { ["ConnectionStrings:Spagoszohobook"] = fixture.ConnectionString }).Build());

    [Fact]
    public async Task ImportsSurviveNewStoreAndPreserveOtherFilesAndUserIsolation()
    {
        var owner = await Entry();
        var other = await Entry();
        SqlCobranzaImports Imports() => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:Spagoszohobook"] = fixture.ConnectionString }).Build());
        var first = new CobranzaImportResult("folder", "/fecha", "flujo.xlsx", "/fecha/cobranzas",
            [owner.Intent.Row with { Observacion = "Comprobante pendiente" }], [])
            { WorkbookDriveId = "drive", WorkbookItemId = Guid.NewGuid().ToString() };
        var second = first with { ImportId = Guid.NewGuid(), WorkbookItemId = Guid.NewGuid().ToString(), Excel = "otro.xlsx" };
        await Imports().SaveAsync(owner.User, first, default);
        await Imports().SaveAsync(owner.User, second, default);
        await Imports().SaveAsync(owner.User, first, default);
        var restored = await Imports().ListAsync(owner.User, default);
        Assert.Equal(2, restored.Count);
        Assert.Equal(first.Rows[0], restored.Single(x => x.ImportId == first.ImportId).Rows[0]);
        Assert.Empty(await Imports().ListAsync(other.User, default));
        Assert.Empty(await Store().ListAsync(owner.User, default)); // Analizar no crea pagos.
    }

    private async Task<CobroEntry> Entry()
    {
        var user = Guid.NewGuid();
        await using var sql = new SqlConnection(fixture.ConnectionString);
        await sql.OpenAsync();
        using var command = new SqlCommand("INSERT dbo.Usuarios(Nombre,Correo,Rol,EntraObjectId) VALUES(N'Usuario pruebas',@email,N'Usuario',@oid)", sql);
        command.Parameters.AddWithValue("@email", user + "@example.test");
        command.Parameters.AddWithValue("@oid", user);
        await command.ExecuteNonQueryAsync();
        var id = Guid.NewGuid().ToString("N");
        var row = new CobranzaImportada(2, new DateOnly(2026,10,7), "CBME-1", id, "Cliente prueba", "FFF1-" + Random.Shared.Next(100,999999),
            "Banco pruebas", "USD", 60, "") { VoucherArchivo="voucher.pdf", VoucherDriveId="drive", VoucherItemId=id };
        var intent = new CobroIntent("123", "Demo", row, id, id, id, "Banco pruebas USD", "banktransfer", ExpectedPdfHash: null,
            IssuerRuc:"20123456789", InvoiceTotal:200, InvoiceDate:new DateOnly(2026,9,1), BankNumber:id, BankInstitution:"Banco pruebas", InvoiceBalance:160.48m);
        return new(CobroRegistrationService.Key(intent), user.ToString(), intent, "Preparado", null, null, "Preparado", DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task UsesOriginalRelationsAndUpdatesBalanceOnlyOnce()
    {
        var store = Store();
        var entry = await Entry();
        await using (var lease = await store.LockAsync(entry.Key, default))
        {
            await lease.SaveAsync(entry, default);
            entry = entry with { State="Creando", PdfHash=new string('A',64), PdfSize=10 };
            await lease.SaveAsync(entry, default);
            entry = entry with { State="PagoCreado", PaymentId=Guid.NewGuid().ToString("N") };
            await lease.SaveAsync(entry, default);
            await lease.SaveAsync(entry with { State="Completo" }, default);
            Assert.Equal("Completo", (await lease.ReadAsync(default))!.State);
        }
        Assert.Single(await store.ListAsync(entry.User, default));
        await using var sql = new SqlConnection(fixture.ConnectionString);
        await sql.OpenAsync();
        using var check = new SqlCommand("""
            SELECT (SELECT COUNT(*) FROM dbo.RegistrosZohoBooks WHERE ClaveIdempotencia=@key),
                (SELECT COUNT(*) FROM dbo.MovimientoFactura mf JOIN dbo.RegistrosZohoBooks r ON r.MovimientoId=mf.MovimientoId WHERE r.ClaveIdempotencia=@key),
                (SELECT COUNT(*) FROM dbo.DocumentosBancarios d JOIN dbo.RegistrosZohoBooks r ON r.MovimientoId=d.MovimientoId WHERE r.ClaveIdempotencia=@key),
                (SELECT SaldoPendiente FROM dbo.Facturas WHERE ZohoInvoiceId=@invoice),
                (SELECT COUNT(*) FROM dbo.VersionesArchivo v JOIN dbo.DocumentosRecibidos d ON d.DocumentoRecibidoId=v.DocumentoRecibidoId WHERE d.GraphItemId=@item),
                (SELECT COUNT(*) FROM dbo.Auditoria a JOIN dbo.RegistrosZohoBooks r ON CONVERT(nvarchar(100),r.RegistroZohoId)=a.EntidadId WHERE a.Entidad=N'RegistrosZohoBooks' AND r.ClaveIdempotencia=@key),
                (SELECT COUNT(*) FROM sys.tables)
            """, sql);
        check.Parameters.AddWithValue("@key", entry.Key); check.Parameters.AddWithValue("@invoice",entry.Intent.InvoiceId); check.Parameters.AddWithValue("@item",entry.Intent.Row.VoucherItemId!);
        await using var reader = await check.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(1,reader.GetInt32(0)); Assert.Equal(1,reader.GetInt32(1)); Assert.Equal(1,reader.GetInt32(2));
        Assert.Equal(100.48m,reader.GetDecimal(3)); Assert.Equal(1,reader.GetInt32(4)); Assert.Equal(4,reader.GetInt32(5));
        Assert.Equal(29,reader.GetInt32(6));
    }

    [Fact]
    public async Task InvalidCatalogDataCannotCreateAPartialPaymentRecord()
    {
        var store=Store(); var entry=await Entry();
        await using (var lease=await store.LockAsync(entry.Key,default))
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => lease.SaveAsync(entry with { Intent=entry.Intent with { IssuerRuc=null } },default));
            Assert.Null(await lease.ReadAsync(default));
        }
        Assert.Empty(await store.ListAsync(entry.User,default));
    }

    [Fact]
    public async Task CompetingRequestsCannotAcquireTheSameOperationLock()
    {
        var entry=await Entry();
        await using var lease=await Store().LockAsync(entry.Key,default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Store().LockAsync(entry.Key,default));
    }

    [Fact]
    public async Task RetrievesRucAndAccountFromExistingCatalogs()
    {
        var store=Store(); var entry=await Entry();
        await using (var lease=await store.LockAsync(entry.Key,default)) await lease.SaveAsync(entry,default);
        var prepared=await store.PrepareAsync(entry.Intent with { IssuerRuc=null, BankNumber=null, BankInstitution=null },default);
        Assert.Equal(entry.Intent.IssuerRuc,prepared.IssuerRuc);
        Assert.Equal(entry.Intent.BankNumber,prepared.BankNumber);
        Assert.Equal(entry.Intent.BankInstitution,prepared.BankInstitution);
    }
}

public sealed class CobroSchemaContractTests
{
    [Fact]
    public void ExistingResponseColumnPreservesRetryMetadata()
    {
        var row = new CobranzaImportada(2, new DateOnly(2026,10,7), "voucher", "123", "Cliente", "FFF1-2791", "BCP", "USD",60,"");
        var intent = new CobroIntent("org","Demo",row,"invoice","customer","bank","BCP","banktransfer",
            IssuerRuc:"20123456789",InvoiceTotal:200,BankNumber:"12345",BankInstitution:"BCP",InvoiceBalance:100);
        var entry = new CobroEntry("key","user",intent,"AdjuntoPendiente","payment",new string('A',64),"Pendiente",DateTimeOffset.UtcNow,30);
        Assert.Equal(entry,SqlCobroJournal.Deserialize(SqlCobroJournal.Serialize(entry)));
        Assert.Equal(("FFF1",2791),SqlCobroJournal.InvoiceIdentity(intent));
        Assert.Throws<InvalidOperationException>(() => SqlCobroJournal.InvoiceIdentity(intent with { IssuerRuc=null }));
        Assert.Throws<InvalidOperationException>(() => SqlCobroJournal.InvoiceIdentity(intent with { BankNumber=null }));
    }
}
