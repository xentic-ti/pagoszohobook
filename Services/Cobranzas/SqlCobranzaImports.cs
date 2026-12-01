using Microsoft.Data.SqlClient;
using System.Data;
using System.Text;
using System.Text.Json;

namespace Spagoszohobook.Services.Cobranzas;

// Los resultados del lector se conservan separados de los movimientos contables.
public sealed class SqlCobranzaImports(IConfiguration configuration)
{
    private const string Engine = "CobranzasExcelV1";
    public async Task<IReadOnlyList<CobranzaImportResult>> ListAsync(string user, CancellationToken ct)
    {
        await using var sql = new SqlConnection(configuration.GetConnectionString("Spagoszohobook"));
        await sql.OpenAsync(ct);
        using var cmd = new SqlCommand("""
            SELECT p.EvidenciasClasificacion FROM dbo.ProcesamientosDocumento p
            JOIN dbo.Usuarios u ON u.UsuarioId=p.UsuarioId
            WHERE u.EntraObjectId=@user AND p.VersionMotor=@engine
            ORDER BY p.ProcesamientoId DESC
            """, sql);
        cmd.Parameters.AddWithValue("@user", Guid.Parse(user));
        cmd.Parameters.AddWithValue("@engine", Engine);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        var results = new List<CobranzaImportResult>();
        while (await reader.ReadAsync(ct))
            results.Add(JsonSerializer.Deserialize<CobranzaImportResult>(reader.GetString(0))
                ?? throw new InvalidOperationException("Una importación guardada no tiene un formato válido."));
        return results;
    }

    public async Task SaveAsync(string user, CobranzaImportResult result, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(result.WorkbookDriveId) || string.IsNullOrWhiteSpace(result.WorkbookItemId))
            throw new InvalidOperationException("Falta la identidad del Excel de SharePoint. Vuelve a analizarlo.");
        var json = JsonSerializer.Serialize(result);
        // Huella del rango analizado, no del archivo XLSX binario (Graph entrega celdas).
        var range = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result.Rows));
        await using var sql = new SqlConnection(configuration.GetConnectionString("Spagoszohobook"));
        await sql.OpenAsync(ct);
        await using var tx = (SqlTransaction)await sql.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        using var cmd = new SqlCommand("""
            SET ANSI_NULLS ON; SET QUOTED_IDENTIFIER ON; SET ANSI_PADDING ON;
            SET ANSI_WARNINGS ON; SET ARITHABORT ON; SET CONCAT_NULL_YIELDS_NULL ON; SET NUMERIC_ROUNDABORT OFF;
            DECLARE @lock int;
            EXEC @lock=sys.sp_getapplock @Resource=N'CobranzasExcel:Importaciones',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
            IF @lock<0 THROW 50001,'Otra importación está guardándose. Reintenta.',1;
            DECLARE @uid int=(SELECT UsuarioId FROM dbo.Usuarios WHERE EntraObjectId=@user AND Activo=1);
            IF @uid IS NULL THROW 50001,'El usuario no está activo en el catálogo local.',1;
            DECLARE @existing bigint=(SELECT TOP (1) ProcesamientoId FROM dbo.ProcesamientosDocumento
                WHERE UsuarioId=@uid AND VersionMotor=@engine
                AND JSON_VALUE(CASE WHEN ISJSON(EvidenciasClasificacion)=1 THEN EvidenciasClasificacion ELSE N'{}' END,'$.ImportId')=@import);
            IF @existing IS NOT NULL
                UPDATE dbo.ProcesamientosDocumento SET EvidenciasClasificacion=@json WHERE ProcesamientoId=@existing;
            ELSE BEGIN
                DECLARE @doc bigint=(SELECT DocumentoRecibidoId FROM dbo.DocumentosRecibidos WHERE GraphDriveId=@drive AND GraphItemId=@item);
                IF @doc IS NULL BEGIN
                    INSERT dbo.DocumentosRecibidos(GraphDriveId,GraphItemId,NombreArchivo,Extension,UsuarioRegistroId)
                    VALUES(@drive,@item,@name,N'.xlsx',@uid);
                    SET @doc=SCOPE_IDENTITY();
                END;
                DECLARE @version bigint=(SELECT TOP (1) VersionArchivoId FROM dbo.VersionesArchivo WHERE DocumentoRecibidoId=@doc AND HashSha256=@hash);
                IF @version IS NULL BEGIN
                    DECLARE @n int=ISNULL((SELECT MAX(NumeroVersion) FROM dbo.VersionesArchivo WHERE DocumentoRecibidoId=@doc),0)+1;
                    UPDATE dbo.VersionesArchivo SET EsActual=0 WHERE DocumentoRecibidoId=@doc AND EsActual=1;
                    INSERT dbo.VersionesArchivo(DocumentoRecibidoId,NumeroVersion,HashSha256,TamanoBytes,UsuarioDeteccionId)
                    VALUES(@doc,@n,@hash,@size,@uid);
                    SET @version=SCOPE_IDENTITY();
                END;
                INSERT dbo.ProcesamientosDocumento(VersionArchivoId,EstadoProcesamiento,EvidenciasClasificacion,
                    MotivoClasificacion,VersionMotor,UsuarioId,FechaFin)
                VALUES(@version,N'Processed',@json,N'Lectura del rango Excel: huella y tamaño del JSON analizado, no del XLSX binario.',@engine,@uid,SYSDATETIME());
            END;
            """, sql, tx);
        void P(string name, object value) => cmd.Parameters.AddWithValue(name, value);
        P("@user", Guid.Parse(user)); P("@engine", Engine); P("@import", result.ImportId.ToString());
        P("@json", json); P("@drive", result.WorkbookDriveId); P("@item", result.WorkbookItemId);
        P("@name", result.Excel); P("@hash", CobroRegistrationService.Hash(range)); P("@size", range.LongLength);
        await cmd.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }
}
