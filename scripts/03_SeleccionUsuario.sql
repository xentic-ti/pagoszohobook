/* =====================================================================================
   03_SeleccionUsuario.sql
   Spagoszohobook - Carpeta activa de SharePoint por usuario (Fase 6.1)

   - Script INCREMENTAL: ejecutar DESPUES de 01 y 02, en la base SpagoszohobookDB.
   - Crea unicamente la tabla dbo.SharePointSeleccionUsuario. No modifica ninguna tabla existente
     (en particular NO toca SharePointCarpetas.Activa, que es global).
   - Re-ejecutable: si la tabla ya existe no hace nada. No contiene DROP, DELETE, TRUNCATE ni UPDATE.
   - Se detiene sin cambios si no esta conectado a SpagoszohobookDB (o a una base de pruebas
     SpagoszohobookTest_*, que usan las pruebas automatizadas) o si faltan las tablas/claves requeridas.
   - Una fila por usuario (PK = UsuarioId) => como maximo una carpeta activa por usuario.
   ===================================================================================== */

SET NOCOUNT ON;
GO

IF DB_NAME() <> N'SpagoszohobookDB' AND DB_NAME() NOT LIKE N'SpagoszohobookTest[_]%'
BEGIN
    RAISERROR(N'Conectese a la base SpagoszohobookDB antes de ejecutar este script. No se realizo ningun cambio.', 16, 1);
    SET NOEXEC ON;
END
GO

-- Tablas y claves requeridas (creadas por 01 y 02).
IF OBJECT_ID(N'dbo.Usuarios', N'U') IS NULL OR OBJECT_ID(N'dbo.SharePointCarpetas', N'U') IS NULL
   OR OBJECT_ID(N'dbo.PK_Usuarios', N'PK') IS NULL OR OBJECT_ID(N'dbo.PK_SharePointCarpetas', N'PK') IS NULL
   OR NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(N'dbo.Usuarios') AND name = N'UX_Usuarios_EntraObjectId' AND is_unique = 1)
BEGIN
    RAISERROR(N'Faltan dbo.Usuarios, dbo.SharePointCarpetas, sus claves primarias o el indice UX_Usuarios_EntraObjectId. Ejecute antes 01 y 02. No se realizo ningun cambio.', 16, 1);
    SET NOEXEC ON;
END
GO

-- Ya aplicado: no se hace nada (idempotente).
IF OBJECT_ID(N'dbo.SharePointSeleccionUsuario', N'U') IS NOT NULL
BEGIN
    PRINT N'dbo.SharePointSeleccionUsuario ya existe. No se realizo ningun cambio.';
    SET NOEXEC ON;
END
GO

CREATE TABLE [dbo].[SharePointSeleccionUsuario](
    [UsuarioId]          int NOT NULL,
    [CarpetaId]          int NOT NULL,
    [FechaActualizacion] datetime2(0) NOT NULL CONSTRAINT [DF_SharePointSeleccionUsuario_Fecha] DEFAULT (SYSUTCDATETIME()),  -- UTC
    CONSTRAINT [PK_SharePointSeleccionUsuario] PRIMARY KEY CLUSTERED ([UsuarioId]),
    CONSTRAINT [FK_SharePointSeleccionUsuario_Usuarios]  FOREIGN KEY ([UsuarioId]) REFERENCES [dbo].[Usuarios]([UsuarioId]),
    CONSTRAINT [FK_SharePointSeleccionUsuario_Carpetas]  FOREIGN KEY ([CarpetaId]) REFERENCES [dbo].[SharePointCarpetas]([CarpetaId])
);
GO

CREATE NONCLUSTERED INDEX [IX_SharePointSeleccionUsuario_Carpeta] ON [dbo].[SharePointSeleccionUsuario]([CarpetaId]);
GO

SET NOEXEC OFF;
GO
