using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Spagoszohobook.Data;

namespace Spagoszohobook.Services.Configuration;

/// <summary>Datos ya validados contra Graph que se pueden persistir. Nunca contiene tokens ni secretos.</summary>
public sealed record SharePointConfigurationToSave(
    string SiteUrl, string SiteName, string GraphSiteId,
    string DriveId, string LibraryName,
    string FolderItemId, string FolderName, string RelativePath);

public sealed record SavedSharePointConfiguration(
    int CarpetaId, string SiteName, string SiteUrl, string LibraryName, string DriveId,
    string FolderName, string RelativePath, string? FolderItemId, DateTime SavedAt);

public enum SaveStatus { Created, AlreadyExists, Rejected, DatabaseError }

public sealed record SaveResult(SaveStatus Status, string Message, SavedSharePointConfiguration? Configuration = null)
{
    /// <summary>True solo cuando la operación SQL terminó y la fila existe en la base.</summary>
    public bool IsPersisted => Status is SaveStatus.Created or SaveStatus.AlreadyExists;
}

public sealed record ListResult(bool Succeeded, IReadOnlyList<SavedSharePointConfiguration> Items, string Message);

/// <summary>Identidad del usuario autenticado, tomada de los claims de Entra ID en el servidor (nunca del cliente).</summary>
public sealed record UserIdentity(Guid ObjectId, string Name, string Email);

public sealed record ActiveSelection(SavedSharePointConfiguration Configuration, DateTime UpdatedAtUtc);

public sealed record ActiveLookup(bool Succeeded, ActiveSelection? Selection, string Message);

public sealed record OperationResult(bool Succeeded, string Message);

public interface ISharePointConfigurationStore
{
    /// <summary>Fija la carpeta activa del usuario (lo da de alta en Usuarios si no existe). Inserta o actualiza SU fila.</summary>
    Task<OperationResult> SetActiveAsync(UserIdentity user, int carpetaId, CancellationToken cancellationToken);
    /// <summary>Carpeta activa guardada del usuario con ese Object ID, o ninguna.</summary>
    Task<ActiveLookup> GetActiveAsync(Guid objectId, CancellationToken cancellationToken);

    Task<SaveResult> SaveAsync(SharePointConfigurationToSave config, CancellationToken cancellationToken);
    Task<ListResult> ListAsync(CancellationToken cancellationToken);
    Task<SavedSharePointConfiguration?> GetAsync(int carpetaId, CancellationToken cancellationToken);
}

/// <summary>
/// Persistencia en SQL Server sobre SharePointSitios / SharePointBibliotecas / SharePointCarpetas.
/// Es un alta idempotente (obtener o crear) apoyada en las restricciones UNIQUE existentes; no actualiza ni borra filas.
/// LIMITACIÓN DE ESQUEMA: no existe columna de "carpeta activa por usuario" ni vínculo usuario-configuración fiable;
/// por eso UsuarioCreacionId se deja nulo y la selección activa no se guarda en SQL (ver informe de la fase).
/// </summary>
public sealed class SqlSharePointConfigurationStore(
    SpagoszohobookDbContext db, ILogger<SqlSharePointConfigurationStore> logger, TimeProvider? clock = null) : ISharePointConfigurationStore
{
    /// <summary>Rol por defecto de los usuarios creados automáticamente. No es administrativo.</summary>
    public const string DefaultRole = "Usuario";
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    private const string GenericDbError = "No se pudo completar la operación en la base de datos. No se guardó nada.";

    public async Task<SaveResult> SaveAsync(SharePointConfigurationToSave c, CancellationToken ct)
    {
        var invalid = Validate(c);
        if (invalid is not null) return new(SaveStatus.Rejected, invalid);

        try
        {
            // Dos intentos: el segundo cubre la carrera en la que otra petición inserta la misma fila entre la consulta y el alta.
            for (var attempt = 0; ; attempt++)
            {
                db.ChangeTracker.Clear();
                try { return await TrySaveAsync(c, ct); }
                catch (DbUpdateException ex) when (attempt == 0 && IsUniqueViolation(ex)) { }
            }
        }
        catch (Exception ex) when (ex is DbUpdateException or SqlException or InvalidOperationException)
        {
            logger.LogError(ex, "Error SQL al guardar la configuración de SharePoint.");
            return new(SaveStatus.DatabaseError, GenericDbError);
        }
    }

    private async Task<SaveResult> TrySaveAsync(SharePointConfigurationToSave c, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var created = false;

        var site = await db.Sitios.FirstOrDefaultAsync(x => x.UrlSitio == c.SiteUrl, ct);
        if (site is null)
        {
            site = new SharePointSitio { Nombre = c.SiteName, UrlSitio = c.SiteUrl, GraphSiteId = c.GraphSiteId };
            db.Sitios.Add(site);
            await db.SaveChangesAsync(ct);
            created = true;
        }
        else if (!site.Activo) return new(SaveStatus.Rejected, "El sitio existe pero está desactivado en la base de datos.");

        var library = await db.Bibliotecas.FirstOrDefaultAsync(x => x.SitioId == site.SitioId && x.GraphDriveId == c.DriveId, ct);
        if (library is null)
        {
            library = new SharePointBiblioteca { SitioId = site.SitioId, Nombre = c.LibraryName, GraphDriveId = c.DriveId };
            db.Bibliotecas.Add(library);
            await db.SaveChangesAsync(ct);
            created = true;
        }
        else if (!library.Activa) return new(SaveStatus.Rejected, "La biblioteca existe pero está desactivada en la base de datos.");

        var folder = await db.Carpetas.FirstOrDefaultAsync(x => x.BibliotecaId == library.BibliotecaId && x.RutaRelativa == c.RelativePath, ct);
        if (folder is null)
        {
            folder = new SharePointCarpeta
            {
                BibliotecaId = library.BibliotecaId, Nombre = c.FolderName, RutaRelativa = c.RelativePath, GraphItemId = c.FolderItemId
            };
            db.Carpetas.Add(folder);
            await db.SaveChangesAsync(ct);
            created = true;
        }
        else if (!folder.Activa) return new(SaveStatus.Rejected, "La carpeta existe pero está desactivada en la base de datos.");

        await tx.CommitAsync(ct);
        // Relee lo realmente guardado (incluida la fecha asignada por SQL Server).
        var saved = await GetAsync(folder.CarpetaId, ct);
        return saved is null
            ? new(SaveStatus.DatabaseError, GenericDbError)
            : new(created ? SaveStatus.Created : SaveStatus.AlreadyExists,
                created ? "Configuración guardada en la base de datos." : "Esta configuración ya estaba guardada.", saved);
    }

    public async Task<OperationResult> SetActiveAsync(UserIdentity user, int carpetaId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(user.Email) || user.Email.Length > 255)
            return new(false, "No se pudo identificar el correo del usuario autenticado.");
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                db.ChangeTracker.Clear();
                try { return await TrySetActiveAsync(user, carpetaId, ct); }
                catch (DbUpdateException ex) when (attempt == 0 && IsUniqueViolation(ex)) { }   // carrera: otra petición creó la fila
            }
        }
        catch (Exception ex) when (ex is DbUpdateException or SqlException or InvalidOperationException)
        {
            logger.LogError(ex, "Error SQL al guardar la carpeta activa.");
            return new(false, GenericDbError);
        }
    }

    private async Task<OperationResult> TrySetActiveAsync(UserIdentity user, int carpetaId, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        if (!await db.Carpetas.AnyAsync(x => x.CarpetaId == carpetaId && x.Activa && x.Biblioteca.Activa && x.Biblioteca.Sitio.Activo, ct))
            return new(false, "La carpeta indicada no existe o no está activa.");

        // El usuario se identifica por EntraObjectId; el correo solo rellena la columna obligatoria al crearlo.
        var local = await db.Usuarios.FirstOrDefaultAsync(x => x.EntraObjectId == user.ObjectId, ct);
        if (local is null)
        {
            // Una sola consulta: si otra petición acaba de crear a este mismo usuario, no se confunde con un correo ajeno.
            var byEmail = await db.Usuarios.AsNoTracking().Where(x => x.Correo == user.Email)
                .Select(x => new { x.EntraObjectId }).FirstOrDefaultAsync(ct);
            var emailTaken = byEmail is not null;
            var sameEmail = byEmail?.EntraObjectId;
            if (emailTaken && sameEmail != user.ObjectId)
                return new(false, "Ya existe un usuario local con ese correo que no está vinculado a tu cuenta de Entra ID. Solicita a un administrador que lo revise.");
            if (emailTaken) local = await db.Usuarios.FirstAsync(x => x.EntraObjectId == user.ObjectId, ct);   // otra petición lo acaba de crear
            else {
            var name = string.IsNullOrWhiteSpace(user.Name) ? user.Email : user.Name;
            local = new Usuario
            {
                Nombre = name.Length > 150 ? name[..150] : name, Correo = user.Email, Rol = DefaultRole,
                Activo = true, EntraObjectId = user.ObjectId
            };
            db.Usuarios.Add(local);
            await db.SaveChangesAsync(ct);
            }
        }
        else if (!local.Activo) return new(false, "Tu usuario está desactivado en la base de datos.");

        var now = _clock.GetUtcNow().UtcDateTime;
        // Solo se toca la fila del propio usuario (clave primaria = UsuarioId).
        var updated = await db.Selecciones.Where(x => x.UsuarioId == local.UsuarioId)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.CarpetaId, carpetaId).SetProperty(x => x.FechaActualizacion, now), ct);
        if (updated == 0)
        {
            db.Selecciones.Add(new SharePointSeleccionUsuario { UsuarioId = local.UsuarioId, CarpetaId = carpetaId, FechaActualizacion = now });
            await db.SaveChangesAsync(ct);
        }
        await tx.CommitAsync(ct);
        return new(true, "Carpeta activa guardada.");
    }

    public async Task<ActiveLookup> GetActiveAsync(Guid objectId, CancellationToken ct)
    {
        try
        {
            var row = await (from u in db.Usuarios.AsNoTracking()
                             where u.EntraObjectId == objectId
                             join sel in db.Selecciones.AsNoTracking() on u.UsuarioId equals sel.UsuarioId
                             where u.Activo
                             select new { sel.CarpetaId, sel.FechaActualizacion }).FirstOrDefaultAsync(ct);
            if (row is null) return new(true, null, "");
            var config = await GetAsync(row.CarpetaId, ct);
            return config is null
                ? new(true, null, "")   // carpeta desactivada o eliminada: no hay carpeta activa utilizable
                : new(true, new ActiveSelection(config, DateTime.SpecifyKind(row.FechaActualizacion, DateTimeKind.Utc)), "");
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            logger.LogError(ex, "Error SQL al consultar la carpeta activa.");
            return new(false, null, "No se pudo consultar la carpeta activa.");
        }
    }

    public async Task<ListResult> ListAsync(CancellationToken ct)
    {
        try
        {
            var items = await Query(null).ToListAsync(ct);
            return new(true, items, "");
        }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            logger.LogError(ex, "Error SQL al consultar las configuraciones de SharePoint.");
            return new(false, [], "No se pudieron consultar las configuraciones guardadas.");
        }
    }

    public async Task<SavedSharePointConfiguration?> GetAsync(int carpetaId, CancellationToken ct)
    {
        try { return await Query(carpetaId).FirstOrDefaultAsync(ct); }
        catch (Exception ex) when (ex is SqlException or InvalidOperationException)
        {
            logger.LogError(ex, "Error SQL al leer una configuración de SharePoint.");
            return null;
        }
    }

    // Filtros y orden se aplican sobre las entidades (antes de proyectar) para que EF los traduzca a SQL.
    private IQueryable<SavedSharePointConfiguration> Query(int? carpetaId) =>
        from f in db.Carpetas.AsNoTracking()
        join l in db.Bibliotecas.AsNoTracking() on f.BibliotecaId equals l.BibliotecaId
        join s in db.Sitios.AsNoTracking() on l.SitioId equals s.SitioId
        where f.Activa && l.Activa && s.Activo && (carpetaId == null || f.CarpetaId == carpetaId)
        orderby f.FechaCreacion descending, f.CarpetaId
        select new SavedSharePointConfiguration(
            f.CarpetaId, s.Nombre, s.UrlSitio, l.Nombre, l.GraphDriveId, f.Nombre, f.RutaRelativa, f.GraphItemId, f.FechaCreacion);

    // Los límites reflejan las columnas reales; se validan antes para no depender de errores de truncamiento de SQL.
    internal static string? Validate(SharePointConfigurationToSave c)
    {
        static bool Bad(string? v, int max) => string.IsNullOrWhiteSpace(v) || v.Length > max;
        if (Bad(c.SiteUrl, 500)) return "La URL del sitio está vacía o supera 500 caracteres.";
        if (Bad(c.SiteName, 200)) return "El nombre del sitio está vacío o supera 200 caracteres.";
        if (Bad(c.GraphSiteId, 200)) return "El identificador del sitio está vacío o supera 200 caracteres.";
        if (Bad(c.DriveId, 200)) return "El identificador de la biblioteca está vacío o supera 200 caracteres.";
        if (Bad(c.LibraryName, 200)) return "El nombre de la biblioteca está vacío o supera 200 caracteres.";
        if (Bad(c.FolderItemId, 200)) return "El identificador de la carpeta está vacío o supera 200 caracteres.";
        if (Bad(c.FolderName, 255)) return "El nombre de la carpeta está vacío o supera 255 caracteres.";
        if (Bad(c.RelativePath, 800)) return "La ruta de la carpeta está vacía o supera 800 caracteres.";
        return null;
    }

    private static bool IsUniqueViolation(DbUpdateException ex) =>
        ex.InnerException is SqlException { Number: 2601 or 2627 };
}

/// <summary>Se registra cuando no hay cadena de conexión: la aplicación sigue funcionando sin persistencia.</summary>
public sealed class UnavailableSharePointConfigurationStore : ISharePointConfigurationStore
{
    private const string Msg = "La base de datos no está configurada (ConnectionStrings:Spagoszohobook).";
    public Task<SaveResult> SaveAsync(SharePointConfigurationToSave config, CancellationToken ct) =>
        Task.FromResult(new SaveResult(SaveStatus.DatabaseError, Msg));
    public Task<ListResult> ListAsync(CancellationToken ct) => Task.FromResult(new ListResult(false, [], Msg));
    public Task<OperationResult> SetActiveAsync(UserIdentity user, int carpetaId, CancellationToken ct) =>
        Task.FromResult(new OperationResult(false, Msg));
    public Task<ActiveLookup> GetActiveAsync(Guid objectId, CancellationToken ct) =>
        Task.FromResult(new ActiveLookup(false, null, Msg));
    public Task<SavedSharePointConfiguration?> GetAsync(int carpetaId, CancellationToken ct) =>
        Task.FromResult<SavedSharePointConfiguration?>(null);
}
