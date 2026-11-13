# Explorador de SharePoint: preparación para Microsoft Graph

Esta fase usa exclusivamente `MockSharePointExplorerService`. `GraphSharePointExplorerService` no recibe `HttpClient` ni proveedor de tokens, por lo que no puede realizar solicitudes externas.

## Operaciones previstas

Todas las solicitudes usarán una dirección base fija `https://graph.microsoft.com/v1.0/`. El servidor no aceptará endpoints completos proporcionados por el usuario.

1. Resolver un sitio validado: `GET /sites/{host}:/{server-relative-path}`.
2. Enumerar bibliotecas: `GET /sites/{siteId}/drives`.
3. Consultar la raíz: `GET /drives/{driveId}/root/children`.
4. Navegar por una carpeta: `GET /drives/{driveId}/items/{itemId}/children`.
5. Leer metadatos: `GET /drives/{driveId}/items/{itemId}?$select=id,name,size,lastModifiedDateTime,webUrl,parentReference`.
6. Descargar posteriormente: `GET /drives/{driveId}/items/{itemId}/content`.

Los IDs de sitio, drive e item se conservarán como cadenas opacas. Cada segmento se codificará con `Uri.EscapeDataString`; no se concatenarán rutas o URLs arbitrarias recibidas desde la interfaz.

## Paginación y errores

- Seguir `@odata.nextLink` hasta completar la enumeración, validando que mantenga HTTPS y el host de Microsoft Graph.
- Propagar `CancellationToken` durante adquisición de identidad, envío, lectura y deserialización.
- Tratar `401` como identidad ausente o no válida, `403` como permisos insuficientes, `404` como recurso inexistente y `429` como limitación temporal.
- Respetar `Retry-After` y limitar reintentos de `429` y errores `5xx` transitorios.

## Pendiente

La adquisición app-only, los permisos de aplicación, el cliente HTTP real y las descargas quedan fuera de esta fase. Ningún estado simulado debe interpretarse como una conexión o sincronización real.
