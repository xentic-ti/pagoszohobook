# Guía de continuidad — Spagoszohobook

Fecha de revisión: 01/12/2026. Documento elaborado a partir del código actual y de las instrucciones externas del agente Cowork facilitadas por el responsable del proyecto.

## 1. Objetivo y alcance

La aplicación registra en Zoho Books cobranzas que **ya se ejecutaron en el banco**. Lee el Excel de movimientos y sus comprobantes en SharePoint, relaciona cada cobranza con una factura de venta y, tras confirmación del usuario, crea el pago recibido y adjunta el PDF.

No ejecuta transferencias bancarias. La primera implementación corresponde a **cobranzas de clientes / invoices / customerpayments**. Los pagos a proveedores son parte del objetivo general, pero no tienen un flujo de registro equivalente implementado en este módulo.

El agente Cowork prepara los entregables; la aplicación los consume. Son componentes separados: esta aplicación no ejecuta la skill de Cowork ni su script Python.

## 2. Arquitectura y archivos principales

ASP.NET Core MVC sobre .NET 10, vistas Razor, Bootstrap y CSS/JavaScript propios; no utiliza Fluent UI. SQL Server se accede con EF Core para configuración de SharePoint y con Microsoft.Data.SqlClient para cobranzas. Se utiliza Microsoft.Identity.Web para Entra ID y PdfPig para el análisis general de PDF.

| Componente | Archivo / función |
|---|---|
| Composición de servicios y seguridad | [Program.cs](../Program.cs) |
| SDK y dependencias | [Spagoszohobook.csproj](../Spagoszohobook.csproj) |
| Configuración de SharePoint | [ConfiguracionController.cs](../Controllers/ConfiguracionController.cs) y [SharePointConfigurationStore.cs](../Services/Configuration/SharePointConfigurationStore.cs) |
| Navegación Graph | [GraphSharePointExplorerService.cs](../Services/GraphSharePointExplorerService.cs) |
| Importación de Excel y asociación de PDF | [SharePointCobranzasImportService.cs](../Services/Cobranzas/SharePointCobranzasImportService.cs) |
| Lectura de celdas | [FlujoEfectivoReader.cs](../Services/Cobranzas/FlujoEfectivoReader.cs) |
| Persistencia de importaciones | [SqlCobranzaImports.cs](../Services/Cobranzas/SqlCobranzaImports.cs) |
| Flujo MVC de cobranzas | [CobranzasController.cs](../Controllers/CobranzasController.cs) |
| OAuth de Zoho | [ZohoBooksOAuthService.cs](../Services/ZohoBooksOAuthService.cs), [ZohoBooksSessionService.cs](../Services/ZohoBooksSessionService.cs) y [ZohoBooksController.cs](../Controllers/ZohoBooksController.cs) |
| Validación de factura/cuenta/pago existente | [ZohoCobranzasService.cs](../Services/Cobranzas/ZohoCobranzasService.cs) |
| Registro, recuperación y reintentos | [CobroRegistrationService.cs](../Services/Cobranzas/CobroRegistrationService.cs) |
| HTTP de creación y adjunto | [ZohoCobroApi.cs](../Services/Cobranzas/ZohoCobroApi.cs) |
| Registro SQL del pago | [SqlCobroJournal.cs](../Services/Cobranzas/SqlCobroJournal.cs) |
| Interfaz | [Views/Cobranzas](../Views/Cobranzas), [cobranzas.css](../wwwroot/css/cobranzas.css), [cobranzas.js](../wwwroot/js/cobranzas.js) |

## 3. Preparación de otra máquina

### 3.1. Requisitos

- Instalar el SDK de .NET 10 y comprobar `dotnet --version`.
- Tener una instancia SQL Server accesible y una herramienta para ejecutar scripts, por ejemplo SSMS.
- Obtener acceso al tenant de Microsoft, sitio/biblioteca de SharePoint, registro de aplicación Entra y organización Zoho correspondiente.
- Tener credenciales OAuth propias o autorizadas para desarrollo. Los secretos de otro usuario/máquina **no viajan con Git**.

Desde la raíz del repositorio:

```powershell
dotnet restore
dotnet dev-certs https --trust
```

### 3.2. Migrar los tres scripts de base de datos

**En una instalación nueva deben aplicarse los tres scripts, en este orden y sobre la misma base:**

1. [01_Esquema_Propuesto.sql](../scripts/01_Esquema_Propuesto.sql): tablas, claves primarias y valores predeterminados.
2. [02_Restricciones_Indices.sql](../scripts/02_Restricciones_Indices.sql): claves foráneas, restricciones e índices.
3. [03_SeleccionUsuario.sql](../scripts/03_SeleccionUsuario.sql): carpeta activa de SharePoint por usuario.

Son scripts SQL de instalación, **no migraciones EF Core**. El arranque no ejecuta `Database.Migrate()` ni `EnsureCreated()`. No utilizar `dotnet ef database update` como sustituto de estos scripts.

Crear una base nueva y vacía llamada `SpagoszohobookDB`, seleccionarla en SSMS y ejecutar cada archivo completo. El script 03 verifica expresamente ese nombre; también admite el prefijo de las bases automatizadas `SpagoszohobookTest_`. No asumir que se puede cambiar el nombre sin revisar esa protección.

El esquema completo esperado tiene 29 tablas: 28 del script 01 y una del 03. El 01 y el 02 tienen protecciones y no son scripts para volver a ejecutar indiscriminadamente sobre una instalación existente. El 03 detecta si ya está aplicado. Si se restaura un backup completo, comprobar qué scripts están incorporados antes de ejecutar nada. Si un script activa `SET NOEXEC ON` por una protección, usar una nueva ventana de consulta para continuar correctamente.

No se necesita un script 04 para el flujo actual. No usar scripts históricos como alternativa al esquema 01/02/03.

Comprobación de solo lectura:

```sql
USE SpagoszohobookDB;
SELECT DB_NAME() AS BaseActual, ORIGINAL_LOGIN() AS LoginActual, USER_NAME() AS UsuarioBase;
SELECT COUNT(*) AS TablasVisibles FROM sys.tables;
SELECT name FROM sys.tables ORDER BY name;
SELECT OBJECT_ID(N'dbo.RegistrosZohoBooks', N'U') AS RegistroPagos,
       OBJECT_ID(N'dbo.ProcesamientosDocumento', N'U') AS Procesamientos,
       OBJECT_ID(N'dbo.SharePointSeleccionUsuario', N'U') AS SeleccionUsuario;
```

Para crear el esquema se requieren permisos DDL. Para ejecutar la aplicación, el usuario de conexión necesita lectura/escritura en las tablas usadas; no necesita ser administrador del servidor. Con `Integrated Security=True`, SQL autentica a la identidad Windows del proceso que ejecuta `dotnet`, no al usuario con que se abrió SSMS y tampoco al usuario Microsoft del navegador. Solicitar al administrador el login y usuario de base correspondientes y sus permisos. No copiar un login AzureAD de otra máquina.

### 3.3. Configurar User Secrets

Ejecutar los comandos en la carpeta que contiene el proyecto. Ya existe `UserSecretsId` en el proyecto; no es necesario generar otro.

Los siguientes valores son **plantillas**: reemplazar todos los marcadores. No contienen credenciales utilizables.

```powershell
dotnet user-secrets set "ConnectionStrings:Spagoszohobook" 'Server=<SERVIDOR>\<INSTANCIA>;Database=SpagoszohobookDB;Integrated Security=True;Encrypt=True;TrustServerCertificate=True;'

dotnet user-secrets set "SharePoint:Provider" "Graph"
dotnet user-secrets set "AzureAd:Instance" "https://login.microsoftonline.com/"
dotnet user-secrets set "AzureAd:TenantId" "<TENANT-ID-GUID>"
dotnet user-secrets set "AzureAd:ClientId" "<APPLICATION-CLIENT-ID-GUID>"
dotnet user-secrets set "AzureAd:ClientSecret" "<VALOR-DEL-SECRETO>"
dotnet user-secrets set "AzureAd:CallbackPath" "/signin-oidc"
dotnet user-secrets set "AzureAd:SignedOutCallbackPath" "/signout-callback-oidc"

dotnet user-secrets set "ZohoBooks:ClientId" "<ZOHO-CLIENT-ID>"
dotnet user-secrets set "ZohoBooks:ClientSecret" "<ZOHO-CLIENT-SECRET>"
dotnet user-secrets set "ZohoBooks:RedirectUri" "https://localhost:7072/ZohoBooks/Callback"
dotnet user-secrets set "ZohoBooks:AccountsBaseUrl" "https://accounts.zoho.com"
```

La región de Zoho debe coincidir con la cuenta/cliente OAuth; el dominio anterior es el ejemplo de la región `.com`. El código admite varias regiones y usa el `api_domain` devuelto por Zoho. No forzar otra región ni mezclar credenciales de centros de datos diferentes.

`TrustServerCertificate=True` facilita el desarrollo local con certificado SQL no confiable; revisar certificados y política de conexión antes de desplegar. Si se usa autenticación SQL, acordar una cuenta de aplicación y sustituir Integrated Security por sus credenciales en el secreto, sin guardarlas en el repositorio.

`dotnet user-secrets list` muestra los **valores completos**, incluidas contraseñas: no pegar su salida en tickets ni documentación. User Secrets es almacenamiento de desarrollo y no un almacén cifrado de producción. En despliegue usar configuración protegida del entorno; las claves equivalentes en variables de entorno usan `__`, por ejemplo `ConnectionStrings__Spagoszohobook`.

### 3.4. Microsoft Entra / SharePoint

En el registro de aplicación Entra:

- Usar una plataforma Web con URI de retorno `https://localhost:7072/signin-oidc`.
- Configurar Tenant ID y Application/Client ID como valores distintos. El secreto requiere su **valor**, no el identificador del secreto.
- El código solicita permisos **delegados** de Graph: `User.Read`, `Sites.ReadWrite.All`, `Files.ReadWrite.All`. Revisar consentimiento del administrador según la política del tenant. Aunque este flujo lee archivos, actualmente solicita esos alcances de escritura; no reemplazarlos sin revisar el código y el consentimiento.
- El usuario autenticado debe tener acceso real al sitio, biblioteca y archivos. El Client Secret no concede por sí mismo acceso a todos los documentos.

La implementación usa inicio de sesión de usuario y tokens delegados; no es una integración desatendida por `client_credentials`.

En la aplicación, iniciar sesión con Microsoft, abrir `/Configuracion/SharePoint`, resolver el sitio, elegir biblioteca y guardar/activar una carpeta. La activación registra o vincula al usuario por su `EntraObjectId` en `Usuarios` y guarda su selección en `SharePointSeleccionUsuario`. Esta preparación es necesaria antes de importar o registrar cobros, porque los servicios SQL exigen un usuario local activo.

`SharePoint:Provider=Mock` es demostración; `Graph` activa la navegación real. Ver también [MicrosoftGraphSharePointExplorer.md](MicrosoftGraphSharePointExplorer.md).

### 3.5. Zoho Books

Registrar un cliente OAuth **Server-based** en la consola de Zoho, con retorno exacto `https://localhost:7072/ZohoBooks/Callback`. Abrir `/ZohoBooks` y pulsar conectar para autorizar. No se usa Self Client ni se pega un grant code manualmente en la aplicación.

Alcances solicitados por el código:

```text
ZohoBooks.settings.READ
ZohoBooks.invoices.READ
ZohoBooks.banking.READ
ZohoBooks.customerpayments.READ
ZohoBooks.customerpayments.CREATE
```

La autorización solicita acceso offline y consentimiento. El servidor intercambia el código por access/refresh token; renueva el access token mientras exista la sesión. **Server-based no significa operación permanente sin sesión:** actualmente los tokens están en memoria y se pierden al reiniciar.

Elegir la organización correcta, preferentemente demo para pruebas. En Banca de Zoho crear o completar la cuenta contable de depósito y su moneda; no se necesita conexión a banca por internet para dar de alta la cuenta manualmente. La aplicación requiere además banco y número de cuenta para el catálogo SQL. Una cuenta de caja como «Fondo fijo» puede aparecer en Zoho y no tener esos datos. No introducir números inventados para superar la validación.

### 3.6. Ejecutar

```powershell
dotnet run --launch-profile https
```

Abrir `https://localhost:7072`. Los puertos definidos están en [launchSettings.json](../Properties/launchSettings.json).

Alternativa desde DLL, después de compilar:

```powershell
dotnet build
$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet ./bin/Debug/net10.0/Spagoszohobook.dll --urls "https://localhost:7072"
```

Con ejecución directa de DLL no se aplica automáticamente el perfil de lanzamiento. El entorno Development permite cargar User Secrets con la configuración predeterminada. En Git Bash usar `/` en las rutas y `export ASPNETCORE_ENVIRONMENT=Development`; las barras `\` sin comillas se interpretan como escapes.

## 4. Contrato con el agente Cowork

Se revisaron `skill.docx` y `procesar-movimientos-bancos.zip` entregados externamente. No forman parte de este repositorio; solicitar al responsable esos archivos para mantener también el agente. El ZIP contiene `SKILL.md`, `scripts/bancos.py` y `references/formato-flujo.md`.

### Qué hace el agente

1. Descarga los movimientos BCP MN/ME, vouchers Telecrédito, fuentes de Banco de la Nación y reportes de cuentas por cobrar. Lee el Excel maestro como referencia, sin modificarlo.
2. Ejecuta `bancos.py analizar` y genera `plan.json`. Cruza referencias de factura, ordenantes, saldos, importes y reglas de detracción. Excluye duplicados contra el maestro por fecha, monto y operación.
3. Revisa excepciones; si no hay evidencia suficiente conserva `POR IDENTIFICAR` o `FFF1-3XXX`. No debe inventar facturas, vouchers ni datos faltantes.
4. Ejecuta `bancos.py pdfs`: genera copias por movimiento. En reportes interbancarios depura las operaciones ajenas según las instrucciones del agente; no sobrescribe originales.
5. Ejecuta `bancos.py excel`: genera un archivo «Movimientos bancos … para flujo.xlsx», hoja `Tabla_FlujoEfectivoXENTIC`, tabla `Tabla1`, 17 columnas, fórmulas del maestro y observaciones amarillas/comentarios.
6. Sube el Excel y los PDF a SharePoint. La skill recibida indica `Temporal pagos y cobranzas/cobranzas temp/<DDMMAA de ejecución>` en el sitio financiero. Esa ruta pertenece al agente, **no es una ruta obligatoria de la aplicación**.

La skill puede asociar sumas de dos facturas y analizar detracciones. El módulo de registro actual de la aplicación no implementa todos esos casos: exige una sola factura por fila y bloquea operaciones repetidas que requieren distribución.

### Nombres y códigos

Nombre de PDF de cobranza producido por el agente:

```text
<FACTURA(S)> <CLIENTE EN ZOHO> <DDMMAA DEL ABONO>.pdf
FFF1-2791 BUILDING SYSTEMS PERU S.A.C 071026.pdf
```

La fecha del nombre es la fecha bancaria del abono, que puede diferir de la fecha de la carpeta de ejecución.

El código de voucher se escribe en el Excel: `<PREFIJO>-<NN><MM><YY>`, con correlativo mensual por prefijo; por ejemplo `CBME-181026` significa prefijo CBME, correlativo 18, mes 10, año 26. **No es una fecha completa.** Prefijos de la skill: CBMN, CBME, CBDET, PPMN, PPME, OTMN y OTME. Para egresos la skill contempla `PAGO <OC/CP> <BENEFICIARIO> <DDMMAA>.pdf`; el módulo actual de cobranzas no procesa ese flujo de proveedores.

## 5. Cómo lee la aplicación los entregables de SharePoint

El usuario navega, selecciona el Excel `.xlsx` y la carpeta de comprobantes. Pueden estar juntos o los PDF en una subcarpeta visible del directorio del Excel. La selección de comprobantes no admite hoy cualquier carpeta arbitraria fuera de esa relación.

Ejemplo compatible, sin rutas fijas en el código:

```text
Documentos/
  carpeta elegida/
    archivo-procesado.xlsx
    cobranzas/
      FFF1-2791 BUILDING SYSTEMS PERU S.A.C 071026.pdf
```

También se admite la entrega de la skill con Excel y PDF juntos. Los nombres `temp`, `fecha` y `cobranzas` no son requisitos universales.

### Lectura del Excel

La vía principal consulta celdas a Graph con el token delegado del usuario:

```text
GET /v1.0/drives/{driveId}/items/{workbookId}/workbook/worksheets/Tabla_FlujoEfectivoXENTIC/usedRange(valuesOnly=true)?$select=values,text,rowIndex,columnIndex
```

**No descarga manualmente el XLSX ni necesita guardarlo en disco.** Este camino evita las redirecciones a enlaces temporales de SharePoint que devolvían 403 en el entorno de desarrollo. Si falla la lectura de celdas, el servicio intenta la descarga estándar y lee el ZIP/XML del XLSX en memoria. No reintroducir como solución principal un formulario de carga manual.

El rango debe comenzar en A1; se admite hasta 20 000 filas y la respuesta del rango está limitada a 25 MB. El lector usa valores/texto de Graph para conservar ceros iniciales en operaciones y documentos. No calcula por sí mismo todas las fórmulas de un libro.

| Columna | Uso actual |
|---|---|
| A | Fecha de operación |
| D | Ingreso en moneda nacional: si es positivo, importe PEN |
| E | Ingreso en moneda extranjera: si D no es positivo, importe USD |
| G | Número de operación bancaria |
| H | Cliente/proveedor |
| J | Número de documento/factura |
| K | Cuenta bancaria del Excel |
| L | Rubro: solo importa filas cuyo texto contiene «cobranza» |
| Q | Código del voucher |

El lector exige encabezados compatibles en A, G, H, J y Q. Tener importes positivos en D y E, faltar cliente/documento/voucher/operación o una fecha inválida genera observaciones. No basta con que la fila esté pintada de amarillo: **la aplicación no interpreta automáticamente todos los comentarios y colores de Cowork**. Sus reglas se basan en los valores y validaciones programadas.

### Asociación de cada fila con su PDF

Primero normaliza nombre de archivo, factura y cliente: quita tildes y caracteres no alfanuméricos y convierte a mayúsculas. Busca un nombre cuyo inicio sea, en este orden:

```text
factura normalizada + cliente normalizado + fecha bancaria ddMMyy
```

La coincidencia debe ser única. Si no existe, intenta la alternativa del número de voucher dentro del nombre del PDF. Varias coincidencias o un mismo PDF reutilizado por varias filas generan observaciones. `POR IDENTIFICAR` y `3XXX` se bloquean.

En este flujo **no utiliza OCR ni el contenido del PDF para descubrir a qué fila pertenece**: utiliza el nombre preparado por Cowork y los datos del Excel. El módulo general `/Documentos` es otro flujo.

## 6. Relación con la factura de Zoho y registro

1. Elegir organización y cargar sus cuentas bancarias.
2. Mapear cada combinación cuenta del Excel + moneda a una cuenta de depósito de Zoho.
3. Validar: buscar factura por `invoice_number` exacto y consultar su detalle y pagos. Comparar cliente normalizado, moneda, estado y saldo.
4. Comprobar operación existente: misma referencia, fecha e importe se muestra como registrada. Diferencias o un pago de igual fecha/importe con otra referencia requieren revisión. Se revisan también duplicados del Excel y suma de importes por factura.
5. Permitir pago parcial si el importe es positivo y no supera el saldo. Una fila con varias facturas necesita distribución y no está lista para registrar.
6. Abrir confirmación: descargar el PDF de SharePoint en memoria, comprobar firma `%PDF-`, máximo 5 MB y guardar su huella para detectar cambios.
7. Completar los datos obligatorios del catálogo local: RUC real del **emisor** de la factura, banco y número de cuenta. El RUC se recupera de `Facturas` si ya existe; de lo contrario se solicita. No es el RUC del cliente y no es un campo enviado en la creación del pago a Zoho.
8. Confirmar: vuelve a consultar Zoho para detectar cambios de saldo, factura o tipo de cambio antes del POST.
9. Crear `POST /books/v3/customerpayments?organization_id=...`: cliente, forma de pago, importe, fecha, operación como referencia, cuenta de depósito, tipo de cambio consultado en la factura y factura/importe aplicado.
10. Guardar `payment_id` en SQL y luego adjuntar PDF al pago mediante el adaptador `customerpayments/{payment_id}/attachment`. No adjuntarlo a la factura como sustitución.

### Notas y protección de reintentos

Las notas son editables y se prellenan con `Cobranza <voucher>. XENTIC:<clave>`. Al enviar, se conserva o repone el marcador XENTIC. Las notas editadas forman parte del intento guardado en SQL.

La clave SHA-256 se calcula con organización, cuenta de Zoho, moneda, fecha y operación normalizada. No es una contraseña. Permite recuperar un pago cuando un intento quedó sin respuesta y evita reenviarlo a ciegas. Hay bloqueos SQL por operación y factura; no retirar esos controles al reorganizar la interfaz.

Estados internos: `Preparado`, `Creando`, `Revision`, `PagoCreado`, `Adjuntando`, `AdjuntoPendiente`, `Completo`. Un pago creado con adjunto pendiente **ya es un pago**. El reintento debe subir/verificar el archivo, no crear otro pago. Si el resultado de creación es incierto, se busca el marcador en Zoho antes de decidir.

El responsable reportó que la creación y el adjunto funcionan en su organización. El adaptador de adjunto está aislado y el código mantiene una advertencia porque esa ruta no está recogida en el OpenAPI público utilizado durante el desarrollo. Validar nuevamente con la organización/región de destino; no asumir certificación de todos los escenarios.

## 7. Cómo se utiliza SQL actualmente

### Configuración

`SharePointSitios`, `SharePointBibliotecas`, `SharePointCarpetas`, `Usuarios` y `SharePointSeleccionUsuario`: sitio, biblioteca, carpeta y selección activa por usuario. No guardan tokens.

### Importaciones de cobranzas

`SqlCobranzaImports` guarda el Excel como `DocumentosRecibidos`, una versión en `VersionesArchivo` y el análisis en `ProcesamientosDocumento`, con `VersionMotor=CobranzasExcelV1`.

- El JSON de `EvidenciasClasificacion` contiene `CobranzaImportResult`: identidad de archivo/drive, rutas, fecha, ImportId, filas, observaciones, comprobantes identificados y última validación/mapeo de Zoho.
- Permite filas incompletas sin inventar datos de `Facturas` o `MovimientosBancarios`.
- Actualiza el snapshot del mismo ImportId al validar o registrar; no es un historial inmutable de cada validación.
- Otro análisis genera otro ImportId. Reanalizar el mismo Excel puede producir otra entrada de importación; no existe aún una bandeja consolidada que deduplique todos los análisis.
- Se filtra por el usuario local; otro usuario no ve automáticamente esas importaciones.
- **La huella y el tamaño de la versión del Excel corresponden al JSON de filas analizadas, no a los bytes del XLSX**, porque Graph entrega celdas. Se indica en `MotivoClasificacion`. No usar esa huella como prueba de identidad binaria del archivo. Para los vouchers PDF, el registro del pago sí usa la huella de sus bytes.
- La lista actual lee todas las importaciones del usuario; requiere paginación/optimización antes de grandes volúmenes.

La pestaña «Importaciones guardadas» permite retomar cada análisis. La caché acelera la importación activa; SQL permite recuperarla. No es todavía la bandeja unificada de pendientes propuesta.

### Intentos y pagos

| Tabla | Datos utilizados |
|---|---|
| `Clientes`, `Bancos`, `CuentasBancarias`, `Facturas` | Se reutilizan o completan catálogos con datos reales |
| `MovimientosBancarios` | Movimiento bancario, operación, cuenta, importe, moneda y estado |
| `MovimientoFactura` | Relación factura/movimiento e importe aplicado |
| `RegistrosZohoBooks` | Estado de envío, clave de idempotencia, ID del pago y JSON de recuperación |
| `DocumentosRecibidos`, `VersionesArchivo`, `DocumentosBancarios` | Identidad y metadatos del PDF y asociación al movimiento |
| `Conciliaciones`, `Auditoria` | Estado y trazabilidad de los cambios |

`RespuestaApi` contiene un sobre JSON de aplicación con `Formato=CobroRegistroV1` y `Registro`; no es exclusivamente una copia cruda del JSON de Zoho. No borrarlo ni reemplazarlo con otra estructura sin migrar su lector. El ID del pago también está en `ZohoPaymentId`. El saldo local se descuenta una sola vez al conocerse el pago; un reintento del adjunto no vuelve a descontarlo.

Los archivos binarios no se guardan en SQL. El origen continúa en SharePoint y el PDF se adjunta a Zoho. La creación remota y la escritura SQL no pueden ser una única transacción distribuida: los estados intermedios y la recuperación son necesarios.

El historial específico de cobranzas consulta los últimos 30 registros del usuario. El controlador genérico [HistorialController.cs](../Controllers/HistorialController.cs) devuelve una lista construida en código; no confundir esa pantalla con el historial SQL real de cobranzas.

## 8. Qué permanece en memoria

| Información | Almacenamiento y duración | Al reiniciar |
|---|---|---|
| Tokens Microsoft Graph | Caché en memoria de Microsoft.Identity.Web | Puede requerir nueva autenticación; la cookie no restaura por sí sola el token |
| Tokens Zoho, incluido refresh token, y estado OAuth | Sesión ASP.NET respaldada por `AddDistributedMemoryCache`, inactividad 2 horas | Se pierden; reconectar Zoho |
| Sitio/bibliotecas resueltas por el explorador | Caché con expiración deslizante de 30 minutos | Se vuelven a resolver/validar |
| Importación activa de cobranzas y validación | Caché de 2 horas, con respaldo SQL desde la implementación reciente | Se puede retomar desde Importaciones guardadas |
| Confirmación de un pago | Caché de 10 minutos | Preparar otra confirmación y revisar antes el historial |
| PDF y buffers de descarga/celdas | Memoria durante la operación | Se vuelven a consultar a SharePoint |
| Análisis general de `/Documentos`, selección temporal y registro reutilizable de versiones | `InMemoryAnalysisStore`, expiración deslizante 60 minutos | Se pierden; este módulo todavía no persiste sus análisis en SQL |
| Datos de demostración | Servicios mock/memoria | No constituyen persistencia operativa |

`AddDistributedMemoryCache` no implica Redis ni persistencia compartida. La configuración activa de SharePoint y los registros SQL sí sobreviven al reinicio; los tokens no. No hay procesamiento programado/desatendido de carpetas implementado por este flujo.

## 9. Avance, comprobaciones y trabajo pendiente

### Implementado

- Inicio de sesión Microsoft y navegación real de SharePoint; configuración persistida por usuario.
- OAuth Server-based con Zoho, consulta de organizaciones y cuentas, renovación del token en sesión.
- Selección de Excel/carpeta de PDF; lectura directa de celdas Graph y alternativa XLSX en memoria.
- Asociación por nombre de comprobante, observaciones y validación contra invoices de Zoho.
- Confirmación, forma de pago, notas editables, registro de customerpayment y adjunto.
- Persistencia sobre las tablas 01/02/03, bloqueos, estados y recuperación de intentos.
- Persistencia reciente de importaciones y pestaña para retomarlas.

### Verificación realizada y límites

Se ejecutaron 30 pruebas enfocadas de importación, validación, registro y serialización de snapshots, con compilación correcta. Eso no equivale a haber ejecutado todas las pruebas SQL contra una instancia real. Existe una prueba nueva `ImportsSurviveNewStoreAndPreserveOtherFilesAndUserIsolation` en [SqlCobroJournalTests.cs](../Spagoszohobook.Tests/SqlCobroJournalTests.cs); la persistencia reciente requiere validación de integración en el entorno del siguiente desarrollador.

Las pruebas SQL usan `TempDatabaseFixture` con `(localdb)\MSSQLLocalDB`, crean una base temporal `SpagoszohobookTest_*` y aplican 01/02/03. Esa dependencia no estaba disponible en el entorno usado anteriormente para la revisión. Instalar/configurar LocalDB para esos tests o adaptar explícitamente el fixture a una instancia de pruebas; no apuntarlo a la base operativa.

Pruebas enfocadas sin el fixture SQL:

```powershell
dotnet test Spagoszohobook.Tests/Spagoszohobook.Tests.csproj --filter "FullyQualifiedName~CobranzaImportPersistenceTests|FullyQualifiedName~CobroRegistrationTests|FullyQualifiedName~SharePointCobranzasImportServiceTests|FullyQualifiedName~ZohoCobranzasTests" --nologo -p:OutputPath=bin/Verification/
```

Para comprobar manualmente la continuidad: importar un Excel, validar, reiniciar, volver a autenticarse/conectar Zoho y retomar el análisis desde Importaciones guardadas; importar otro archivo y verificar que ambos siguen disponibles. Usar una organización demo para comprobar pagos y adjuntos.

Consultas de diagnóstico, solo lectura:

```sql
SELECT TOP (30) RegistroZohoId,MovimientoId,ZohoPaymentId,EstadoEnvio,FechaEnvio
FROM dbo.RegistrosZohoBooks ORDER BY RegistroZohoId DESC;

SELECT TOP (30) ProcesamientoId,VersionArchivoId,UsuarioId,FechaInicio,VersionMotor
FROM dbo.ProcesamientosDocumento
WHERE VersionMotor=N'CobranzasExcelV1' ORDER BY ProcesamientoId DESC;
```

### Prioridades para continuar

1. Verificar las importaciones persistentes contra una base de pruebas con los tres scripts, incluidos reinicio, aislamiento entre usuarios y errores de SQL.
2. Crear bandeja consolidada Pendientes / Observados / Registrados, con filtros, paginación y detalle; hoy los pendientes se consultan por importación y los indicadores corresponden al análisis activo.
3. Distinguir claramente estado del pago y del adjunto; mantener recuperación sin duplicar.
4. Resolver reimportación del mismo archivo, cambios de contenido y concurrencia entre pestañas; conservar trazabilidad de origen y evitar sumar la misma operación de varios análisis.
5. Automatizar la obtención/configuración del RUC emisor por organización y persistir mapeos de cuenta de forma explícita.
6. Definir control de acceso si varios operadores deben ver los mismos pendientes: actualmente importaciones e historial se filtran por usuario.
7. Diseñar el reparto de una operación entre varias facturas y el tratamiento específico de detracciones antes de ampliar a proveedores.
8. Para despliegue permanente: almacenamiento protegido de credenciales/tokens, caché y claves de protección de datos adecuadas al hosting, control de roles y política de reconexión. No presentar la sesión en memoria actual como una automatización sin intervención.

Mantener el esquema existente como base del diseño. No introducir tablas de pagos paralelas ni volver a solicitar un script 04 para resolver requisitos que ya cubren las tablas actuales.

## 10. Problemas frecuentes

- **`dotnet` no reconocido:** instalar SDK .NET 10 y abrir otra terminal; comprobar PATH.
- **La DLL «no existe» en Git Bash:** compilar y usar `./bin/Debug/net10.0/Spagoszohobook.dll`.
- **AADSTS700016:** comprobar que ClientId es el de la aplicación y TenantId es el del directorio; no intercambiarlos.
- **Se lista el Excel pero devuelve 403 al descargar:** el listado no prueba permiso de contenido. El módulo ya intenta lectura de celdas Graph; revisar alcance/consentimiento, cuenta, biblioteca activa y políticas antes de añadir nuevas rutas beta o descargas manuales.
- **No ve tablas / SELECT denegado:** comprobar instancia, base, login Windows efectivo y permisos. Los subrayados de IntelliSense no equivalen a un error real de ejecución.
- **SQL no configurado:** revisar `ConnectionStrings:Spagoszohobook` en el usuario/entorno que ejecuta la aplicación y la existencia del esquema 01/02/03.
- **Usuario no activo en catálogo:** guardar/activar primero una carpeta en Configuración SharePoint con el usuario Microsoft correcto.
- **PDF no identificado:** comparar factura, cliente y fecha del Excel con el inicio del nombre del PDF; comprobar carpeta seleccionada y que solo exista una coincidencia.
- **Cuenta sin datos bancarios:** completar banco/número en Zoho o vincular la cuenta existente del catálogo local mediante `CodigoCuentaZoho`; volver a cargar/validar las cuentas.
- **Historial con pago creado y adjunto pendiente:** reintentar el adjunto; no volver a crear el pago manualmente sin revisar Zoho.

## 11. Entrega al siguiente desarrollador

Entregar el repositorio con los cambios actuales incluidos en un commit o paquete completo, esta guía, el archivo de muestra de [docs](.), la skill externa de Cowork y acceso autorizado a los entornos. Verificar `git status`: un clon solo recupera lo confirmado y publicado; no incluye cambios locales ni archivos sin seguimiento.

Transferir secretos por un canal aprobado y volver a configurarlos con User Secrets en la nueva máquina. No incorporar secretos, salidas de tokens, cookies ni archivos `secrets.json` al repositorio. Identificar expresamente qué organización/base/sitio corresponde a desarrollo antes de registrar pagos de prueba.
