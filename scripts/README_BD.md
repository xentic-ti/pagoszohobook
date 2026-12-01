# Base de datos de Spagoszohobook / XenticCobranzas (propuesta)

## Registro de cobranzas en Zoho (implementación actual)

El apartado de diseño que sigue documenta la propuesta original. Para habilitar el nuevo registro de pagos sobre una base ya preparada:

1. Utilizar la base existente preparada con los scripts 01, 02 y 03. No se necesita ningún script adicional ni cambios de tablas.
2. La aplicación utiliza `ConnectionStrings:Spagoszohobook`. No crea tablas ni aplica migraciones.
3. Reiniciar y autorizar de nuevo Zoho: se requieren `ZohoBooks.customerpayments.READ` y `ZohoBooks.customerpayments.CREATE`, además de los permisos de conciliación.
4. Leer y validar el Excel otra vez. En una fila lista, usar **Revisar y registrar pago** y confirmar la vista previa.

La persistencia usa las tablas existentes: `Clientes`, `Bancos`, `CuentasBancarias`, `Facturas`, `MovimientosBancarios`, `MovimientoFactura`, `DocumentosRecibidos`, `VersionesArchivo`, `DocumentosBancarios`, `Conciliaciones`, `RegistrosZohoBooks` y `Auditoria`. `EstadoEnvio`, `ClaveIdempotencia` y `ZohoPaymentId` guardan el envío. El campo `RespuestaApi` conserva un sobre JSON versionado con organización, usuario, instrucción, hash y estado del adjunto para recuperar reintentos. Cada cambio de estado deja una entrada en `Auditoria`. No se almacenan tokens ni el contenido del PDF.

Los catálogos se completan con los datos reales consultados en Zoho y se reutilizan sus identificadores locales. La factura requiere el RUC real del emisor (se recupera del catálogo si existe; en otro caso se solicita en la confirmación), serie/correlativo, total y saldo. La cuenta requiere banco y número real, obtenidos de Zoho o de su vinculación existente en `CuentasBancarias.CodigoCuentaZoho`. Si faltan datos se detiene el registro, sin inventarlos. La aplicación guarda las relaciones en una transacción y usa bloqueos SQL por operación, factura y actualización de catálogos, sin agregar índices al esquema.

Si la creación del pago tiene un resultado incierto, se busca en Zoho un pago con el marcador de correlación y datos coincidentes; sin evidencia no se repite el POST. Si ya existe ID, el reintento solo trabaja en el comprobante. Una subida con resultado incierto se comprueba antes de repetirse. El historial permanece disponible después de reiniciar.

**Limitación de integración:** la creación del pago está documentada en [Customer Payments](https://www.zoho.com/books/api/v3/customer-payments/), pero la especificación OpenAPI pública consultada no contiene un endpoint para adjuntar archivos a pagos recibidos. El adaptador de adjuntos intenta `POST /customerpayments/{payment_id}/attachment` (multipart `attachment`), cuya disponibilidad debe confirmarse con Zoho o probarse en la organización demo. Un rechazo deja el pago como **PDF pendiente**; no se registra otro pago ni se adjunta el PDF a la factura como sustitución. El PDF se descarga de SharePoint y valida antes de crear el pago; un 403 de SharePoint bloquea el registro.

---

Destino previsto: SQL Server 2025 LocalDB, instancia `(localdb)\MSSQLLocalDB` (sin ejecutar todavía).

Estado: **solo diseño**. Ningún script se ha ejecutado, no se creó la base, no hay conexión a SQL Server y no se tocó `XenticCobranzas.sql`.

| Archivo | Contenido |
|---|---|
| `XenticCobranzas.sql` | Script original (15 tablas). **No modificado.** |
| `01_Esquema_Propuesto.sql` | 28 tablas, claves primarias y valores por defecto. |
| `02_Restricciones_Indices.sql` | 17 claves únicas, 45 claves foráneas, 33 CHECK y 54 índices. |
| `03_SeleccionUsuario.sql` | Incremental (Fase 6.1): crea solo `SharePointSeleccionUsuario` (carpeta activa por usuario). **Pendiente de aplicar en `SpagoszohobookDB`.** |

## Orden de ejecución

1. Crear una base **nueva y vacía** (SSMS, o `CREATE DATABASE <nombre>` sin `FILENAME`: usa las rutas por defecto de la instancia).
2. Seleccionarla (`USE <nombre>`).
3. Ejecutar `01_Esquema_Propuesto.sql`.
4. Ejecutar `02_Restricciones_Indices.sql`.

Protecciones incluidas en ambos scripts (usan `SET NOEXEC ON`, así que se detienen sin hacer cambios):
- no se ejecutan en `master`, `model`, `msdb` ni `tempdb`;
- el 01 se detiene si la base ya tiene `Usuarios`, `Clientes`, `Facturas` o `DocumentosRecibidos`;
- el 02 se detiene si falta el esquema del 01 o si ya se aplicó.

Los scripts no tienen `DROP`, `DELETE`, `UPDATE` ni `INSERT`. No hay datos de ejemplo.

## Compatibilidad con SQL Server Express

- Requisito mínimo previsto: **SQL Server 2016 SP1 o superior** (cualquier edición, Express incluida). Se usa `ISJSON` (2016), índices filtrados (2008) y claves de índice de hasta 1700 bytes (2016).
- No se usa nada específico de 2022/2025: ni el tipo `json`, ni `OPTIMIZED_LOCKING`, ni `LEDGER`, ni `ACCELERATED_DATABASE_RECOVERY`, ni `OPTIMIZE_FOR_SEQUENTIAL_KEY`, ni `CATALOG_COLLATION`.
- El original fijaba `COMPATIBILITY_LEVEL = 170` y rutas `C:\Program Files\...\MSSQL17.SQL2025\...`: **no se reproducen**. La base hereda el nivel y la ruta de la instancia.
- No se fija `COLLATION`: se usa la de la instancia. Los índices únicos de texto (por ejemplo `Correo`) dependen de ella; con una colación sensible a mayúsculas, `abc` y `ABC` serían distintos.
- Express limita cada base a **10 GB** y usa un solo procesador/1 GB de memoria para el motor. Como el contenido de los PDF **no** se guarda, el crecimiento esperado es pequeño.
- Los textos JSON (`EvidenciasClasificacion`, `Advertencias`) son `nvarchar(max)` con `CHECK (ISJSON(...) = 1)`.

## Resumen

- **28 tablas** en total: **15 originales** (todas conservadas) + **13 nuevas**.
- Tipos de clave: `bigint` en tablas que crecen (documentos, extracciones) y `int` en catálogos, igual que el original.
- Fechas: `datetime2(0)` y `date`, importes `decimal(18,2)`, monedas `char(3)` (mismo criterio del original).
- Todas las claves foráneas son `NO ACTION`: no hay borrado en cascada.

## Tablas originales (15) y qué cambió

| Tabla | Estado |
|---|---|
| `Usuarios` | **Cambio**: columna `EntraObjectId` (uniqueidentifier, nula, índice único filtrado) para enlazar con Microsoft Entra ID. |
| `Auditoria` | Sin cambios. **Se reutiliza** para la auditoría de procesamiento (ver abajo). |
| `Bancos`, `CuentasBancarias`, `RubrosFlujoEfectivo`, `TiposCambio` | Sin cambios. |
| `Clientes` | Sin cambios. Es el receptor de las facturas; se resuelve por RUC. |
| `Facturas` | **Cambio**: se agregan `RucEmisor`, `TipoComprobanteCodigo`, `Serie` y `Numero` (todas `NOT NULL`); `NumeroFactura` pasa a ser una columna **calculada persistida** (`Serie + '-' + Numero`). La unicidad es compuesta (ver sección siguiente). |
| `MovimientosBancarios`, `MovimientoFactura`, `Conciliaciones` | Sin cambios. Son el registro contable. |
| `DocumentosBancarios` | **Cambio**: se eliminan `NombreArchivo`, `UrlArchivo` y `HashArchivo` y se agrega `DocumentoRecibidoId` (FK). Ahora es una tabla de asociación movimiento ↔ documento. |
| `RegistrosZohoBooks`, `ExportacionesFlujo`, `ExportacionDetalle` | Sin cambios. Zoho Books no se conecta en esta fase. |

Las 16 llaves foráneas (la de `DocumentosBancarios` se conserva y se añade una nueva hacia `DocumentosRecibidos`), 5 CHECK, índices y valores por defecto del original se reproducen con los mismos nombres.

## Tablas nuevas (13)

### SharePoint (3)
- `SharePointSitios` → `SharePointBibliotecas` → `SharePointCarpetas`: configuración de qué sitios, bibliotecas (drives) y carpetas se usan. Solo identificadores de Graph y rutas; **nunca tokens ni secretos**.

### Documentos (3)
- `DocumentosRecibidos`: un registro por archivo de SharePoint (identidad = `GraphDriveId` + `GraphItemId`, única). Guarda el tipo detectado, el estado de registro y, si el contenido coincide con otro documento, `DuplicadoDeDocumentoId`. **No exige** factura, cliente ni movimiento: se registra primero y se asocia después.
- `VersionesArchivo`: cada contenido distinto (hash SHA-256, tamaño, ETag). `EsActual` con índice único filtrado garantiza una sola versión vigente por documento. El índice `IX_VersionesArchivo_Hash` permite detectar duplicados.
- `ProcesamientosDocumento`: cada ejecución del motor sobre una versión (estado, tipo, puntaje, evidencias, advertencias, versión del motor, tiempos, usuario). Un procesamiento vigente por versión; los anteriores quedan como historial.

### Datos extraídos (5)
- `FacturasExtraidas` (+ `FacturasExtraidasDetalle`: cantidad, unidad, descripción, precio unitario, importe).
- `ConstanciasDetraccionExtraidas` (con fecha y hora de pago).
- `ComprobantesBancariosExtraidos` (banco, ordenante, beneficiario, fecha, moneda, total, número de operación **nulo si el documento no trae uno**).
- `AplicacionesBancariasExtraidas`: una fila por referencia de factura y monto.

Cada una es 1:1 con su procesamiento. Guardan el serie‑número original y el normalizado (`FFF1-00002791` → `FFF1-2791`), con índice para resolver referencias.

### Vinculación y correcciones (2)
- `RelacionesDocumentos`: vínculo documental (`Detraccion` o `PagoBancario`) con estado `Matched / PartialMatch / Ambiguous / Unmatched`, motivo, nota de importe y moneda original.
- `CorreccionesManuales`: tabla, registro, campo, valor original, valor corregido, motivo, usuario y fecha; con reversión.

## Relaciones principales

```
SharePointSitios 1─* SharePointBibliotecas 1─* SharePointCarpetas 1─* DocumentosRecibidos
DocumentosRecibidos 1─* VersionesArchivo 1─* ProcesamientosDocumento
ProcesamientosDocumento 1─1 FacturasExtraidas 1─* FacturasExtraidasDetalle
ProcesamientosDocumento 1─1 ConstanciasDetraccionExtraidas
ProcesamientosDocumento 1─1 ComprobantesBancariosExtraidos 1─* AplicacionesBancariasExtraidas
ProcesamientosDocumento 1─* RelacionesDocumentos *─0..1 FacturasExtraidas
ProcesamientosDocumento 1─* CorreccionesManuales

Vínculos contables OPCIONALES (nulos hasta que exista el registro):
FacturasExtraidas.FacturaId / ClienteId            → Facturas / Clientes
ConstanciasDetraccionExtraidas.FacturaId           → Facturas
AplicacionesBancariasExtraidas.FacturaId           → Facturas
ComprobantesBancariosExtraidos.MovimientoId / CuentaBancariaId → MovimientosBancarios / CuentasBancarias
DocumentosBancarios.DocumentoRecibidoId            → DocumentosRecibidos
```

## Decisiones de diseño

1. **Identidad del comprobante (ver la sección "Identidad del comprobante").**
2. **Documento antes que factura.** Ninguna tabla documental exige un registro contable. Los vínculos a `Facturas`, `Clientes` y `MovimientosBancarios` son nulos hasta que existan.
3. **Una aplicación bancaria puede citar una factura que no existe.** `AplicacionesBancariasExtraidas` guarda `ReferenciaNormalizada` y deja `FacturaId` nulo; se completa después buscando por ese valor.
4. **Vinculación documental ≠ conciliación contable.** `RelacionesDocumentos` no tiene estado "conciliado". La conciliación sigue siendo `Conciliaciones` + `MovimientoFactura` + `Facturas.SaldoPendiente`. Una coincidencia de importes (incluida la porcentual con la detracción) queda solo como nota (`NotaImporte`), igual que en la aplicación.
5. **Lo extraído no se sobrescribe.** Las correcciones manuales van en `CorreccionesManuales`; el valor original se conserva.
6. **Sin duplicación con las tablas existentes.** El nombre, la ruta y el hash del archivo viven solo en `DocumentosRecibidos`/`VersionesArchivo` (por eso `DocumentosBancarios` los pierde). Los importes aplicados siguen en `MovimientoFactura`. No se crea otra tabla de usuarios, bancos ni clientes.
7. **Auditoría de procesamiento sin tabla nueva.** `Auditoria` ya registra entidad, id, acción, usuario, fecha y detalle. Convención sugerida: `Entidad` = `ProcesamientoDocumento` / `DocumentoRecibido` / `CorreccionManual`, `Accion` = `Procesar`, `Reprocesar`, `Corregir`, `Revertir`, `Descartar`. El resultado y los tiempos de cada ejecución ya están en `ProcesamientosDocumento`.
8. **El contenido del PDF no se almacena.** Ni el archivo ni el texto extraído (puede contener datos de terceros). Se guardan metadatos, hash y campos. Para reprocesar se vuelve a descargar de SharePoint.
9. **Control de duplicados.** El hash no es único: el mismo contenido puede estar en dos rutas. Se marca `DuplicadoDeDocumentoId`. Una nueva versión del mismo archivo se agrega a `VersionesArchivo`.
10. **Moneda.** Se guarda siempre la moneda original; no se convierte ni se usa `TiposCambio` en las tablas documentales.
11. **Estados como texto con CHECK**, usando los mismos nombres que los enumerados de la aplicación (`Invoice`, `Processed`, `Matched`…). Evita tablas de catálogo y facilita la conversión de enumerados en EF Core.
12. **Sin cascadas y sin triggers.** Todo borrado debe ser explícito.

## Identidad del comprobante (cambio de esta revisión)

**Problema.** La versión anterior exigía `UNIQUE (NumeroFactura)`. Dos emisores distintos pueden emitir `F001-100`, así que el número solo no identifica un comprobante.

**Modelo anterior:** `Facturas` solo tenía el texto `NumeroFactura`; no tenía RUC del emisor ni tipo de comprobante. Se agregaron los cuatro campos mínimos.

**Facturas contables (`Facturas`)** — identidad completa, todas las columnas `NOT NULL`:

| Columna | Tipo | Notas |
|---|---|---|
| `RucEmisor` | `varchar(11)` | 11 dígitos (CHECK). |
| `TipoComprobanteCodigo` | `char(2)` | Catálogo SUNAT: `01` factura, `03` boleta, `07` nota de crédito, `08` nota de débito (CHECK). |
| `Serie` | `varchar(4)` | 1 a 4 caracteres alfanuméricos (CHECK). |
| `Numero` | `int` | 1 a 99 999 999, sin ceros a la izquierda (CHECK). |
| `NumeroFactura` | calculada, persistida | `Serie + '-' + Numero`, p. ej. `FFF1-2791`. No se escribe desde la aplicación y no puede contradecir a `Serie`/`Numero`. Mantiene el índice de búsqueda `IX_Facturas_NumeroFactura` (**no único**). |

Restricciones:
- `UQ_Facturas_Identidad` → **UNIQUE (`RucEmisor`, `TipoComprobanteCodigo`, `Serie`, `Numero`)**. Evita duplicados del mismo comprobante y permite el mismo número a emisores distintos.
- `UQ_Facturas_Id_Identidad` → UNIQUE (`FacturaId`, + las cuatro columnas anteriores). Es redundante a propósito (`FacturaId` ya es único): sirve de destino a la clave foránea compuesta de abajo.

**Facturas extraídas (`FacturasExtraidas`)** — lo que dice el PDF; puede estar incompleto:
- Se agregan `TipoComprobanteCodigo`, `Serie` y `Numero`, **nulables** (el extractor puede no identificarlos). `RucEmisor`, `SerieNumeroOriginal` y `SerieNumeroNormalizado` ya existían.
- **No hay unicidad por comprobante** en esta tabla: el mismo comprobante puede estar en varios PDF (duplicados o versiones, controlados por hash). Tiene un índice **no único** `IX_FacturasExtraidas_Identidad`.
- `CK_FacturasExtraidas_Identidad`: tipo, serie y número con el mismo formato que en `Facturas`; si hay serie, número y normalizado, deben coincidir.
- **Integridad referencial compuesta:** `FK_FacturasExtraidas_Facturas` = (`FacturaId`, `RucEmisor`, `TipoComprobanteCodigo`, `Serie`, `Numero`) → `Facturas` (`UQ_Facturas_Id_Identidad`). Una factura extraída solo puede apuntar a la factura contable con **la misma identidad**.
- `CK_FacturasExtraidas_VinculoConIdentidad`: si hay `FacturaId`, los cuatro campos de identidad deben estar presentes. Sin él, SQL Server no evaluaría la clave compuesta con columnas nulas.

**Otros documentos.** `ConstanciasDetraccionExtraidas` (tiene `RucProveedor`) y `AplicacionesBancariasExtraidas` (solo trae la referencia y el nombre del beneficiario, no el RUC) conservan `FacturaId` nulo y simple. Se completan cuando el vínculo se confirma; si dos emisores tienen el mismo número, el estado sigue siendo `Ambiguous` en `RelacionesDocumentos`, como en la aplicación. No se agregaron más columnas porque el modelo actual no extrae el RUC en el comprobante bancario.

**Efecto en la aplicación (no modificada):** al guardar una factura contable habrá que derivar `Serie` y `Numero` de `InvoiceIdNormalizer` (por ejemplo `FFF1-2791` → `FFF1`, `2791`) y el tipo `01` para facturas. El código ASP.NET no se tocó.

## Compatibilidad con SQL Server 2025 LocalDB

Revisado por lectura, **sin ejecutar nada contra LocalDB**:
- Nivel de compatibilidad: una base nueva en 2025 toma el nivel 170. Los scripts no dependen del nivel; usan solo T-SQL de 2016 en adelante.
- Opciones de sesión: ambos scripts fijan `ANSI_NULLS`, `QUOTED_IDENTIFIER`, `ANSI_PADDING`, `ANSI_WARNINGS`, `ARITHABORT`, `CONCAT_NULL_YIELDS_NULL` en `ON` y `NUMERIC_ROUNDABORT` en `OFF`. Son obligatorias para columnas calculadas persistidas y para los índices filtrados o que las incluyen.
- La columna calculada es determinista (`varchar + nvarchar + CONVERT(int)`), requisito para persistirla.
- LocalDB crea sus archivos en el perfil del usuario; los scripts no fijan rutas. Límite de 10 GB por base, igual que Express.
- Antes de usar la instancia hay que iniciarla (`SqlLocalDB start MSSQLLocalDB`) y crear la base manualmente; **eso no se hizo**.
- Sin validar contra un servidor real: ver riesgo 12.

## Dependencias entre los scripts

- El 01 no depende de nada. Todas las claves foráneas, unicidades, CHECK e índices están en el 02, de modo que el orden de las tablas dentro del 01 no importa.
- El 02 requiere el 01: se detiene si faltan `Usuarios` o `CorreccionesManuales`, o si ya se aplicó.
- Dentro del 02: primero los `UNIQUE` (incluidos los destinos de las claves foráneas, como `UQ_Facturas_Id_Identidad`), después las claves foráneas, luego los CHECK y por último los índices.
- Verificación por script (estructural): 28 tablas con clave primaria; 45 claves foráneas cuyo destino es una PK o UNIQUE existente y con tipos de columna idénticos; todas las columnas citadas por UNIQUE, CHECK e índices existen; sin nombres de restricción o índice repetidos; sin `DROP`, `DELETE`, `INSERT` ni `UPDATE`.

## Riesgos y decisiones pendientes

| # | Tema | Detalle |
|---|---|---|
| 1 | Identidad de `Facturas` | Resuelto: unicidad compuesta (ver abajo). Pendiente confirmar que toda factura contable es un comprobante SUNAT (serie de hasta 4 caracteres, número entero de hasta 8 dígitos). Un número de Zoho con otro formato no cabría en `Serie`/`Numero`. |
| 2 | `DocumentosBancarios` pierde columnas | Es un cambio incompatible con el original. Si existe una base con datos en uso, se requiere un script de migración distinto (no incluido: estos scripts son para una base nueva). |
| 3 | Colación | No se fija. Confirmar la de la instancia Express. |
| 4 | Texto extraído | No se guarda. Si se necesita para auditoría o mostrarlo sin descargar, hay que decidir retención y privacidad. |
| 5 | Dominio de monedas | Solo se exige formato de 3 letras. Si se decide restringir a `PEN`/`USD`, agregar un CHECK. |
| 6 | Valores de `Conciliaciones.Estado`, `MovimientosBancarios.Estado` y `RegistrosZohoBooks.EstadoEnvio` | El original no define el dominio y no se inventó. Falta acordar y agregar CHECK. |
| 7 | Cuenta del beneficiario | El PDF bancario muestra la cuenta de abono, pero el extractor actual no la captura; solo se previó `CuentaBancariaId`. |
| 8 | Emisor propio | Se asume que las facturas son emitidas por Xentic (la propia empresa) y el receptor es el `Cliente`. Un emisor distinto requeriría una tabla de proveedores. |
| 9 | Longitudes | `RutaRelativa` limitada a 800 caracteres para poder indexarla. Rutas de SharePoint más largas no cabrían. |
| 10 | Identificadores de Graph | `nvarchar(200)` para sitio, drive e item. Verificar con datos reales. |
| 11 | Autorización | La base no impone permisos por carpeta o cliente; eso queda en la aplicación (Entra ID). |
| 12 | Sin validar en una instancia | La sintaxis se revisó con un verificador propio de estructura (tablas, columnas, claves y nombres), **no** con un servidor SQL, porque no se permitió conectar ni ejecutar. Conviene una corrida de prueba en una base vacía de Express antes de adoptar el esquema. |


## Script incremental 03: carpeta activa por usuario (Fase 6.1)

Los scripts 01 y 02 ya se aplicaron en `SpagoszohobookDB` (28 tablas). El 03 agrega la tabla 29 y **no se ha ejecutado en la base principal**; solo se probó en bases temporales de las pruebas automatizadas.

`dbo.SharePointSeleccionUsuario`

| Columna | Tipo | Notas |
|---|---|---|
| `UsuarioId` | `int` PK | FK a `Usuarios.UsuarioId`. Al ser la clave primaria, hay como máximo una carpeta activa por usuario. |
| `CarpetaId` | `int` NOT NULL | FK a `SharePointCarpetas.CarpetaId` (índice `IX_SharePointSeleccionUsuario_Carpeta`). |
| `FechaActualizacion` | `datetime2(0)` NOT NULL | UTC (`SYSUTCDATETIME()` por defecto; la aplicación la fija al cambiar la carpeta). |

- `SharePointCarpetas.Activa` sigue siendo un indicador **global** (carpeta habilitada); no guarda preferencias personales.
- El script aborta sin cambios si la base no es `SpagoszohobookDB` (o una base de pruebas `SpagoszohobookTest_*`), si faltan `Usuarios`/`SharePointCarpetas`, sus claves primarias o `UX_Usuarios_EntraObjectId`. Si la tabla ya existe, no hace nada. No usa `DROP`, `DELETE`, `TRUNCATE`, `UPDATE` ni `INSERT`.
- **Usuarios:** la aplicación identifica al usuario por `EntraObjectId` (claim `oid`). Si no existe, lo crea con `Rol = 'Usuario'` (sin privilegios) y el correo del token. Si ya hay un usuario local con ese correo **sin** `EntraObjectId`, **no** se vincula automáticamente (evita suplantación por un correo reclamado): la operación falla con un mensaje y requiere revisión manual.

### Aplicarlo manualmente
1. Abrir una consulta contra `(localdb)\MSSQLLocalDB` y ejecutar `USE SpagoszohobookDB;`.
2. Ejecutar `scripts_SeleccionUsuario.sql` completo (SSMS, Azure Data Studio o `sqlcmd -S "(localdb)\MSSQLLocalDB" -d SpagoszohobookDB -E -i scripts_SeleccionUsuario.sql`).
3. Comprobar: `SELECT COUNT(*) FROM sys.tables;` debe devolver 29.
