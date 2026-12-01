using Microsoft.Data.SqlClient;
using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Spagoszohobook.Services.Cobranzas;

/// <summary>Persistencia sobre el esquema 01/02/03. No crea ni altera objetos SQL.</summary>
public sealed class SqlCobroJournal(IConfiguration config) : ICobroJournal
{
    internal const string Format = "CobroRegistroV1";
    private sealed record Envelope(string Formato, CobroEntry Registro);
    internal static string Serialize(CobroEntry entry) => JsonSerializer.Serialize(new Envelope(Format, entry));
    internal static CobroEntry Deserialize(string json) => JsonSerializer.Deserialize<Envelope>(json) is { Formato: Format } envelope
        ? envelope.Registro : throw new InvalidOperationException("El registro de Zoho existente requiere revisión; no se sobrescribirá su respuesta.");

    private async Task<SqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = config.GetConnectionString("Spagoszohobook");
        if (string.IsNullOrWhiteSpace(connection)) throw new InvalidOperationException("Configura la conexión SQL de la aplicación para registrar los pagos.");
        var sql = new SqlConnection(connection);
        try
        {
            await sql.OpenAsync(ct);
            using var command = new SqlCommand("""
                SELECT CASE WHEN OBJECT_ID(N'dbo.RegistrosZohoBooks',N'U') IS NOT NULL
                  AND OBJECT_ID(N'dbo.MovimientosBancarios',N'U') IS NOT NULL
                  AND OBJECT_ID(N'dbo.MovimientoFactura',N'U') IS NOT NULL
                  AND OBJECT_ID(N'dbo.DocumentosBancarios',N'U') IS NOT NULL
                  AND OBJECT_ID(N'dbo.Facturas',N'U') IS NOT NULL
                  AND OBJECT_ID(N'dbo.CuentasBancarias',N'U') IS NOT NULL THEN 1 ELSE 0 END
                """, sql);
            if (Convert.ToInt32(await command.ExecuteScalarAsync(ct)) != 1)
                throw new InvalidOperationException("La conexión SQL no apunta al esquema de la aplicación. Comprueba la instancia y la base que contienen las tablas de los scripts 01, 02 y 03.");
            return sql;
        }
        catch { await sql.DisposeAsync(); throw; }
    }

    public async Task<CobroIntent> PrepareAsync(CobroIntent intent, CancellationToken ct)
    {
        await using var sql = await OpenAsync(ct);
        using var invoice = new SqlCommand("SELECT RucEmisor,ImporteTotal,FechaEmision,SaldoPendiente FROM dbo.Facturas WHERE ZohoInvoiceId=@id", sql);
        invoice.Parameters.AddWithValue("@id", intent.InvoiceId);
        await using (var reader = await invoice.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
                intent = intent with { IssuerRuc = reader.GetString(0), InvoiceTotal = intent.InvoiceTotal ?? reader.GetDecimal(1),
                    InvoiceDate = intent.InvoiceDate ?? (reader.IsDBNull(2) ? null : DateOnly.FromDateTime(reader.GetDateTime(2))),
                    InvoiceBalance = intent.InvoiceBalance ?? reader.GetDecimal(3) };
        }
        using var bank = new SqlCommand("SELECT c.NumeroCuenta,b.NombreBanco FROM dbo.CuentasBancarias c JOIN dbo.Bancos b ON b.BancoId=c.BancoId WHERE c.CodigoCuentaZoho=@id AND c.Moneda=@currency AND c.Activo=1 AND b.Activo=1", sql);
        bank.Parameters.AddWithValue("@id", intent.BankId);
        bank.Parameters.AddWithValue("@currency", intent.Row.Moneda);
        await using (var reader = await bank.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                intent = intent with { BankNumber = reader.GetString(0), BankInstitution = reader.GetString(1) };
                if (await reader.ReadAsync(ct)) throw new InvalidOperationException("Hay varias cuentas locales vinculadas a la cuenta de Zoho. Revisa el catálogo de cuentas bancarias.");
            }
        }
        return intent;
    }

    public async Task<ICobroLease> LockAsync(string key, CancellationToken ct)
    {
        var sql = await OpenAsync(ct);
        try
        {
            using var command = new SqlCommand("DECLARE @r int; EXEC @r=sys.sp_getapplock @Resource=@key,@LockMode='Exclusive',@LockOwner='Session',@LockTimeout=0; SELECT @r;", sql);
            command.Parameters.AddWithValue("@key", "CobroZoho:" + key);
            if (Convert.ToInt32(await command.ExecuteScalarAsync(ct)) < 0)
                throw new InvalidOperationException("Esta cobranza está siendo procesada. Espera y actualiza el historial.");
            return new Lease(sql, key);
        }
        catch { await sql.DisposeAsync(); throw; }
    }

    public async Task<IReadOnlyList<CobroEntry>> ListAsync(string user, CancellationToken ct)
    {
        await using var sql = await OpenAsync(ct);
        using var command = new SqlCommand("""
            SELECT TOP (30) RespuestaApi FROM dbo.RegistrosZohoBooks
            WHERE JSON_VALUE(CASE WHEN ISJSON(RespuestaApi)=1 THEN RespuestaApi ELSE N'{}' END,'$.Formato')=@format
              AND JSON_VALUE(CASE WHEN ISJSON(RespuestaApi)=1 THEN RespuestaApi ELSE N'{}' END,'$.Registro.User')=@user
            ORDER BY FechaEnvio DESC, RegistroZohoId DESC
            """, sql);
        command.Parameters.AddWithValue("@format", Format);
        command.Parameters.AddWithValue("@user", user);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<CobroEntry>();
        while (await reader.ReadAsync(ct)) result.Add(Deserialize(reader.GetString(0)));
        return result;
    }

    internal static (string Series, int Number) InvoiceIdentity(CobroIntent intent)
    {
        var match = Regex.Match(intent.Row.Documento.Trim(), @"^([A-Za-z0-9]{1,4})-([0-9]{1,8})$");
        if (!match.Success || !int.TryParse(match.Groups[2].Value, out var number) || number < 1)
            throw new InvalidOperationException("La factura no tiene una serie y correlativo compatibles con el catálogo existente.");
        if (!Regex.IsMatch(intent.IssuerRuc ?? "", @"^[0-9]{11}$"))
            throw new InvalidOperationException("Indica el RUC real del emisor de la factura (11 dígitos) para guardarla en el catálogo existente.");
        if (intent.InvoiceTotal is null or <= 0 || intent.Row.Importe > intent.InvoiceTotal
            || intent.InvoiceBalance is null or < 0 || intent.InvoiceBalance > intent.InvoiceTotal || intent.Row.Importe > intent.InvoiceBalance)
            throw new InvalidOperationException("Falta el importe total real de la factura de Zoho o no coincide con la cobranza.");
        if (string.IsNullOrWhiteSpace(intent.BankNumber) || intent.BankNumber.Length > 50 || string.IsNullOrWhiteSpace(intent.BankInstitution))
            throw new InvalidOperationException("La cuenta de Zoho no tiene número bancario o banco. Selecciona una cuenta bancaria real o completa su vinculación en CuentasBancarias.");
        return (match.Groups[1].Value, number);
    }

    private sealed class Lease(SqlConnection sql, string key) : ICobroLease
    {
        public async Task<CobroEntry?> ReadAsync(CancellationToken ct)
        {
            using var command = new SqlCommand("SELECT RespuestaApi FROM dbo.RegistrosZohoBooks WHERE ClaveIdempotencia=@key", sql);
            command.Parameters.AddWithValue("@key", key);
            await using var reader = await command.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            if (reader.IsDBNull(0)) throw new InvalidOperationException("Ya existe un registro para esta operación bancaria. Revisa RegistrosZohoBooks antes de continuar.");
            var entry = Deserialize(reader.GetString(0));
            if (await reader.ReadAsync(ct)) throw new InvalidOperationException("Hay varias filas con la misma clave de operación; no se enviará un pago hasta revisarlas.");
            return entry;
        }

        public async Task SaveAsync(CobroEntry entry, CancellationToken ct)
        {
            var identity = InvoiceIdentity(entry.Intent);
            await using var transaction = (SqlTransaction)await sql.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            try
            {
                using var command = new SqlCommand(SaveSql, sql, transaction);
                void P(string name, object? value) => command.Parameters.AddWithValue(name, value ?? DBNull.Value);
                P("@key", key); P("@user", Guid.TryParse(entry.User, out var oid) ? oid : DBNull.Value);
                P("@json", Serialize(entry)); P("@state", entry.State); P("@payment", entry.PaymentId);
                P("@message", entry.Message.Length > 500 ? entry.Message[..500] : entry.Message);
                P("@now", entry.UpdatedAt.UtcDateTime); P("@customer", entry.Intent.CustomerId); P("@customerName", entry.Intent.Row.Cliente);
                P("@bankZoho", entry.Intent.BankId); P("@bankName", entry.Intent.BankInstitution!.Trim());
                P("@bankCode", "Z" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(entry.Intent.BankInstitution.Trim().ToUpperInvariant())))[..24]);
                P("@bankNumber", entry.Intent.BankNumber); P("@currency", entry.Intent.Row.Moneda);
                P("@invoiceZoho", entry.Intent.InvoiceId); P("@ruc", entry.Intent.IssuerRuc); P("@series", identity.Series); P("@number", identity.Number);
                P("@total", entry.Intent.InvoiceTotal); P("@issueDate", entry.Intent.InvoiceDate?.ToDateTime(TimeOnly.MinValue));
                P("@balance", entry.Intent.InvoiceBalance);
                P("@date", entry.Intent.Row.Fecha!.Value.ToDateTime(TimeOnly.MinValue)); P("@operation", entry.Intent.Row.Operacion);
                P("@amount", entry.Intent.Row.Importe); P("@description", $"Cobranza {entry.Intent.Row.Voucher} · {entry.Intent.Row.Documento}");
                P("@drive", entry.Intent.Row.VoucherDriveId); P("@item", entry.Intent.Row.VoucherItemId);
                P("@file", entry.Intent.Row.VoucherArchivo); P("@url", entry.Intent.Row.VoucherUrl);
                P("@hash", entry.PdfHash); P("@size", entry.PdfSize);
                await command.ExecuteNonQueryAsync(ct);
                await transaction.CommitAsync(ct);
            }
            catch { await transaction.RollbackAsync(CancellationToken.None); throw; }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                using var command = new SqlCommand("EXEC sys.sp_releaseapplock @Resource=@key,@LockOwner='Session'", sql);
                command.Parameters.AddWithValue("@key", "CobroZoho:" + key);
                await command.ExecuteNonQueryAsync(CancellationToken.None);
            }
            finally { await sql.DisposeAsync(); }
        }
    }

    internal const string SaveSql = """
        SET ANSI_NULLS ON;
        SET QUOTED_IDENTIFIER ON;
        SET ANSI_PADDING ON;
        SET ANSI_WARNINGS ON;
        SET ARITHABORT ON;
        SET CONCAT_NULL_YIELDS_NULL ON;
        SET NUMERIC_ROUNDABORT OFF;
        DECLARE @lock int;
        EXEC @lock=sys.sp_getapplock @Resource=N'CobroZoho:Catalogos',@LockMode='Exclusive',@LockOwner='Transaction',@LockTimeout=5000;
        IF @lock < 0 THROW 50001,'Los catálogos están siendo actualizados. Reintenta la operación.',1;
        DECLARE @usuario int=(SELECT UsuarioId FROM dbo.Usuarios WHERE EntraObjectId=@user AND Activo=1);
        IF @usuario IS NULL THROW 50001,'No existe un usuario activo vinculado a esta sesión Microsoft en Usuarios.',1;
        DECLARE @registro bigint,@movimiento bigint,@factura bigint,@cliente int,@cuenta int,@banco int,@documento bigint,@previousPayment nvarchar(100);
        SELECT @registro=RegistroZohoId,@movimiento=MovimientoId,@previousPayment=ZohoPaymentId FROM dbo.RegistrosZohoBooks WHERE ClaveIdempotencia=@key;
        IF @registro IS NULL
        BEGIN
            SELECT @cliente=ClienteId FROM dbo.Clientes WHERE ZohoContactId=@customer AND Activo=1;
            IF @cliente IS NULL
            BEGIN
                IF EXISTS(SELECT 1 FROM dbo.Clientes WHERE ZohoContactId=@customer) THROW 50001,'El cliente local está inactivo.',1;
                INSERT dbo.Clientes(RazonSocial,ZohoContactId) VALUES(@customerName,@customer);
                SET @cliente=SCOPE_IDENTITY();
            END;
            IF (SELECT COUNT(*) FROM dbo.CuentasBancarias WHERE CodigoCuentaZoho=@bankZoho AND Moneda=@currency)>1
                THROW 50001,'Hay varias cuentas vinculadas al mismo ID de Zoho.',1;
            SELECT @cuenta=c.CuentaBancariaId FROM dbo.CuentasBancarias c JOIN dbo.Bancos b ON b.BancoId=c.BancoId
                WHERE c.CodigoCuentaZoho=@bankZoho AND c.Moneda=@currency AND c.Activo=1 AND b.Activo=1;
            IF @cuenta IS NULL
            BEGIN
                IF EXISTS(SELECT 1 FROM dbo.CuentasBancarias WHERE CodigoCuentaZoho=@bankZoho)
                    THROW 50001,'La cuenta local vinculada está inactiva o tiene otra moneda.',1;
                IF (SELECT COUNT(*) FROM dbo.Bancos WHERE CodigoBanco=@bankCode OR NombreBanco=@bankName)>1
                    THROW 50001,'Hay varios bancos locales coincidentes; revisa la vinculación de la cuenta.',1;
                SELECT @banco=BancoId FROM dbo.Bancos WHERE CodigoBanco=@bankCode OR NombreBanco=@bankName;
                IF @banco IS NULL
                BEGIN
                    INSERT dbo.Bancos(NombreBanco,CodigoBanco) VALUES(@bankName,@bankCode);
                    SET @banco=SCOPE_IDENTITY();
                END;
                IF EXISTS(SELECT 1 FROM dbo.Bancos WHERE BancoId=@banco AND Activo=0) THROW 50001,'El banco local está inactivo.',1;
                SELECT @cuenta=CuentaBancariaId FROM dbo.CuentasBancarias WHERE BancoId=@banco AND NumeroCuenta=@bankNumber AND Moneda=@currency;
                IF @cuenta IS NOT NULL AND EXISTS(SELECT 1 FROM dbo.CuentasBancarias WHERE CuentaBancariaId=@cuenta AND (Activo=0 OR (CodigoCuentaZoho IS NOT NULL AND CodigoCuentaZoho<>@bankZoho)))
                    THROW 50001,'La cuenta bancaria existente tiene otra vinculación o está inactiva.',1;
                IF @cuenta IS NULL
                BEGIN
                    INSERT dbo.CuentasBancarias(BancoId,NumeroCuenta,Moneda,CodigoCuentaZoho) VALUES(@banco,@bankNumber,@currency,@bankZoho);
                    SET @cuenta=SCOPE_IDENTITY();
                END
                ELSE UPDATE dbo.CuentasBancarias SET CodigoCuentaZoho=@bankZoho WHERE CuentaBancariaId=@cuenta;
            END;
            SELECT @factura=FacturaId FROM dbo.Facturas WHERE ZohoInvoiceId=@invoiceZoho;
            IF @factura IS NULL SELECT @factura=FacturaId FROM dbo.Facturas WHERE RucEmisor=@ruc AND TipoComprobanteCodigo='01' AND Serie=@series AND Numero=@number;
            IF @factura IS NOT NULL AND EXISTS(SELECT 1 FROM dbo.Facturas WHERE FacturaId=@factura AND
                (ClienteId<>@cliente OR RucEmisor<>@ruc OR Serie<>@series OR Numero<>@number OR Moneda<>@currency OR ImporteTotal<>@total OR (ZohoInvoiceId IS NOT NULL AND ZohoInvoiceId<>@invoiceZoho)))
                THROW 50001,'La factura del catálogo local no coincide con la factura de Zoho. Revisa sus datos.',1;
            IF @factura IS NULL
            BEGIN
                INSERT dbo.Facturas(ClienteId,ZohoInvoiceId,RucEmisor,TipoComprobanteCodigo,Serie,Numero,FechaEmision,Moneda,ImporteTotal,SaldoPendiente)
                    VALUES(@cliente,@invoiceZoho,@ruc,'01',@series,@number,@issueDate,@currency,@total,@balance);
                SET @factura=SCOPE_IDENTITY();
            END
            ELSE UPDATE dbo.Facturas SET ZohoInvoiceId=COALESCE(ZohoInvoiceId,@invoiceZoho) WHERE FacturaId=@factura;
            IF (SELECT COUNT(*) FROM dbo.MovimientosBancarios WHERE CuentaBancariaId=@cuenta AND FechaOperacion=@date AND NumeroOperacion=@operation)>1
                THROW 50001,'Hay varias operaciones bancarias locales coincidentes; revisa los duplicados.',1;
            SELECT @movimiento=MovimientoId FROM dbo.MovimientosBancarios WHERE CuentaBancariaId=@cuenta AND FechaOperacion=@date AND NumeroOperacion=@operation;
            IF @movimiento IS NOT NULL AND EXISTS(SELECT 1 FROM dbo.MovimientosBancarios WHERE MovimientoId=@movimiento AND (Importe<>@amount OR Moneda<>@currency OR (ClienteId IS NOT NULL AND ClienteId<>@cliente)))
                THROW 50001,'El movimiento existente tiene otro importe, moneda o cliente.',1;
            IF @movimiento IS NOT NULL AND EXISTS(SELECT 1 FROM dbo.RegistrosZohoBooks WHERE MovimientoId=@movimiento)
                THROW 50001,'El movimiento existente ya tiene un registro en Zoho. No se creará otro pago.',1;
            IF @movimiento IS NULL
            BEGIN
                INSERT dbo.MovimientosBancarios(CuentaBancariaId,ClienteId,FechaOperacion,NumeroOperacion,Descripcion,Importe,Moneda)
                    VALUES(@cuenta,@cliente,@date,@operation,@description,@amount,@currency);
                SET @movimiento=SCOPE_IDENTITY();
            END;
            UPDATE dbo.MovimientosBancarios SET ClienteId=COALESCE(ClienteId,@cliente) WHERE MovimientoId=@movimiento;
            IF EXISTS(SELECT 1 FROM dbo.MovimientoFactura WHERE MovimientoId=@movimiento AND (FacturaId<>@factura OR ImporteAplicado<>@amount))
                THROW 50001,'El movimiento tiene otra aplicación a facturas. Revisa la conciliación existente.',1;
            IF NOT EXISTS(SELECT 1 FROM dbo.MovimientoFactura WHERE MovimientoId=@movimiento AND FacturaId=@factura)
                INSERT dbo.MovimientoFactura(MovimientoId,FacturaId,ImporteAplicado) VALUES(@movimiento,@factura,@amount);
            SELECT @documento=DocumentoRecibidoId FROM dbo.DocumentosRecibidos WHERE GraphDriveId=@drive AND GraphItemId=@item;
            IF @documento IS NULL
            BEGIN
                INSERT dbo.DocumentosRecibidos(GraphDriveId,GraphItemId,NombreArchivo,RutaSharePoint,Extension,TipoDocumento,UsuarioRegistroId)
                    VALUES(@drive,@item,@file,@url,N'.pdf',N'BankPaymentReceipt',@usuario);
                SET @documento=SCOPE_IDENTITY();
            END;
            IF NOT EXISTS(SELECT 1 FROM dbo.DocumentosBancarios WHERE MovimientoId=@movimiento AND DocumentoRecibidoId=@documento)
                INSERT dbo.DocumentosBancarios(MovimientoId,DocumentoRecibidoId,TipoDocumento) VALUES(@movimiento,@documento,N'BankPaymentReceipt');
            INSERT dbo.RegistrosZohoBooks(MovimientoId,EstadoEnvio,ClaveIdempotencia,RespuestaApi,FechaEnvio)
                VALUES(@movimiento,@state,@key,@json,@now);
            SET @registro=SCOPE_IDENTITY();
        END;
        UPDATE dbo.RegistrosZohoBooks SET EstadoEnvio=@state,ZohoPaymentId=@payment,RespuestaApi=@json,FechaEnvio=@now WHERE RegistroZohoId=@registro;
        UPDATE dbo.MovimientosBancarios SET Estado=CASE WHEN @payment IS NOT NULL THEN N'RegistradoZoho' WHEN @state=N'Revision' THEN N'Observado' ELSE N'Pendiente' END WHERE MovimientoId=@movimiento;
        IF @payment IS NOT NULL UPDATE dbo.MovimientoFactura SET FechaAplicacion=COALESCE(FechaAplicacion,@now) WHERE MovimientoId=@movimiento;
        IF @payment IS NOT NULL AND @previousPayment IS NULL
            UPDATE f SET SaldoPendiente=@balance-@amount FROM dbo.Facturas f
                JOIN dbo.MovimientoFactura mf ON mf.FacturaId=f.FacturaId WHERE mf.MovimientoId=@movimiento;
        IF @hash IS NOT NULL AND @size IS NOT NULL
        BEGIN
            SELECT @documento=DocumentoRecibidoId FROM dbo.DocumentosRecibidos WHERE GraphDriveId=@drive AND GraphItemId=@item;
            IF NOT EXISTS(SELECT 1 FROM dbo.VersionesArchivo WHERE DocumentoRecibidoId=@documento AND HashSha256=@hash AND EsActual=1)
            BEGIN
                UPDATE dbo.VersionesArchivo SET EsActual=0 WHERE DocumentoRecibidoId=@documento AND EsActual=1;
                INSERT dbo.VersionesArchivo(DocumentoRecibidoId,NumeroVersion,HashSha256,TamanoBytes,UsuarioDeteccionId)
                    SELECT @documento,COALESCE(MAX(NumeroVersion),0)+1,@hash,@size,@usuario FROM dbo.VersionesArchivo WHERE DocumentoRecibidoId=@documento;
            END;
        END;
        INSERT dbo.Conciliaciones(MovimientoId,Estado,FechaConciliacion,Observacion,UsuarioId)
            VALUES(@movimiento,CASE WHEN @payment IS NOT NULL THEN N'Conciliado' ELSE N'Pendiente' END,@now,@message,@usuario);
        INSERT dbo.Auditoria(UsuarioId,Entidad,EntidadId,Accion,FechaEvento,Detalle)
            VALUES(@usuario,N'RegistrosZohoBooks',CONVERT(nvarchar(100),@registro),@state,@now,@json);
        """;
}
