/* =====================================================================================
   01_Esquema_Propuesto.sql
   Spagoszohobook / XenticCobranzas - Esquema propuesto (28 tablas)

   - Para una BASE NUEVA y VACIA. No modifica ni elimina ninguna base existente.
   - NO crea la base de datos y NO contiene rutas de archivos MDF/LDF: cree la base
     desde SSMS (o con CREATE DATABASE sin FILENAME) y seleccionela antes de ejecutar.
   - Compatible con SQL Server 2016 SP1 o superior, incluida la edicion Express y SQL Server 2025
     LocalDB ((localdb)\MSSQLLocalDB).
     No usa caracteristicas de SQL Server 2022/2025 (JSON nativo, OPTIMIZED_LOCKING,
     LEDGER, vector, etc.). No fija COMPATIBILITY_LEVEL ni COLLATION.
   - Solo contiene tablas, claves primarias y valores por defecto.
     Claves foraneas, unicidades, CHECK e indices: 02_Restricciones_Indices.sql.
   - No inserta datos (ni reales ni ficticios).
   - Orden: 01 -> 02. Cada script se detiene si no encuentra el estado esperado.
   ===================================================================================== */

SET NOCOUNT ON;
GO

-- Proteccion 1: no ejecutar en bases del sistema.
IF DB_ID() IN (1, 2, 3, 4)
BEGIN
    RAISERROR(N'Seleccione una base de datos NUEVA (no master/tempdb/model/msdb) antes de ejecutar este script.', 16, 1);
    SET NOEXEC ON;
END
GO

-- Proteccion 2: no ejecutar sobre una base que ya contiene tablas de este esquema.
IF OBJECT_ID(N'dbo.Usuarios', N'U') IS NOT NULL
   OR OBJECT_ID(N'dbo.Clientes', N'U') IS NOT NULL
   OR OBJECT_ID(N'dbo.Facturas', N'U') IS NOT NULL
   OR OBJECT_ID(N'dbo.DocumentosRecibidos', N'U') IS NOT NULL
BEGIN
    RAISERROR(N'La base seleccionada ya contiene tablas de este esquema. Este script es solo para una base nueva y vacia.', 16, 1);
    SET NOEXEC ON;
END
GO

-- Opciones de sesion exigidas para columnas calculadas persistidas e indices filtrados/sobre ellas.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
GO

/* =====================================================================================
   A. TABLAS ORIGINALES (15) - se conservan; las diferencias estan marcadas con [CAMBIO]
   ===================================================================================== */

CREATE TABLE [dbo].[Usuarios](
    [UsuarioId]      int IDENTITY(1,1) NOT NULL,
    [Nombre]         nvarchar(150) NOT NULL,
    [Correo]         nvarchar(255) NOT NULL,
    [Rol]            nvarchar(50)  NOT NULL,
    [Activo]         bit NOT NULL CONSTRAINT [DF_Usuarios_Activo] DEFAULT (1),
    -- [CAMBIO] Identificador del objeto en Microsoft Entra ID (claim "oid"). Nulo hasta el primer inicio de sesion.
    [EntraObjectId]  uniqueidentifier NULL,
    CONSTRAINT [PK_Usuarios] PRIMARY KEY CLUSTERED ([UsuarioId])
);
GO

CREATE TABLE [dbo].[Auditoria](
    [AuditoriaId] bigint IDENTITY(1,1) NOT NULL,
    [UsuarioId]   int NULL,
    [Entidad]     nvarchar(100) NOT NULL,
    [EntidadId]   nvarchar(100) NOT NULL,
    [Accion]      nvarchar(50)  NOT NULL,
    [FechaEvento] datetime2(0)  NOT NULL CONSTRAINT [DF_Auditoria_Fecha] DEFAULT (SYSDATETIME()),
    [Detalle]     nvarchar(max) NULL,
    CONSTRAINT [PK_Auditoria] PRIMARY KEY CLUSTERED ([AuditoriaId])
);
GO

CREATE TABLE [dbo].[Bancos](
    [BancoId]     int IDENTITY(1,1) NOT NULL,
    [NombreBanco] nvarchar(150) NOT NULL,
    [CodigoBanco] nvarchar(30)  NOT NULL,
    [Activo]      bit NOT NULL CONSTRAINT [DF_Bancos_Activo] DEFAULT (1),
    CONSTRAINT [PK_Bancos] PRIMARY KEY CLUSTERED ([BancoId])
);
GO

CREATE TABLE [dbo].[Clientes](
    [ClienteId]         int IDENTITY(1,1) NOT NULL,
    [RUC]               varchar(11)   NULL,
    [RazonSocial]       nvarchar(200) NOT NULL,
    [NombreAlternativo] nvarchar(200) NULL,
    [ZohoContactId]     nvarchar(100) NULL,
    [Activo]            bit NOT NULL CONSTRAINT [DF_Clientes_Activo] DEFAULT (1),
    CONSTRAINT [PK_Clientes] PRIMARY KEY CLUSTERED ([ClienteId])
);
GO

CREATE TABLE [dbo].[CuentasBancarias](
    [CuentaBancariaId] int IDENTITY(1,1) NOT NULL,
    [BancoId]          int NOT NULL,
    [NumeroCuenta]     nvarchar(50) NOT NULL,
    [Moneda]           char(3) NOT NULL,
    [TipoCuenta]       nvarchar(40)  NULL,
    [CodigoCuentaZoho] nvarchar(100) NULL,
    [Activo]           bit NOT NULL CONSTRAINT [DF_CuentasBancarias_Activo] DEFAULT (1),
    CONSTRAINT [PK_CuentasBancarias] PRIMARY KEY CLUSTERED ([CuentaBancariaId])
);
GO

CREATE TABLE [dbo].[RubrosFlujoEfectivo](
    [RubroId]     int IDENTITY(1,1) NOT NULL,
    [NombreRubro] nvarchar(150) NOT NULL,
    [Actividad]   nvarchar(50)  NULL,
    [Naturaleza]  nvarchar(30)  NULL,
    [Activo]      bit NOT NULL CONSTRAINT [DF_Rubros_Activo] DEFAULT (1),
    CONSTRAINT [PK_RubrosFlujoEfectivo] PRIMARY KEY CLUSTERED ([RubroId])
);
GO

CREATE TABLE [dbo].[TiposCambio](
    [TipoCambioId] int IDENTITY(1,1) NOT NULL,
    [Fecha]        date NOT NULL,
    [TipoCambio]   decimal(18,6) NOT NULL,
    [MonedaOrigen]  char(3) NOT NULL,
    [MonedaDestino] char(3) NOT NULL,
    [Fuente]       nvarchar(80) NULL,
    [Tipo]         nvarchar(30) NULL,
    CONSTRAINT [PK_TiposCambio] PRIMARY KEY CLUSTERED ([TipoCambioId])
);
GO

CREATE TABLE [dbo].[Facturas](
    [FacturaId]       bigint IDENTITY(1,1) NOT NULL,
    [ClienteId]       int NOT NULL,
    [ZohoInvoiceId]   nvarchar(100) NULL,
    -- [CAMBIO] Identidad del comprobante: RUC emisor + tipo (catalogo SUNAT 01/03/07/08) + serie + numero.
    -- Dos emisores pueden usar la misma serie y numero; solo la combinacion completa es unica (ver 02).
    [RucEmisor]       varchar(11) NOT NULL,
    [TipoComprobanteCodigo] char(2) NOT NULL,
    [Serie]           varchar(4)  NOT NULL,
    [Numero]          int NOT NULL,             -- correlativo sin ceros a la izquierda (maximo 8 digitos)
    -- [CAMBIO] Forma normalizada serie-numero (p. ej. FFF1-2791): ahora es CALCULADA y persistida,
    -- por lo que no puede contradecir a Serie y Numero. No se escribe desde la aplicacion.
    [NumeroFactura]   AS (CONVERT(nvarchar(17), [Serie] + N'-' + CONVERT(nvarchar(12), [Numero]))) PERSISTED NOT NULL,
    [FechaEmision]    date NULL,
    [Moneda]          char(3) NOT NULL,
    [ImporteTotal]    decimal(18,2) NOT NULL,
    [SaldoPendiente]  decimal(18,2) NOT NULL,
    CONSTRAINT [PK_Facturas] PRIMARY KEY CLUSTERED ([FacturaId])
);
GO

CREATE TABLE [dbo].[MovimientosBancarios](
    [MovimientoId]     bigint IDENTITY(1,1) NOT NULL,
    [CuentaBancariaId] int NOT NULL,
    [ClienteId]        int NULL,
    [RubroId]          int NULL,
    [TipoCambioId]     int NULL,
    [FechaOperacion]   date NOT NULL,
    [NumeroOperacion]  nvarchar(100) NULL,
    [Descripcion]      nvarchar(500) NULL,
    [Importe]          decimal(18,2) NOT NULL,
    [Moneda]           char(3) NOT NULL,
    [Estado]           nvarchar(30) NOT NULL CONSTRAINT [DF_MovimientosBancarios_Estado] DEFAULT (N'Pendiente'),
    CONSTRAINT [PK_MovimientosBancarios] PRIMARY KEY CLUSTERED ([MovimientoId])
);
GO

CREATE TABLE [dbo].[MovimientoFactura](
    [MovimientoFacturaId] bigint IDENTITY(1,1) NOT NULL,
    [MovimientoId]        bigint NOT NULL,
    [FacturaId]           bigint NOT NULL,
    [ImporteAplicado]     decimal(18,2) NOT NULL,
    [FechaAplicacion]     datetime2(0) NULL,
    CONSTRAINT [PK_MovimientoFactura] PRIMARY KEY CLUSTERED ([MovimientoFacturaId])
);
GO

CREATE TABLE [dbo].[Conciliaciones](
    [ConciliacionId]    bigint IDENTITY(1,1) NOT NULL,
    [MovimientoId]      bigint NOT NULL,
    [Estado]            nvarchar(30) NOT NULL,
    [FechaConciliacion] datetime2(0) NULL,
    [Observacion]       nvarchar(500) NULL,
    [UsuarioId]         int NULL,
    CONSTRAINT [PK_Conciliaciones] PRIMARY KEY CLUSTERED ([ConciliacionId])
);
GO

-- [CAMBIO] Ya no duplica nombre, URL ni hash del archivo: ahora referencia al documento recibido
-- (DocumentosRecibidos / VersionesArchivo guardan esos datos una sola vez). Un movimiento puede
-- tener varios documentos y un documento puede asociarse a un movimiento despues de registrado.
CREATE TABLE [dbo].[DocumentosBancarios](
    [DocumentoId]         bigint IDENTITY(1,1) NOT NULL,
    [MovimientoId]        bigint NOT NULL,
    [DocumentoRecibidoId] bigint NOT NULL,
    [TipoDocumento]       nvarchar(40) NOT NULL,
    CONSTRAINT [PK_DocumentosBancarios] PRIMARY KEY CLUSTERED ([DocumentoId])
);
GO

CREATE TABLE [dbo].[RegistrosZohoBooks](
    [RegistroZohoId]   bigint IDENTITY(1,1) NOT NULL,
    [MovimientoId]     bigint NOT NULL,
    [ZohoPaymentId]    nvarchar(100) NULL,
    [EstadoEnvio]      nvarchar(30) NOT NULL,
    [FechaEnvio]       datetime2(0) NULL,
    [RespuestaApi]     nvarchar(max) NULL,
    [ClaveIdempotencia] nvarchar(150) NULL,
    CONSTRAINT [PK_RegistrosZohoBooks] PRIMARY KEY CLUSTERED ([RegistroZohoId])
);
GO

CREATE TABLE [dbo].[ExportacionesFlujo](
    [ExportacionId]   bigint IDENTITY(1,1) NOT NULL,
    [FechaDesde]      date NOT NULL,
    [FechaHasta]      date NOT NULL,
    [FechaGeneracion] datetime2(0) NOT NULL CONSTRAINT [DF_ExportacionesFlujo_Fecha] DEFAULT (SYSDATETIME()),
    [UsuarioId]       int NULL,
    [RutaArchivo]     nvarchar(1000) NULL,
    CONSTRAINT [PK_ExportacionesFlujo] PRIMARY KEY CLUSTERED ([ExportacionId])
);
GO

CREATE TABLE [dbo].[ExportacionDetalle](
    [ExportacionDetalleId] bigint IDENTITY(1,1) NOT NULL,
    [ExportacionId]        bigint NOT NULL,
    [MovimientoId]         bigint NOT NULL,
    [ImporteExportado]     decimal(18,2) NOT NULL,
    CONSTRAINT [PK_ExportacionDetalle] PRIMARY KEY CLUSTERED ([ExportacionDetalleId])
);
GO

/* =====================================================================================
   B. CONFIGURACION DE SHAREPOINT (3 tablas nuevas)
   Solo guardan identificadores y rutas de configuracion. Nunca tokens ni secretos.
   ===================================================================================== */

CREATE TABLE [dbo].[SharePointSitios](
    [SitioId]           int IDENTITY(1,1) NOT NULL,
    [Nombre]            nvarchar(200) NOT NULL,
    [UrlSitio]          nvarchar(500) NOT NULL,
    [GraphSiteId]       nvarchar(200) NULL,       -- id devuelto por Microsoft Graph (host,siteGuid,webGuid)
    [Activo]            bit NOT NULL CONSTRAINT [DF_SharePointSitios_Activo] DEFAULT (1),
    [FechaCreacion]     datetime2(0) NOT NULL CONSTRAINT [DF_SharePointSitios_Fecha] DEFAULT (SYSDATETIME()),
    [UsuarioCreacionId] int NULL,
    CONSTRAINT [PK_SharePointSitios] PRIMARY KEY CLUSTERED ([SitioId])
);
GO

CREATE TABLE [dbo].[SharePointBibliotecas](
    [BibliotecaId]  int IDENTITY(1,1) NOT NULL,
    [SitioId]       int NOT NULL,
    [Nombre]        nvarchar(200) NOT NULL,
    [GraphDriveId]  nvarchar(200) NOT NULL,
    [Activa]        bit NOT NULL CONSTRAINT [DF_SharePointBibliotecas_Activa] DEFAULT (1),
    [FechaCreacion] datetime2(0) NOT NULL CONSTRAINT [DF_SharePointBibliotecas_Fecha] DEFAULT (SYSDATETIME()),
    CONSTRAINT [PK_SharePointBibliotecas] PRIMARY KEY CLUSTERED ([BibliotecaId])
);
GO

CREATE TABLE [dbo].[SharePointCarpetas](
    [CarpetaId]         int IDENTITY(1,1) NOT NULL,
    [BibliotecaId]      int NOT NULL,
    [Nombre]            nvarchar(255) NOT NULL,
    [RutaRelativa]      nvarchar(800) NOT NULL,   -- limite elegido para poder indexarla (maximo de clave 1700 bytes)
    [GraphItemId]       nvarchar(200) NULL,
    [Descripcion]       nvarchar(500) NULL,
    [Activa]            bit NOT NULL CONSTRAINT [DF_SharePointCarpetas_Activa] DEFAULT (1),
    [FechaCreacion]     datetime2(0) NOT NULL CONSTRAINT [DF_SharePointCarpetas_Fecha] DEFAULT (SYSDATETIME()),
    [UsuarioCreacionId] int NULL,
    CONSTRAINT [PK_SharePointCarpetas] PRIMARY KEY CLUSTERED ([CarpetaId])
);
GO

/* =====================================================================================
   C. DOCUMENTOS, VERSIONES Y PROCESAMIENTO (3 tablas nuevas)
   El contenido del PDF NO se guarda en la base: solo metadatos, hash y resultados.
   ===================================================================================== */

-- Un registro por archivo de SharePoint (identidad estable = driveId + itemId).
-- No depende de que exista factura, cliente o movimiento: se puede registrar primero y asociar despues.
CREATE TABLE [dbo].[DocumentosRecibidos](
    [DocumentoRecibidoId]   bigint IDENTITY(1,1) NOT NULL,
    [CarpetaId]             int NULL,
    [GraphDriveId]          nvarchar(200) NOT NULL,
    [GraphItemId]           nvarchar(200) NOT NULL,
    [NombreArchivo]         nvarchar(255) NOT NULL,
    [RutaSharePoint]        nvarchar(1000) NULL,
    [Extension]             nvarchar(10) NULL,
    [TipoDocumento]         nvarchar(30) NOT NULL CONSTRAINT [DF_DocumentosRecibidos_Tipo] DEFAULT (N'Unknown'),
    [EstadoRegistro]        nvarchar(20) NOT NULL CONSTRAINT [DF_DocumentosRecibidos_Estado] DEFAULT (N'Registrado'),
    [DuplicadoDeDocumentoId] bigint NULL,         -- mismo contenido (hash) que otro documento ya registrado
    [Observacion]           nvarchar(500) NULL,
    [FechaRecepcion]        datetime2(0) NOT NULL CONSTRAINT [DF_DocumentosRecibidos_Fecha] DEFAULT (SYSDATETIME()),
    [UsuarioRegistroId]     int NULL,
    CONSTRAINT [PK_DocumentosRecibidos] PRIMARY KEY CLUSTERED ([DocumentoRecibidoId])
);
GO

-- Cada contenido distinto de un documento (hash SHA-256). Si el archivo cambia en SharePoint se agrega una version.
CREATE TABLE [dbo].[VersionesArchivo](
    [VersionArchivoId]          bigint IDENTITY(1,1) NOT NULL,
    [DocumentoRecibidoId]       bigint NOT NULL,
    [NumeroVersion]             int NOT NULL,
    [HashSha256]                char(64) NOT NULL,
    [TamanoBytes]               bigint NOT NULL,
    [GraphETag]                 nvarchar(200) NULL,
    [FechaModificacionOrigen]   datetime2(0) NULL,
    [EsActual]                  bit NOT NULL CONSTRAINT [DF_VersionesArchivo_EsActual] DEFAULT (1),
    [FechaDeteccion]            datetime2(0) NOT NULL CONSTRAINT [DF_VersionesArchivo_Fecha] DEFAULT (SYSDATETIME()),
    [UsuarioDeteccionId]        int NULL,
    CONSTRAINT [PK_VersionesArchivo] PRIMARY KEY CLUSTERED ([VersionArchivoId])
);
GO

-- Una ejecucion del motor (descarga temporal, texto, clasificacion, extraccion) sobre una version.
CREATE TABLE [dbo].[ProcesamientosDocumento](
    [ProcesamientoId]           bigint IDENTITY(1,1) NOT NULL,
    [VersionArchivoId]          bigint NOT NULL,
    [EstadoProcesamiento]       nvarchar(20) NOT NULL,   -- Processed, NeedsReview, RequiresOcr, Corrupt, TooLarge, DownloadFailed, Unsupported
    [TipoDetectado]             nvarchar(30) NOT NULL CONSTRAINT [DF_ProcesamientosDocumento_Tipo] DEFAULT (N'Unknown'),
    [EstadoTexto]               nvarchar(20) NULL,       -- Ok, RequiresOcr, Corrupt
    [NumeroPaginas]             int NULL,
    [PuntajeClasificacion]      int NULL,
    [EvidenciasClasificacion]   nvarchar(max) NULL,      -- arreglo JSON (validado con ISJSON)
    [MotivoClasificacion]       nvarchar(500) NULL,
    [RequiereRevision]          bit NOT NULL CONSTRAINT [DF_ProcesamientosDocumento_Revision] DEFAULT (0),
    [CamposIdentificados]       smallint NULL,
    [CamposTotales]             smallint NULL,
    [Advertencias]              nvarchar(max) NULL,      -- arreglo JSON (validado con ISJSON)
    [MensajeError]              nvarchar(500) NULL,      -- mensaje controlado, sin fragmentos del documento
    [VersionMotor]              nvarchar(50) NULL,       -- version de reglas/extractores usada
    [EsVigente]                 bit NOT NULL CONSTRAINT [DF_ProcesamientosDocumento_Vigente] DEFAULT (1),
    [FechaInicio]               datetime2(0) NOT NULL CONSTRAINT [DF_ProcesamientosDocumento_Inicio] DEFAULT (SYSDATETIME()),
    [FechaFin]                  datetime2(0) NULL,
    [UsuarioId]                 int NULL,
    CONSTRAINT [PK_ProcesamientosDocumento] PRIMARY KEY CLUSTERED ([ProcesamientoId])
);
GO

/* =====================================================================================
   D. DATOS EXTRAIDOS (5 tablas nuevas)
   Reflejan lo que dice el documento. NO son la contabilidad: Facturas, MovimientosBancarios y
   MovimientoFactura siguen siendo el registro contable. Los vinculos a ellas son NULLABLES
   y se completan cuando el registro contable existe.
   Las correcciones manuales no sobrescriben estos valores: se guardan en CorreccionesManuales.
   ===================================================================================== */

CREATE TABLE [dbo].[FacturasExtraidas](
    [FacturaExtraidaId]        bigint IDENTITY(1,1) NOT NULL,
    [ProcesamientoId]          bigint NOT NULL,
    [RucEmisor]                varchar(11) NULL,
    [NombreEmisor]             nvarchar(200) NULL,
    [RucReceptor]              varchar(11) NULL,
    [NombreReceptor]           nvarchar(200) NULL,
    [TipoComprobante]          nvarchar(50) NULL,        -- texto tal como lo muestra el PDF
    -- [CAMBIO] Identidad desglosada, nula si el PDF no permite determinarla. Misma definicion que en Facturas.
    [TipoComprobanteCodigo]    char(2) NULL,
    [Serie]                    varchar(4) NULL,
    [Numero]                   int NULL,
    [SerieNumeroOriginal]      nvarchar(40) NULL,        -- como figura en el PDF, p. ej. FFF1-00002791
    [SerieNumeroNormalizado]   nvarchar(30) NULL,        -- normalizado, p. ej. FFF1-2791
    [FechaEmision]             date NULL,
    [FechaVencimiento]         date NULL,
    [Moneda]                   char(3) NULL,
    [Subtotal]                 decimal(18,2) NULL,
    [Igv]                      decimal(18,2) NULL,
    [Total]                    decimal(18,2) NULL,
    [DetraccionPorcentaje]     decimal(5,2) NULL,
    [DetraccionMonto]          decimal(18,2) NULL,
    [FormaPago]                nvarchar(100) NULL,
    [OrdenesCompra]            nvarchar(500) NULL,
    [Observaciones]            nvarchar(1000) NULL,
    [ClienteId]                int NULL,                 -- receptor resuelto por RUC; NULL si aun no existe
    [FacturaId]                bigint NULL,              -- registro contable; NULL hasta que exista
    CONSTRAINT [PK_FacturasExtraidas] PRIMARY KEY CLUSTERED ([FacturaExtraidaId])
);
GO

CREATE TABLE [dbo].[FacturasExtraidasDetalle](
    [DetalleId]          bigint IDENTITY(1,1) NOT NULL,
    [FacturaExtraidaId]  bigint NOT NULL,
    [Linea]              smallint NOT NULL,
    [Descripcion]        nvarchar(1000) NOT NULL,
    [Cantidad]           decimal(18,4) NULL,
    [Unidad]             nvarchar(10) NULL,
    [PrecioUnitario]     decimal(18,6) NULL,
    [Importe]            decimal(18,2) NULL,
    CONSTRAINT [PK_FacturasExtraidasDetalle] PRIMARY KEY CLUSTERED ([DetalleId])
);
GO

CREATE TABLE [dbo].[ConstanciasDetraccionExtraidas](
    [ConstanciaExtraidaId]   bigint IDENTITY(1,1) NOT NULL,
    [ProcesamientoId]        bigint NOT NULL,
    [NumeroConstancia]       varchar(20) NULL,
    [RucProveedor]           varchar(11) NULL,
    [RucAdquiriente]         varchar(11) NULL,
    [TipoOperacion]          nvarchar(200) NULL,
    [CodigoBienServicio]     char(3) NULL,
    [ComprobanteOriginal]    nvarchar(40) NULL,
    [ComprobanteNormalizado] nvarchar(30) NULL,
    [PeriodoTributario]      char(6) NULL,               -- AAAAMM
    [MontoDeposito]          decimal(18,2) NULL,
    [Moneda]                 char(3) NULL,               -- NULL si el documento no la muestra
    [FechaPago]              date NULL,
    [FechaHoraPago]          datetime2(0) NULL,
    [NumeroOperacion]        varchar(30) NULL,
    [CuentaDeposito]         nvarchar(50) NULL,
    [FacturaId]              bigint NULL,                -- NULL hasta que la factura exista en Facturas
    CONSTRAINT [PK_ConstanciasDetraccionExtraidas] PRIMARY KEY CLUSTERED ([ConstanciaExtraidaId])
);
GO

CREATE TABLE [dbo].[ComprobantesBancariosExtraidos](
    [ComprobanteBancarioId]  bigint IDENTITY(1,1) NOT NULL,
    [ProcesamientoId]        bigint NOT NULL,
    [Banco]                  nvarchar(50) NULL,
    [Ordenante]              nvarchar(200) NULL,
    [Beneficiario]           nvarchar(200) NULL,
    [FechaOperacion]         date NULL,
    [Moneda]                 char(3) NULL,
    [MontoTotal]             decimal(18,2) NULL,
    [NumeroOperacion]        nvarchar(100) NULL,         -- NULL cuando el documento no trae uno explicito
    [CuentaBancariaId]       int NULL,                   -- cuenta propia identificada, si se conoce
    [MovimientoId]           bigint NULL,                -- movimiento bancario asociado, si ya existe
    CONSTRAINT [PK_ComprobantesBancariosExtraidos] PRIMARY KEY CLUSTERED ([ComprobanteBancarioId])
);
GO

-- Cada fila "factura + monto" detectada en un comprobante bancario.
-- La factura referenciada puede no existir todavia: FacturaId queda NULL y se resuelve por ReferenciaNormalizada.
CREATE TABLE [dbo].[AplicacionesBancariasExtraidas](
    [AplicacionId]           bigint IDENTITY(1,1) NOT NULL,
    [ComprobanteBancarioId]  bigint NOT NULL,
    [Linea]                  smallint NOT NULL,
    [ReferenciaOriginal]     nvarchar(40) NOT NULL,
    [ReferenciaNormalizada]  nvarchar(30) NOT NULL,
    [Monto]                  decimal(18,2) NULL,
    [Moneda]                 char(3) NULL,
    [FacturaExtraidaId]      bigint NULL,
    [FacturaId]              bigint NULL,
    CONSTRAINT [PK_AplicacionesBancariasExtraidas] PRIMARY KEY CLUSTERED ([AplicacionId])
);
GO

/* =====================================================================================
   E. VINCULACION DOCUMENTAL Y CORRECCIONES (2 tablas nuevas)
   ===================================================================================== */

-- Vinculacion DOCUMENTAL (los documentos citan el mismo comprobante). NO es conciliacion contable:
-- esta tabla no tiene estado "conciliado". La conciliacion vive en Conciliaciones / MovimientoFactura.
CREATE TABLE [dbo].[RelacionesDocumentos](
    [RelacionId]              bigint IDENTITY(1,1) NOT NULL,
    [TipoRelacion]            nvarchar(20) NOT NULL,      -- Detraccion | PagoBancario
    [ProcesamientoOrigenId]   bigint NOT NULL,            -- procesamiento de la constancia o del comprobante bancario
    [AplicacionId]            bigint NULL,                -- solo para PagoBancario: fila origen
    [FacturaExtraidaId]       bigint NULL,                -- factura destino; NULL si no esta entre los documentos
    [ReferenciaNormalizada]   nvarchar(30) NOT NULL,      -- serie-numero citado
    [EstadoVinculo]           nvarchar(20) NOT NULL,      -- Matched | PartialMatch | Ambiguous | Unmatched
    [Motivo]                  nvarchar(1000) NULL,
    [NotaImporte]             nvarchar(500) NULL,
    [Importe]                 decimal(18,2) NULL,
    [Moneda]                  char(3) NULL,               -- se conserva la moneda original; nunca se convierte
    [EsVigente]               bit NOT NULL CONSTRAINT [DF_RelacionesDocumentos_Vigente] DEFAULT (1),
    [FechaCalculo]            datetime2(0) NOT NULL CONSTRAINT [DF_RelacionesDocumentos_Fecha] DEFAULT (SYSDATETIME()),
    CONSTRAINT [PK_RelacionesDocumentos] PRIMARY KEY CLUSTERED ([RelacionId])
);
GO

-- Registro de cambios hechos por una persona sobre un valor extraido. El valor extraido original no se modifica.
CREATE TABLE [dbo].[CorreccionesManuales](
    [CorreccionId]     bigint IDENTITY(1,1) NOT NULL,
    [ProcesamientoId]  bigint NOT NULL,
    [Tabla]            nvarchar(60) NOT NULL,             -- tabla extraida corregida
    [RegistroId]       bigint NOT NULL,                   -- id del registro en esa tabla
    [Campo]            nvarchar(60) NOT NULL,
    [ValorOriginal]    nvarchar(500) NULL,
    [ValorCorregido]   nvarchar(500) NULL,
    [Motivo]           nvarchar(500) NOT NULL,
    [UsuarioId]        int NOT NULL,
    [FechaCorreccion]  datetime2(0) NOT NULL CONSTRAINT [DF_CorreccionesManuales_Fecha] DEFAULT (SYSDATETIME()),
    [Vigente]          bit NOT NULL CONSTRAINT [DF_CorreccionesManuales_Vigente] DEFAULT (1),
    [FechaReversion]   datetime2(0) NULL,
    CONSTRAINT [PK_CorreccionesManuales] PRIMARY KEY CLUSTERED ([CorreccionId])
);
GO

SET NOEXEC OFF;
GO
