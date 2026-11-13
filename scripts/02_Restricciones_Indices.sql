/* =====================================================================================
   02_Restricciones_Indices.sql
   Spagoszohobook / XenticCobranzas - Claves unicas, claves foraneas, CHECK e indices

   - Ejecutar DESPUES de 01_Esquema_Propuesto.sql, en la MISMA base nueva.
   - No modifica ni elimina nada: solo agrega restricciones e indices.
   - Compatible con SQL Server 2016 SP1 o superior (incluida Express). Los indices filtrados
     y las restricciones CHECK con LIKE/ISJSON funcionan en todas las ediciones.
   - Todas las claves foraneas usan NO ACTION (sin borrado en cascada) para evitar perdida
     accidental de informacion contable o de auditoria.
   - Las claves primarias y los DEFAULT estan en el script 01.
   ===================================================================================== */

SET NOCOUNT ON;
GO

IF DB_ID() IN (1, 2, 3, 4)
BEGIN
    RAISERROR(N'Seleccione la base nueva donde ejecuto 01_Esquema_Propuesto.sql.', 16, 1);
    SET NOEXEC ON;
END
GO

-- Dependencia: el script 01 debe haberse ejecutado completo (se verifica su primera y ultima tabla).
IF OBJECT_ID(N'dbo.Usuarios', N'U') IS NULL OR OBJECT_ID(N'dbo.CorreccionesManuales', N'U') IS NULL
BEGIN
    RAISERROR(N'Falta el esquema. Ejecute primero 01_Esquema_Propuesto.sql en esta base.', 16, 1);
    SET NOEXEC ON;
END
GO

-- Este script no es re-ejecutable: si ya se aplico, se detiene.
IF OBJECT_ID(N'dbo.FK_Auditoria_Usuarios', N'F') IS NOT NULL
BEGIN
    RAISERROR(N'Las restricciones ya fueron aplicadas en esta base. No se ejecuta de nuevo.', 16, 1);
    SET NOEXEC ON;
END
GO

-- Opciones de sesion exigidas por los indices filtrados y por los que incluyen columnas calculadas.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
GO

/* =====================================================================================
   1. CLAVES UNICAS (UNIQUE) E INDICES UNICOS
   ===================================================================================== */

-- Tablas originales
ALTER TABLE [dbo].[Usuarios]            ADD CONSTRAINT [UQ_Usuarios_Correo] UNIQUE ([Correo]);
ALTER TABLE [dbo].[Bancos]              ADD CONSTRAINT [UQ_Bancos_CodigoBanco] UNIQUE ([CodigoBanco]);
ALTER TABLE [dbo].[CuentasBancarias]    ADD CONSTRAINT [UQ_CuentasBancarias_Banco_Numero_Moneda] UNIQUE ([BancoId], [NumeroCuenta], [Moneda]);
ALTER TABLE [dbo].[MovimientoFactura]   ADD CONSTRAINT [UQ_MovimientoFactura_Movimiento_Factura] UNIQUE ([MovimientoId], [FacturaId]);
ALTER TABLE [dbo].[ExportacionDetalle]  ADD CONSTRAINT [UQ_ExportacionDetalle_Exportacion_Movimiento] UNIQUE ([ExportacionId], [MovimientoId]);
GO
CREATE UNIQUE NONCLUSTERED INDEX [UX_Clientes_RUC]               ON [dbo].[Clientes]([RUC])               WHERE [RUC] IS NOT NULL;
CREATE UNIQUE NONCLUSTERED INDEX [UX_Clientes_ZohoContactId]     ON [dbo].[Clientes]([ZohoContactId])     WHERE [ZohoContactId] IS NOT NULL;
CREATE UNIQUE NONCLUSTERED INDEX [UX_Facturas_ZohoInvoiceId]     ON [dbo].[Facturas]([ZohoInvoiceId])     WHERE [ZohoInvoiceId] IS NOT NULL;
CREATE UNIQUE NONCLUSTERED INDEX [UX_RegistrosZohoBooks_ZohoPaymentId] ON [dbo].[RegistrosZohoBooks]([ZohoPaymentId]) WHERE [ZohoPaymentId] IS NOT NULL;
-- [CAMBIO] Usuario de Entra ID: un objeto de Entra corresponde a un solo usuario.
CREATE UNIQUE NONCLUSTERED INDEX [UX_Usuarios_EntraObjectId]     ON [dbo].[Usuarios]([EntraObjectId])     WHERE [EntraObjectId] IS NOT NULL;
GO
-- [CAMBIO] Identidad del comprobante contable = RUC emisor + tipo + serie + numero. Todas las columnas son NOT NULL.
-- Ya NO se exige unicidad solo por numero: dos emisores pueden usar la misma serie y numero.
ALTER TABLE [dbo].[Facturas] ADD CONSTRAINT [UQ_Facturas_Identidad] UNIQUE ([RucEmisor], [TipoComprobanteCodigo], [Serie], [Numero]);
-- Clave alterna redundante (FacturaId ya es unico) que permite la clave foranea compuesta desde FacturasExtraidas:
-- asi una factura extraida solo puede vincularse a la factura contable con la MISMA identidad.
ALTER TABLE [dbo].[Facturas] ADD CONSTRAINT [UQ_Facturas_Id_Identidad] UNIQUE ([FacturaId], [RucEmisor], [TipoComprobanteCodigo], [Serie], [Numero]);
GO

-- Tablas nuevas
ALTER TABLE [dbo].[SharePointSitios]      ADD CONSTRAINT [UQ_SharePointSitios_UrlSitio] UNIQUE ([UrlSitio]);
ALTER TABLE [dbo].[SharePointBibliotecas] ADD CONSTRAINT [UQ_SharePointBibliotecas_Sitio_Drive] UNIQUE ([SitioId], [GraphDriveId]);
ALTER TABLE [dbo].[SharePointCarpetas]    ADD CONSTRAINT [UQ_SharePointCarpetas_Biblioteca_Ruta] UNIQUE ([BibliotecaId], [RutaRelativa]);
ALTER TABLE [dbo].[DocumentosRecibidos]   ADD CONSTRAINT [UQ_DocumentosRecibidos_Drive_Item] UNIQUE ([GraphDriveId], [GraphItemId]);
ALTER TABLE [dbo].[VersionesArchivo]      ADD CONSTRAINT [UQ_VersionesArchivo_Documento_Version] UNIQUE ([DocumentoRecibidoId], [NumeroVersion]);
-- Una sola version vigente por documento.
CREATE UNIQUE NONCLUSTERED INDEX [UX_VersionesArchivo_Actual] ON [dbo].[VersionesArchivo]([DocumentoRecibidoId]) WHERE [EsActual] = 1;
-- Un solo procesamiento vigente por version.
CREATE UNIQUE NONCLUSTERED INDEX [UX_ProcesamientosDocumento_Vigente] ON [dbo].[ProcesamientosDocumento]([VersionArchivoId]) WHERE [EsVigente] = 1;
-- Un registro extraido por procesamiento (relacion 1:1).
ALTER TABLE [dbo].[FacturasExtraidas]               ADD CONSTRAINT [UQ_FacturasExtraidas_Procesamiento] UNIQUE ([ProcesamientoId]);
ALTER TABLE [dbo].[ConstanciasDetraccionExtraidas]  ADD CONSTRAINT [UQ_ConstanciasDetraccionExtraidas_Procesamiento] UNIQUE ([ProcesamientoId]);
ALTER TABLE [dbo].[ComprobantesBancariosExtraidos]  ADD CONSTRAINT [UQ_ComprobantesBancariosExtraidos_Procesamiento] UNIQUE ([ProcesamientoId]);
ALTER TABLE [dbo].[FacturasExtraidasDetalle]        ADD CONSTRAINT [UQ_FacturasExtraidasDetalle_Linea] UNIQUE ([FacturaExtraidaId], [Linea]);
ALTER TABLE [dbo].[AplicacionesBancariasExtraidas]  ADD CONSTRAINT [UQ_AplicacionesBancariasExtraidas_Linea] UNIQUE ([ComprobanteBancarioId], [Linea]);
-- Una relacion vigente por origen/tipo/referencia (AplicacionId distingue pagos repetidos a la misma factura).
CREATE UNIQUE NONCLUSTERED INDEX [UX_RelacionesDocumentos_Vigente]
    ON [dbo].[RelacionesDocumentos]([ProcesamientoOrigenId], [TipoRelacion], [ReferenciaNormalizada], [AplicacionId])
    WHERE [EsVigente] = 1;
-- Una sola correccion vigente por campo.
CREATE UNIQUE NONCLUSTERED INDEX [UX_CorreccionesManuales_Vigente]
    ON [dbo].[CorreccionesManuales]([Tabla], [RegistroId], [Campo])
    WHERE [Vigente] = 1;
GO

/* =====================================================================================
   2. CLAVES FORANEAS
   ===================================================================================== */

-- Tablas originales (mismos nombres que el script original)
ALTER TABLE [dbo].[Auditoria]          ADD CONSTRAINT [FK_Auditoria_Usuarios]                FOREIGN KEY ([UsuarioId])        REFERENCES [dbo].[Usuarios]([UsuarioId]);
ALTER TABLE [dbo].[Conciliaciones]     ADD CONSTRAINT [FK_Conciliaciones_Movimientos]        FOREIGN KEY ([MovimientoId])     REFERENCES [dbo].[MovimientosBancarios]([MovimientoId]);
ALTER TABLE [dbo].[Conciliaciones]     ADD CONSTRAINT [FK_Conciliaciones_Usuarios]           FOREIGN KEY ([UsuarioId])        REFERENCES [dbo].[Usuarios]([UsuarioId]);
ALTER TABLE [dbo].[CuentasBancarias]   ADD CONSTRAINT [FK_CuentasBancarias_Bancos]           FOREIGN KEY ([BancoId])          REFERENCES [dbo].[Bancos]([BancoId]);
ALTER TABLE [dbo].[ExportacionDetalle] ADD CONSTRAINT [FK_ExportacionDetalle_Exportaciones]  FOREIGN KEY ([ExportacionId])    REFERENCES [dbo].[ExportacionesFlujo]([ExportacionId]);
ALTER TABLE [dbo].[ExportacionDetalle] ADD CONSTRAINT [FK_ExportacionDetalle_Movimientos]    FOREIGN KEY ([MovimientoId])     REFERENCES [dbo].[MovimientosBancarios]([MovimientoId]);
ALTER TABLE [dbo].[ExportacionesFlujo] ADD CONSTRAINT [FK_ExportacionesFlujo_Usuarios]       FOREIGN KEY ([UsuarioId])        REFERENCES [dbo].[Usuarios]([UsuarioId]);
ALTER TABLE [dbo].[Facturas]           ADD CONSTRAINT [FK_Facturas_Clientes]                 FOREIGN KEY ([ClienteId])        REFERENCES [dbo].[Clientes]([ClienteId]);
ALTER TABLE [dbo].[MovimientoFactura]  ADD CONSTRAINT [FK_MovimientoFactura_Facturas]        FOREIGN KEY ([FacturaId])        REFERENCES [dbo].[Facturas]([FacturaId]);
ALTER TABLE [dbo].[MovimientoFactura]  ADD CONSTRAINT [FK_MovimientoFactura_Movimientos]     FOREIGN KEY ([MovimientoId])     REFERENCES [dbo].[MovimientosBancarios]([MovimientoId]);
ALTER TABLE [dbo].[MovimientosBancarios] ADD CONSTRAINT [FK_MovimientosBancarios_Clientes]   FOREIGN KEY ([ClienteId])        REFERENCES [dbo].[Clientes]([ClienteId]);
ALTER TABLE [dbo].[MovimientosBancarios] ADD CONSTRAINT [FK_MovimientosBancarios_CuentasBancarias] FOREIGN KEY ([CuentaBancariaId]) REFERENCES [dbo].[CuentasBancarias]([CuentaBancariaId]);
ALTER TABLE [dbo].[MovimientosBancarios] ADD CONSTRAINT [FK_MovimientosBancarios_Rubros]     FOREIGN KEY ([RubroId])          REFERENCES [dbo].[RubrosFlujoEfectivo]([RubroId]);
ALTER TABLE [dbo].[MovimientosBancarios] ADD CONSTRAINT [FK_MovimientosBancarios_TiposCambio] FOREIGN KEY ([TipoCambioId])    REFERENCES [dbo].[TiposCambio]([TipoCambioId]);
ALTER TABLE [dbo].[RegistrosZohoBooks] ADD CONSTRAINT [FK_RegistrosZohoBooks_Movimientos]    FOREIGN KEY ([MovimientoId])     REFERENCES [dbo].[MovimientosBancarios]([MovimientoId]);
-- [CAMBIO] DocumentosBancarios: se conserva FK a Movimientos y se agrega FK al documento recibido.
ALTER TABLE [dbo].[DocumentosBancarios] ADD CONSTRAINT [FK_DocumentosBancarios_Movimientos]  FOREIGN KEY ([MovimientoId])        REFERENCES [dbo].[MovimientosBancarios]([MovimientoId]);
ALTER TABLE [dbo].[DocumentosBancarios] ADD CONSTRAINT [FK_DocumentosBancarios_DocumentosRecibidos] FOREIGN KEY ([DocumentoRecibidoId]) REFERENCES [dbo].[DocumentosRecibidos]([DocumentoRecibidoId]);
GO

-- SharePoint
ALTER TABLE [dbo].[SharePointSitios]      ADD CONSTRAINT [FK_SharePointSitios_Usuarios]      FOREIGN KEY ([UsuarioCreacionId]) REFERENCES [dbo].[Usuarios]([UsuarioId]);
ALTER TABLE [dbo].[SharePointBibliotecas] ADD CONSTRAINT [FK_SharePointBibliotecas_Sitios]   FOREIGN KEY ([SitioId])           REFERENCES [dbo].[SharePointSitios]([SitioId]);
ALTER TABLE [dbo].[SharePointCarpetas]    ADD CONSTRAINT [FK_SharePointCarpetas_Bibliotecas] FOREIGN KEY ([BibliotecaId])      REFERENCES [dbo].[SharePointBibliotecas]([BibliotecaId]);
ALTER TABLE [dbo].[SharePointCarpetas]    ADD CONSTRAINT [FK_SharePointCarpetas_Usuarios]    FOREIGN KEY ([UsuarioCreacionId]) REFERENCES [dbo].[Usuarios]([UsuarioId]);

-- Documentos y procesamiento
ALTER TABLE [dbo].[DocumentosRecibidos] ADD CONSTRAINT [FK_DocumentosRecibidos_Carpetas]   FOREIGN KEY ([CarpetaId])              REFERENCES [dbo].[SharePointCarpetas]([CarpetaId]);
ALTER TABLE [dbo].[DocumentosRecibidos] ADD CONSTRAINT [FK_DocumentosRecibidos_Duplicado]  FOREIGN KEY ([DuplicadoDeDocumentoId]) REFERENCES [dbo].[DocumentosRecibidos]([DocumentoRecibidoId]);
ALTER TABLE [dbo].[DocumentosRecibidos] ADD CONSTRAINT [FK_DocumentosRecibidos_Usuarios]   FOREIGN KEY ([UsuarioRegistroId])      REFERENCES [dbo].[Usuarios]([UsuarioId]);
ALTER TABLE [dbo].[VersionesArchivo]    ADD CONSTRAINT [FK_VersionesArchivo_Documentos]    FOREIGN KEY ([DocumentoRecibidoId])    REFERENCES [dbo].[DocumentosRecibidos]([DocumentoRecibidoId]);
ALTER TABLE [dbo].[VersionesArchivo]    ADD CONSTRAINT [FK_VersionesArchivo_Usuarios]      FOREIGN KEY ([UsuarioDeteccionId])     REFERENCES [dbo].[Usuarios]([UsuarioId]);
ALTER TABLE [dbo].[ProcesamientosDocumento] ADD CONSTRAINT [FK_ProcesamientosDocumento_Versiones] FOREIGN KEY ([VersionArchivoId]) REFERENCES [dbo].[VersionesArchivo]([VersionArchivoId]);
ALTER TABLE [dbo].[ProcesamientosDocumento] ADD CONSTRAINT [FK_ProcesamientosDocumento_Usuarios]  FOREIGN KEY ([UsuarioId])        REFERENCES [dbo].[Usuarios]([UsuarioId]);

-- Datos extraidos (los vinculos contables son opcionales)
ALTER TABLE [dbo].[FacturasExtraidas] ADD CONSTRAINT [FK_FacturasExtraidas_Procesamientos] FOREIGN KEY ([ProcesamientoId]) REFERENCES [dbo].[ProcesamientosDocumento]([ProcesamientoId]);
ALTER TABLE [dbo].[FacturasExtraidas] ADD CONSTRAINT [FK_FacturasExtraidas_Clientes]       FOREIGN KEY ([ClienteId])       REFERENCES [dbo].[Clientes]([ClienteId]);
-- [CAMBIO] Clave foranea COMPUESTA: el vinculo contable debe coincidir en emisor, tipo, serie y numero.
-- (Con columnas nulas SQL Server no evalua la clave; CK_FacturasExtraidas_VinculoConIdentidad lo impide cuando hay FacturaId.)
ALTER TABLE [dbo].[FacturasExtraidas] ADD CONSTRAINT [FK_FacturasExtraidas_Facturas]
    FOREIGN KEY ([FacturaId], [RucEmisor], [TipoComprobanteCodigo], [Serie], [Numero])
    REFERENCES [dbo].[Facturas]([FacturaId], [RucEmisor], [TipoComprobanteCodigo], [Serie], [Numero]);
ALTER TABLE [dbo].[FacturasExtraidasDetalle] ADD CONSTRAINT [FK_FacturasExtraidasDetalle_Facturas] FOREIGN KEY ([FacturaExtraidaId]) REFERENCES [dbo].[FacturasExtraidas]([FacturaExtraidaId]);
ALTER TABLE [dbo].[ConstanciasDetraccionExtraidas] ADD CONSTRAINT [FK_ConstanciasDetraccionExtraidas_Procesamientos] FOREIGN KEY ([ProcesamientoId]) REFERENCES [dbo].[ProcesamientosDocumento]([ProcesamientoId]);
ALTER TABLE [dbo].[ConstanciasDetraccionExtraidas] ADD CONSTRAINT [FK_ConstanciasDetraccionExtraidas_Facturas]       FOREIGN KEY ([FacturaId])       REFERENCES [dbo].[Facturas]([FacturaId]);
ALTER TABLE [dbo].[ComprobantesBancariosExtraidos] ADD CONSTRAINT [FK_ComprobantesBancariosExtraidos_Procesamientos] FOREIGN KEY ([ProcesamientoId])  REFERENCES [dbo].[ProcesamientosDocumento]([ProcesamientoId]);
ALTER TABLE [dbo].[ComprobantesBancariosExtraidos] ADD CONSTRAINT [FK_ComprobantesBancariosExtraidos_Cuentas]        FOREIGN KEY ([CuentaBancariaId]) REFERENCES [dbo].[CuentasBancarias]([CuentaBancariaId]);
ALTER TABLE [dbo].[ComprobantesBancariosExtraidos] ADD CONSTRAINT [FK_ComprobantesBancariosExtraidos_Movimientos]    FOREIGN KEY ([MovimientoId])     REFERENCES [dbo].[MovimientosBancarios]([MovimientoId]);
ALTER TABLE [dbo].[AplicacionesBancariasExtraidas] ADD CONSTRAINT [FK_AplicacionesBancariasExtraidas_Comprobantes] FOREIGN KEY ([ComprobanteBancarioId]) REFERENCES [dbo].[ComprobantesBancariosExtraidos]([ComprobanteBancarioId]);
ALTER TABLE [dbo].[AplicacionesBancariasExtraidas] ADD CONSTRAINT [FK_AplicacionesBancariasExtraidas_FacturasExtraidas] FOREIGN KEY ([FacturaExtraidaId]) REFERENCES [dbo].[FacturasExtraidas]([FacturaExtraidaId]);
ALTER TABLE [dbo].[AplicacionesBancariasExtraidas] ADD CONSTRAINT [FK_AplicacionesBancariasExtraidas_Facturas]         FOREIGN KEY ([FacturaId])        REFERENCES [dbo].[Facturas]([FacturaId]);

-- Vinculacion y correcciones
ALTER TABLE [dbo].[RelacionesDocumentos] ADD CONSTRAINT [FK_RelacionesDocumentos_Origen]       FOREIGN KEY ([ProcesamientoOrigenId]) REFERENCES [dbo].[ProcesamientosDocumento]([ProcesamientoId]);
ALTER TABLE [dbo].[RelacionesDocumentos] ADD CONSTRAINT [FK_RelacionesDocumentos_Aplicaciones] FOREIGN KEY ([AplicacionId])          REFERENCES [dbo].[AplicacionesBancariasExtraidas]([AplicacionId]);
ALTER TABLE [dbo].[RelacionesDocumentos] ADD CONSTRAINT [FK_RelacionesDocumentos_Facturas]     FOREIGN KEY ([FacturaExtraidaId])     REFERENCES [dbo].[FacturasExtraidas]([FacturaExtraidaId]);
ALTER TABLE [dbo].[CorreccionesManuales] ADD CONSTRAINT [FK_CorreccionesManuales_Procesamientos] FOREIGN KEY ([ProcesamientoId]) REFERENCES [dbo].[ProcesamientosDocumento]([ProcesamientoId]);
ALTER TABLE [dbo].[CorreccionesManuales] ADD CONSTRAINT [FK_CorreccionesManuales_Usuarios]       FOREIGN KEY ([UsuarioId])       REFERENCES [dbo].[Usuarios]([UsuarioId]);
GO

/* =====================================================================================
   3. RESTRICCIONES CHECK
   ===================================================================================== */

-- Originales
ALTER TABLE [dbo].[Clientes]            ADD CONSTRAINT [CK_Clientes_RUC] CHECK ([RUC] IS NULL OR (LEN([RUC]) = 11 AND [RUC] NOT LIKE '%[^0-9]%'));
ALTER TABLE [dbo].[ExportacionesFlujo]  ADD CONSTRAINT [CK_ExportacionesFlujo_Fechas] CHECK ([FechaHasta] >= [FechaDesde]);
ALTER TABLE [dbo].[Facturas]            ADD CONSTRAINT [CK_Facturas_Identidad]
    CHECK (LEN([RucEmisor]) = 11 AND [RucEmisor] NOT LIKE '%[^0-9]%'
       AND [TipoComprobanteCodigo] IN ('01', '03', '07', '08')
       AND LEN([Serie]) BETWEEN 1 AND 4 AND [Serie] NOT LIKE '%[^A-Za-z0-9]%'
       AND [Numero] BETWEEN 1 AND 99999999);
ALTER TABLE [dbo].[Facturas]            ADD CONSTRAINT [CK_Facturas_Importes] CHECK ([ImporteTotal] >= 0 AND [SaldoPendiente] >= 0 AND [SaldoPendiente] <= [ImporteTotal]);
ALTER TABLE [dbo].[MovimientoFactura]   ADD CONSTRAINT [CK_MovimientoFactura_Importe] CHECK ([ImporteAplicado] > 0);
ALTER TABLE [dbo].[TiposCambio]         ADD CONSTRAINT [CK_TiposCambio_Valor] CHECK ([TipoCambio] > 0);
GO

-- Nuevas: dominios de estado (los mismos nombres que usan los enumerados de la aplicacion)
ALTER TABLE [dbo].[DocumentosRecibidos] ADD CONSTRAINT [CK_DocumentosRecibidos_Tipo]
    CHECK ([TipoDocumento] IN (N'Unknown', N'Invoice', N'DetractionReceipt', N'BankPaymentReceipt'));
ALTER TABLE [dbo].[DocumentosRecibidos] ADD CONSTRAINT [CK_DocumentosRecibidos_Estado]
    CHECK ([EstadoRegistro] IN (N'Registrado', N'Descartado', N'Archivado'));
ALTER TABLE [dbo].[DocumentosRecibidos] ADD CONSTRAINT [CK_DocumentosRecibidos_NoAutoDuplicado]
    CHECK ([DuplicadoDeDocumentoId] IS NULL OR [DuplicadoDeDocumentoId] <> [DocumentoRecibidoId]);
ALTER TABLE [dbo].[VersionesArchivo] ADD CONSTRAINT [CK_VersionesArchivo_Hash]
    CHECK (LEN([HashSha256]) = 64 AND [HashSha256] NOT LIKE '%[^0-9A-Fa-f]%');
ALTER TABLE [dbo].[VersionesArchivo] ADD CONSTRAINT [CK_VersionesArchivo_Valores]
    CHECK ([NumeroVersion] >= 1 AND [TamanoBytes] >= 0);
ALTER TABLE [dbo].[ProcesamientosDocumento] ADD CONSTRAINT [CK_ProcesamientosDocumento_Estado]
    CHECK ([EstadoProcesamiento] IN (N'Processed', N'NeedsReview', N'RequiresOcr', N'Corrupt', N'TooLarge', N'DownloadFailed', N'Unsupported'));
ALTER TABLE [dbo].[ProcesamientosDocumento] ADD CONSTRAINT [CK_ProcesamientosDocumento_Tipo]
    CHECK ([TipoDetectado] IN (N'Unknown', N'Invoice', N'DetractionReceipt', N'BankPaymentReceipt'));
ALTER TABLE [dbo].[ProcesamientosDocumento] ADD CONSTRAINT [CK_ProcesamientosDocumento_EstadoTexto]
    CHECK ([EstadoTexto] IS NULL OR [EstadoTexto] IN (N'Ok', N'RequiresOcr', N'Corrupt'));
ALTER TABLE [dbo].[ProcesamientosDocumento] ADD CONSTRAINT [CK_ProcesamientosDocumento_Json]
    CHECK (([EvidenciasClasificacion] IS NULL OR ISJSON([EvidenciasClasificacion]) = 1)
       AND ([Advertencias] IS NULL OR ISJSON([Advertencias]) = 1));
ALTER TABLE [dbo].[ProcesamientosDocumento] ADD CONSTRAINT [CK_ProcesamientosDocumento_Campos]
    CHECK ([CamposIdentificados] IS NULL OR [CamposTotales] IS NULL OR ([CamposIdentificados] >= 0 AND [CamposIdentificados] <= [CamposTotales]));
ALTER TABLE [dbo].[ProcesamientosDocumento] ADD CONSTRAINT [CK_ProcesamientosDocumento_Fechas]
    CHECK ([FechaFin] IS NULL OR [FechaFin] >= [FechaInicio]);
GO

-- Nuevas: formato de RUC, moneda e importes
ALTER TABLE [dbo].[FacturasExtraidas] ADD CONSTRAINT [CK_FacturasExtraidas_Formato]
    CHECK (([RucEmisor] IS NULL OR (LEN([RucEmisor]) = 11 AND [RucEmisor] NOT LIKE '%[^0-9]%'))
       AND ([RucReceptor] IS NULL OR (LEN([RucReceptor]) = 11 AND [RucReceptor] NOT LIKE '%[^0-9]%'))
       AND ([Moneda] IS NULL OR [Moneda] LIKE '[A-Za-z][A-Za-z][A-Za-z]'));
ALTER TABLE [dbo].[FacturasExtraidas] ADD CONSTRAINT [CK_FacturasExtraidas_Identidad]
    CHECK (([TipoComprobanteCodigo] IS NULL OR [TipoComprobanteCodigo] IN ('01', '03', '07', '08'))
       AND ([Serie] IS NULL OR (LEN([Serie]) BETWEEN 1 AND 4 AND [Serie] NOT LIKE '%[^A-Za-z0-9]%'))
       AND ([Numero] IS NULL OR [Numero] BETWEEN 1 AND 99999999)
       AND ([Serie] IS NULL OR [Numero] IS NULL OR [SerieNumeroNormalizado] IS NULL
            OR [SerieNumeroNormalizado] = [Serie] + N'-' + CONVERT(nvarchar(12), [Numero])));
ALTER TABLE [dbo].[FacturasExtraidas] ADD CONSTRAINT [CK_FacturasExtraidas_VinculoConIdentidad]
    CHECK ([FacturaId] IS NULL OR ([RucEmisor] IS NOT NULL AND [TipoComprobanteCodigo] IS NOT NULL AND [Serie] IS NOT NULL AND [Numero] IS NOT NULL));
ALTER TABLE [dbo].[FacturasExtraidas] ADD CONSTRAINT [CK_FacturasExtraidas_Importes]
    CHECK (([Subtotal] IS NULL OR [Subtotal] >= 0) AND ([Igv] IS NULL OR [Igv] >= 0) AND ([Total] IS NULL OR [Total] >= 0)
       AND ([DetraccionMonto] IS NULL OR [DetraccionMonto] >= 0)
       AND ([DetraccionPorcentaje] IS NULL OR ([DetraccionPorcentaje] >= 0 AND [DetraccionPorcentaje] <= 100)));
ALTER TABLE [dbo].[FacturasExtraidasDetalle] ADD CONSTRAINT [CK_FacturasExtraidasDetalle_Valores]
    CHECK ([Linea] >= 1 AND ([Cantidad] IS NULL OR [Cantidad] >= 0) AND ([PrecioUnitario] IS NULL OR [PrecioUnitario] >= 0) AND ([Importe] IS NULL OR [Importe] >= 0));
ALTER TABLE [dbo].[ConstanciasDetraccionExtraidas] ADD CONSTRAINT [CK_ConstanciasDetraccionExtraidas_Formato]
    CHECK (([RucProveedor] IS NULL OR (LEN([RucProveedor]) = 11 AND [RucProveedor] NOT LIKE '%[^0-9]%'))
       AND ([RucAdquiriente] IS NULL OR (LEN([RucAdquiriente]) = 11 AND [RucAdquiriente] NOT LIKE '%[^0-9]%'))
       AND ([PeriodoTributario] IS NULL OR [PeriodoTributario] NOT LIKE '%[^0-9]%')
       AND ([CodigoBienServicio] IS NULL OR [CodigoBienServicio] NOT LIKE '%[^0-9]%')
       AND ([Moneda] IS NULL OR [Moneda] LIKE '[A-Za-z][A-Za-z][A-Za-z]')
       AND ([MontoDeposito] IS NULL OR [MontoDeposito] >= 0));
ALTER TABLE [dbo].[ConstanciasDetraccionExtraidas] ADD CONSTRAINT [CK_ConstanciasDetraccionExtraidas_FechaHora]
    CHECK ([FechaHoraPago] IS NULL OR [FechaPago] IS NULL OR CAST([FechaHoraPago] AS date) = [FechaPago]);
ALTER TABLE [dbo].[ComprobantesBancariosExtraidos] ADD CONSTRAINT [CK_ComprobantesBancariosExtraidos_Valores]
    CHECK (([Moneda] IS NULL OR [Moneda] LIKE '[A-Za-z][A-Za-z][A-Za-z]') AND ([MontoTotal] IS NULL OR [MontoTotal] >= 0));
ALTER TABLE [dbo].[AplicacionesBancariasExtraidas] ADD CONSTRAINT [CK_AplicacionesBancariasExtraidas_Valores]
    CHECK ([Linea] >= 1 AND ([Moneda] IS NULL OR [Moneda] LIKE '[A-Za-z][A-Za-z][A-Za-z]') AND ([Monto] IS NULL OR [Monto] >= 0));
GO

-- Nuevas: vinculacion documental y correcciones
ALTER TABLE [dbo].[RelacionesDocumentos] ADD CONSTRAINT [CK_RelacionesDocumentos_Tipo]
    CHECK ([TipoRelacion] IN (N'Detraccion', N'PagoBancario'));
ALTER TABLE [dbo].[RelacionesDocumentos] ADD CONSTRAINT [CK_RelacionesDocumentos_Estado]
    CHECK ([EstadoVinculo] IN (N'Matched', N'PartialMatch', N'Ambiguous', N'Unmatched'));
-- Solo un pago bancario nace de una aplicacion concreta; una detraccion no.
ALTER TABLE [dbo].[RelacionesDocumentos] ADD CONSTRAINT [CK_RelacionesDocumentos_Aplicacion]
    CHECK (([TipoRelacion] = N'PagoBancario') OR ([AplicacionId] IS NULL));
ALTER TABLE [dbo].[RelacionesDocumentos] ADD CONSTRAINT [CK_RelacionesDocumentos_Moneda]
    CHECK ([Moneda] IS NULL OR [Moneda] LIKE '[A-Za-z][A-Za-z][A-Za-z]');
-- Un vinculo "Unmatched" no apunta a una factura.
ALTER TABLE [dbo].[RelacionesDocumentos] ADD CONSTRAINT [CK_RelacionesDocumentos_UnmatchedSinDestino]
    CHECK ([EstadoVinculo] <> N'Unmatched' OR [FacturaExtraidaId] IS NULL);
ALTER TABLE [dbo].[CorreccionesManuales] ADD CONSTRAINT [CK_CorreccionesManuales_Tabla]
    CHECK ([Tabla] IN (N'FacturasExtraidas', N'FacturasExtraidasDetalle', N'ConstanciasDetraccionExtraidas',
                       N'ComprobantesBancariosExtraidos', N'AplicacionesBancariasExtraidas'));
ALTER TABLE [dbo].[CorreccionesManuales] ADD CONSTRAINT [CK_CorreccionesManuales_Reversion]
    CHECK (([Vigente] = 1 AND [FechaReversion] IS NULL) OR ([Vigente] = 0 AND [FechaReversion] IS NOT NULL));
GO

/* =====================================================================================
   4. INDICES NO UNICOS
   ===================================================================================== */

-- Originales (mismas definiciones)
CREATE NONCLUSTERED INDEX [IX_Auditoria_Entidad]            ON [dbo].[Auditoria]([Entidad], [EntidadId], [FechaEvento] DESC);
CREATE NONCLUSTERED INDEX [IX_Auditoria_Usuario_Fecha]      ON [dbo].[Auditoria]([UsuarioId], [FechaEvento] DESC);
CREATE NONCLUSTERED INDEX [IX_Conciliaciones_MovimientoId]  ON [dbo].[Conciliaciones]([MovimientoId], [FechaConciliacion] DESC);
CREATE NONCLUSTERED INDEX [IX_Conciliaciones_UsuarioId]     ON [dbo].[Conciliaciones]([UsuarioId]);
CREATE NONCLUSTERED INDEX [IX_CuentasBancarias_BancoId]     ON [dbo].[CuentasBancarias]([BancoId]);
CREATE NONCLUSTERED INDEX [IX_DocumentosBancarios_MovimientoId] ON [dbo].[DocumentosBancarios]([MovimientoId]);
CREATE NONCLUSTERED INDEX [IX_ExportacionDetalle_MovimientoId]  ON [dbo].[ExportacionDetalle]([MovimientoId]);
CREATE NONCLUSTERED INDEX [IX_ExportacionesFlujo_UsuarioId]     ON [dbo].[ExportacionesFlujo]([UsuarioId]);
CREATE NONCLUSTERED INDEX [IX_Facturas_ClienteId]               ON [dbo].[Facturas]([ClienteId]);
-- Busqueda por numero normalizado (columna calculada persistida). No unico: ver UQ_Facturas_Identidad.
CREATE NONCLUSTERED INDEX [IX_Facturas_NumeroFactura]           ON [dbo].[Facturas]([NumeroFactura]);
CREATE NONCLUSTERED INDEX [IX_Facturas_SaldoPendiente]          ON [dbo].[Facturas]([ClienteId], [SaldoPendiente]) INCLUDE ([Moneda], [NumeroFactura]);
CREATE NONCLUSTERED INDEX [IX_MovimientoFactura_FacturaId]      ON [dbo].[MovimientoFactura]([FacturaId]);
CREATE NONCLUSTERED INDEX [IX_MovimientosBancarios_Bandeja]     ON [dbo].[MovimientosBancarios]([Estado], [FechaOperacion] DESC) INCLUDE ([ClienteId], [CuentaBancariaId], [NumeroOperacion], [Importe], [Moneda]);
CREATE NONCLUSTERED INDEX [IX_MovimientosBancarios_ClienteId]   ON [dbo].[MovimientosBancarios]([ClienteId]);
CREATE NONCLUSTERED INDEX [IX_MovimientosBancarios_Operacion]   ON [dbo].[MovimientosBancarios]([CuentaBancariaId], [FechaOperacion], [NumeroOperacion]);
CREATE NONCLUSTERED INDEX [IX_MovimientosBancarios_RubroId]     ON [dbo].[MovimientosBancarios]([RubroId]);
CREATE NONCLUSTERED INDEX [IX_MovimientosBancarios_TipoCambioId] ON [dbo].[MovimientosBancarios]([TipoCambioId]);
CREATE NONCLUSTERED INDEX [IX_RegistrosZohoBooks_ClaveIdempotencia] ON [dbo].[RegistrosZohoBooks]([ClaveIdempotencia]) WHERE [ClaveIdempotencia] IS NOT NULL;
CREATE NONCLUSTERED INDEX [IX_RegistrosZohoBooks_MovimientoId]  ON [dbo].[RegistrosZohoBooks]([MovimientoId], [FechaEnvio] DESC);
GO

-- Nuevas: respaldo de claves foraneas y consultas previstas
CREATE NONCLUSTERED INDEX [IX_DocumentosBancarios_DocumentoRecibidoId] ON [dbo].[DocumentosBancarios]([DocumentoRecibidoId]);
CREATE NONCLUSTERED INDEX [IX_DocumentosRecibidos_Carpeta]       ON [dbo].[DocumentosRecibidos]([CarpetaId], [FechaRecepcion] DESC);
CREATE NONCLUSTERED INDEX [IX_DocumentosRecibidos_Tipo_Estado]   ON [dbo].[DocumentosRecibidos]([TipoDocumento], [EstadoRegistro]);
CREATE NONCLUSTERED INDEX [IX_DocumentosRecibidos_Duplicado]     ON [dbo].[DocumentosRecibidos]([DuplicadoDeDocumentoId]) WHERE [DuplicadoDeDocumentoId] IS NOT NULL;
-- Deteccion de duplicados: mismo contenido en distintos documentos.
CREATE NONCLUSTERED INDEX [IX_VersionesArchivo_Hash]             ON [dbo].[VersionesArchivo]([HashSha256]) INCLUDE ([DocumentoRecibidoId]);
CREATE NONCLUSTERED INDEX [IX_ProcesamientosDocumento_Version]   ON [dbo].[ProcesamientosDocumento]([VersionArchivoId], [FechaInicio] DESC);
CREATE NONCLUSTERED INDEX [IX_ProcesamientosDocumento_Bandeja]   ON [dbo].[ProcesamientosDocumento]([EstadoProcesamiento], [TipoDetectado]) WHERE [EsVigente] = 1;
-- Busqueda por comprobante normalizado (resolver referencias que aun no tienen FacturaId).
CREATE NONCLUSTERED INDEX [IX_FacturasExtraidas_Numero]          ON [dbo].[FacturasExtraidas]([SerieNumeroNormalizado]) INCLUDE ([RucEmisor], [Moneda], [Total]);
-- Resolucion de la factura contable por identidad completa. NO es unico: el mismo comprobante puede estar en varios PDF (duplicados o versiones).
CREATE NONCLUSTERED INDEX [IX_FacturasExtraidas_Identidad]       ON [dbo].[FacturasExtraidas]([RucEmisor], [TipoComprobanteCodigo], [Serie], [Numero]) WHERE [Numero] IS NOT NULL;
CREATE NONCLUSTERED INDEX [IX_FacturasExtraidas_Cliente]         ON [dbo].[FacturasExtraidas]([ClienteId]) WHERE [ClienteId] IS NOT NULL;
CREATE NONCLUSTERED INDEX [IX_FacturasExtraidas_Factura]         ON [dbo].[FacturasExtraidas]([FacturaId]) WHERE [FacturaId] IS NOT NULL;
CREATE NONCLUSTERED INDEX [IX_ConstanciasDetraccionExtraidas_Comprobante] ON [dbo].[ConstanciasDetraccionExtraidas]([ComprobanteNormalizado]) INCLUDE ([MontoDeposito], [Moneda]);
CREATE NONCLUSTERED INDEX [IX_ConstanciasDetraccionExtraidas_Factura]     ON [dbo].[ConstanciasDetraccionExtraidas]([FacturaId]) WHERE [FacturaId] IS NOT NULL;
CREATE NONCLUSTERED INDEX [IX_ComprobantesBancariosExtraidos_Operacion]   ON [dbo].[ComprobantesBancariosExtraidos]([FechaOperacion], [Banco]);
CREATE NONCLUSTERED INDEX [IX_ComprobantesBancariosExtraidos_Movimiento]  ON [dbo].[ComprobantesBancariosExtraidos]([MovimientoId]) WHERE [MovimientoId] IS NOT NULL;
CREATE NONCLUSTERED INDEX [IX_ComprobantesBancariosExtraidos_Cuenta]      ON [dbo].[ComprobantesBancariosExtraidos]([CuentaBancariaId]) WHERE [CuentaBancariaId] IS NOT NULL;
CREATE NONCLUSTERED INDEX [IX_AplicacionesBancariasExtraidas_Referencia]  ON [dbo].[AplicacionesBancariasExtraidas]([ReferenciaNormalizada]) INCLUDE ([Monto], [Moneda]);
CREATE NONCLUSTERED INDEX [IX_AplicacionesBancariasExtraidas_FacturaExtraida] ON [dbo].[AplicacionesBancariasExtraidas]([FacturaExtraidaId]) WHERE [FacturaExtraidaId] IS NOT NULL;
CREATE NONCLUSTERED INDEX [IX_AplicacionesBancariasExtraidas_Factura]     ON [dbo].[AplicacionesBancariasExtraidas]([FacturaId]) WHERE [FacturaId] IS NOT NULL;
CREATE NONCLUSTERED INDEX [IX_RelacionesDocumentos_Origen]       ON [dbo].[RelacionesDocumentos]([ProcesamientoOrigenId]);
CREATE NONCLUSTERED INDEX [IX_RelacionesDocumentos_Factura]      ON [dbo].[RelacionesDocumentos]([FacturaExtraidaId]) WHERE [FacturaExtraidaId] IS NOT NULL;
CREATE NONCLUSTERED INDEX [IX_RelacionesDocumentos_Aplicacion]   ON [dbo].[RelacionesDocumentos]([AplicacionId]) WHERE [AplicacionId] IS NOT NULL;
CREATE NONCLUSTERED INDEX [IX_CorreccionesManuales_Procesamiento] ON [dbo].[CorreccionesManuales]([ProcesamientoId], [FechaCorreccion] DESC);
CREATE NONCLUSTERED INDEX [IX_CorreccionesManuales_Usuario]      ON [dbo].[CorreccionesManuales]([UsuarioId]);
CREATE NONCLUSTERED INDEX [IX_SharePointSitios_Usuario]          ON [dbo].[SharePointSitios]([UsuarioCreacionId]) WHERE [UsuarioCreacionId] IS NOT NULL;
CREATE NONCLUSTERED INDEX [IX_DocumentosRecibidos_Usuario]       ON [dbo].[DocumentosRecibidos]([UsuarioRegistroId]) WHERE [UsuarioRegistroId] IS NOT NULL;
GO

SET NOEXEC OFF;
GO
