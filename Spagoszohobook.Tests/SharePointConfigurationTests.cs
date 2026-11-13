using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.RegularExpressions;
using Spagoszohobook.Data;
using Spagoszohobook.Models;
using Spagoszohobook.Services;
using Spagoszohobook.Services.Configuration;
using Spagoszohobook.Services.Documents;

namespace Spagoszohobook.Tests;

/// <summary>
/// Base TEMPORAL y aislada en LocalDB: se crea con los scripts 01 y 02 reales, se usa y se elimina al terminar.
/// Nunca toca SpagoszohobookDB (la base principal): el nombre lleva un prefijo propio y se comprueba antes de borrar.
/// </summary>
public sealed class TempDatabaseFixture : IAsyncLifetime
{
    private const string Prefix = "SpagoszohobookTest_";
    private const string MasterConnection = @"Server=(localdb)\MSSQLLocalDB;Database=master;Trusted_Connection=True;TrustServerCertificate=True;";
    public string DatabaseName { get; } = Prefix + Guid.NewGuid().ToString("N")[..12];
    public string ConnectionString => $@"Server=(localdb)\MSSQLLocalDB;Database={DatabaseName};Trusted_Connection=True;TrustServerCertificate=True;";

    public async Task InitializeAsync()
    {
        await using (var master = new SqlConnection(MasterConnection))
        {
            await master.OpenAsync();
            await ExecAsync(master, $"CREATE DATABASE [{DatabaseName}]");
        }
        foreach (var script in new[] { "01_Esquema_Propuesto.sql", "02_Restricciones_Indices.sql", "03_SeleccionUsuario.sql" })
        {
            var text = await File.ReadAllTextAsync(FindScript(script));
            await using var conn = new SqlConnection(ConnectionString);   // una conexión por script (SET NOEXEC/SET de sesión)
            await conn.OpenAsync();
            foreach (var batch in Regex.Split(text, @"(?im)^\s*GO\s*$").Where(b => b.Trim().Length > 0))
                await ExecAsync(conn, batch);
        }
    }

    public DbContextOptions<SpagoszohobookDbContext> Options() =>
        new DbContextOptionsBuilder<SpagoszohobookDbContext>().UseSqlServer(ConnectionString).Options;

    public async Task DisposeAsync()
    {
        if (!DatabaseName.StartsWith(Prefix, StringComparison.Ordinal)) return;   // salvaguarda: solo bases de prueba
        SqlConnection.ClearAllPools();
        await using var master = new SqlConnection(MasterConnection);
        await master.OpenAsync();
        await ExecAsync(master,
            $"IF DB_ID(N'{DatabaseName}') IS NOT NULL BEGIN ALTER DATABASE [{DatabaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{DatabaseName}]; END");
    }

    private static async Task ExecAsync(SqlConnection conn, string sql)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 120;
        await cmd.ExecuteNonQueryAsync();
    }

    // Se parte de la ruta de este archivo fuente (no de la carpeta de salida, que puede estar fuera del repositorio).
    public static string ScriptPath(string name, [System.Runtime.CompilerServices.CallerFilePath] string? thisFile = null) => FindScript(name, thisFile);

    private static string FindScript(string name, [System.Runtime.CompilerServices.CallerFilePath] string? thisFile = null)
    {
        for (var dir = new DirectoryInfo(Path.GetDirectoryName(thisFile) ?? AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "scripts", name);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"No se encontró scripts/{name}.");
    }
}

public class SqlSharePointConfigurationStoreTests(TempDatabaseFixture fixture) : IClassFixture<TempDatabaseFixture>
{
    private SqlSharePointConfigurationStore NewStore() =>
        new(new SpagoszohobookDbContext(fixture.Options()), NullLogger<SqlSharePointConfigurationStore>.Instance);

    private static SharePointConfigurationToSave Config(string? url = null, string drive = "b!drive1", string path = "/Facturas/2026") =>
        new(url ?? $"https://contoso.sharepoint.com/sites/{Guid.NewGuid():N}", "Finanzas", "contoso.sharepoint.com,aaa,bbb",
            drive, "Documentos", "01ITEM" + Guid.NewGuid().ToString("N")[..8], path.Split('/').Last(), path);

    [Fact]
    public async Task Connects_and_queries_the_database()
    {
        var result = await NewStore().ListAsync(default);
        Assert.True(result.Succeeded);
    }

    [Fact]
    public async Task Save_persists_site_library_and_folder_and_confirms_only_after_sql_success()
    {
        var config = Config();
        var result = await NewStore().SaveAsync(config, default);

        Assert.Equal(SaveStatus.Created, result.Status);
        Assert.True(result.IsPersisted);
        Assert.Equal(config.RelativePath, result.Configuration!.RelativePath);
        Assert.True(result.Configuration.SavedAt > DateTime.UtcNow.AddDays(-2));   // fecha asignada por SQL Server

        await using var db = new SpagoszohobookDbContext(fixture.Options());
        Assert.Equal(1, await db.Sitios.CountAsync(x => x.UrlSitio == config.SiteUrl));
    }

    [Fact]
    public async Task Saved_configuration_is_recovered_by_a_brand_new_service_instance()
    {
        var config = Config();
        await NewStore().SaveAsync(config, default);

        var fresh = NewStore();   // nuevo DbContext y nuevo store: simula reiniciar la aplicación
        var list = await fresh.ListAsync(default);
        var item = Assert.Single(list.Items, x => x.SiteUrl == config.SiteUrl);
        Assert.Equal(config.DriveId, item.DriveId);
        Assert.Equal(config.FolderItemId, item.FolderItemId);
        Assert.NotNull(await fresh.GetAsync(item.CarpetaId, default));
    }

    [Fact]
    public async Task Saving_twice_does_not_duplicate_rows()
    {
        var config = Config();
        var first = await NewStore().SaveAsync(config, default);
        var second = await NewStore().SaveAsync(config, default);

        Assert.Equal(SaveStatus.Created, first.Status);
        Assert.Equal(SaveStatus.AlreadyExists, second.Status);
        Assert.Equal(first.Configuration!.CarpetaId, second.Configuration!.CarpetaId);
        await using var db = new SpagoszohobookDbContext(fixture.Options());
        Assert.Equal(1, await db.Sitios.CountAsync(x => x.UrlSitio == config.SiteUrl));
        Assert.Equal(1, await db.Carpetas.CountAsync(x => x.Biblioteca.Sitio.UrlSitio == config.SiteUrl));
    }

    [Fact]
    public async Task Concurrent_identical_saves_end_with_exactly_one_row_per_table()
    {
        var config = Config();
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => NewStore().SaveAsync(config, default)));

        Assert.All(results, r => Assert.True(r.IsPersisted, r.Message));
        await using var db = new SpagoszohobookDbContext(fixture.Options());
        Assert.Equal(1, await db.Sitios.CountAsync(x => x.UrlSitio == config.SiteUrl));
        Assert.Equal(1, await db.Bibliotecas.CountAsync(x => x.Sitio.UrlSitio == config.SiteUrl));
        Assert.Equal(1, await db.Carpetas.CountAsync(x => x.Biblioteca.Sitio.UrlSitio == config.SiteUrl));
    }

    [Fact]
    public async Task Second_folder_in_same_library_reuses_site_and_library()
    {
        var a = Config(path: "/Facturas/2026");
        var b = a with { FolderItemId = "01OTHER", FolderName = "Pagos", RelativePath = "/Pagos" };
        await NewStore().SaveAsync(a, default);
        var result = await NewStore().SaveAsync(b, default);

        Assert.Equal(SaveStatus.Created, result.Status);
        await using var db = new SpagoszohobookDbContext(fixture.Options());
        Assert.Equal(1, await db.Bibliotecas.CountAsync(x => x.Sitio.UrlSitio == a.SiteUrl));
        Assert.Equal(2, await db.Carpetas.CountAsync(x => x.Biblioteca.Sitio.UrlSitio == a.SiteUrl));
    }

    [Theory]
    [InlineData("", "b!d", "/x")]
    [InlineData("01A", "", "/x")]
    [InlineData("01A", "b!d", "")]
    public async Task Missing_identifiers_are_rejected_before_touching_sql(string folderId, string drive, string path)
    {
        var result = await NewStore().SaveAsync(Config(drive: drive, path: path) with { FolderItemId = folderId }, default);
        Assert.Equal(SaveStatus.Rejected, result.Status);
    }

    [Fact]
    public async Task Values_longer_than_the_column_limits_are_rejected()
    {
        var result = await NewStore().SaveAsync(Config(path: "/" + new string('a', 900)) with { FolderName = "Larga" }, default);
        Assert.Equal(SaveStatus.Rejected, result.Status);
        Assert.Contains("800", result.Message);
    }

    [Fact]
    public async Task Sql_errors_return_a_generic_message_without_connection_details()
    {
        var bad = new DbContextOptionsBuilder<SpagoszohobookDbContext>().UseSqlServer(
            @"Server=(localdb)\MSSQLLocalDB;Database=SpagoszohobookTest_NoExiste;Trusted_Connection=True;TrustServerCertificate=True;Connect Timeout=5;").Options;
        var store = new SqlSharePointConfigurationStore(new SpagoszohobookDbContext(bad), NullLogger<SqlSharePointConfigurationStore>.Instance);

        var save = await store.SaveAsync(Config(), default);
        var list = await store.ListAsync(default);

        Assert.Equal(SaveStatus.DatabaseError, save.Status);
        Assert.False(save.IsPersisted);
        Assert.False(list.Succeeded);
        Assert.DoesNotContain("localdb", save.Message + list.Message, StringComparison.OrdinalIgnoreCase);
    }

    private static UserIdentity NewUser(string? email = null) =>
        new(Guid.NewGuid(), "Usuario Prueba", email ?? $"{Guid.NewGuid():N}@contoso.com");

    private async Task<int> NewFolderAsync(string path = "/Facturas/2026")
    {
        var r = await NewStore().SaveAsync(Config(path: path), default);
        return r.Configuration!.CarpetaId;
    }

    [Fact]
    public async Task New_user_is_registered_once_with_a_non_admin_role_and_their_entra_oid()
    {
        var user = NewUser();
        var set = await NewStore().SetActiveAsync(user, await NewFolderAsync(), default);

        Assert.True(set.Succeeded, set.Message);
        await using var db = new SpagoszohobookDbContext(fixture.Options());
        var row = await db.Usuarios.SingleAsync(x => x.EntraObjectId == user.ObjectId);
        Assert.Equal(user.Email, row.Correo);
        Assert.Equal(SqlSharePointConfigurationStore.DefaultRole, row.Rol);
        Assert.DoesNotContain("admin", row.Rol, StringComparison.OrdinalIgnoreCase);
        Assert.True(row.Activo);
    }

    [Fact]
    public async Task Existing_user_is_reused_even_if_the_email_claim_changed()
    {
        var user = NewUser();
        await NewStore().SetActiveAsync(user, await NewFolderAsync(), default);
        var renamed = user with { Email = "otro-" + user.Email };
        var again = await NewStore().SetActiveAsync(renamed, await NewFolderAsync("/Pagos"), default);

        Assert.True(again.Succeeded, again.Message);
        await using var db = new SpagoszohobookDbContext(fixture.Options());
        Assert.Equal(1, await db.Usuarios.CountAsync(x => x.EntraObjectId == user.ObjectId));
        var localId = (await db.Usuarios.SingleAsync(x => x.EntraObjectId == user.ObjectId)).UsuarioId;
        Assert.Equal(1, await db.Selecciones.CountAsync(x => x.UsuarioId == localId));
    }

    [Fact]
    public async Task An_unlinked_local_user_with_the_same_email_is_not_taken_over()
    {
        var email = $"{Guid.NewGuid():N}@contoso.com";
        await using (var db = new SpagoszohobookDbContext(fixture.Options()))
        {
            db.Usuarios.Add(new Usuario { Nombre = "Preexistente", Correo = email, Rol = "Contabilidad", EntraObjectId = null });
            await db.SaveChangesAsync();
        }
        var result = await NewStore().SetActiveAsync(new UserIdentity(Guid.NewGuid(), "Intruso", email), await NewFolderAsync(), default);

        Assert.False(result.Succeeded);
        await using var check = new SpagoszohobookDbContext(fixture.Options());
        Assert.Null((await check.Usuarios.SingleAsync(x => x.Correo == email)).EntraObjectId);
    }

    [Fact]
    public async Task Changing_the_active_folder_replaces_it_and_keeps_a_single_row_per_user()
    {
        var user = NewUser();
        var a = await NewFolderAsync("/A");
        var b = await NewFolderAsync("/B");
        await NewStore().SetActiveAsync(user, a, default);
        await NewStore().SetActiveAsync(user, b, default);

        var active = await NewStore().GetActiveAsync(user.ObjectId, default);
        Assert.Equal(b, active.Selection!.Configuration.CarpetaId);
        await using var db = new SpagoszohobookDbContext(fixture.Options());
        var userId = (await db.Usuarios.SingleAsync(x => x.EntraObjectId == user.ObjectId)).UsuarioId;
        Assert.Equal(1, await db.Selecciones.CountAsync(x => x.UsuarioId == userId));
    }

    [Fact]
    public async Task Active_folder_survives_a_restart_and_the_timestamp_is_utc()
    {
        var user = NewUser();
        var folder = await NewFolderAsync();
        var before = DateTime.UtcNow.AddSeconds(-5);
        await NewStore().SetActiveAsync(user, folder, default);

        var fresh = await NewStore().GetActiveAsync(user.ObjectId, default);   // contexto nuevo = aplicación reiniciada
        Assert.True(fresh.Succeeded);
        Assert.Equal(folder, fresh.Selection!.Configuration.CarpetaId);
        Assert.Equal(DateTimeKind.Utc, fresh.Selection.UpdatedAtUtc.Kind);
        Assert.InRange(fresh.Selection.UpdatedAtUtc, before, DateTime.UtcNow.AddSeconds(5));
    }

    [Fact]
    public async Task Users_are_isolated_from_each_other()
    {
        var u1 = NewUser(); var u2 = NewUser();
        var f1 = await NewFolderAsync("/U1"); var f2 = await NewFolderAsync("/U2");
        await NewStore().SetActiveAsync(u1, f1, default);
        await NewStore().SetActiveAsync(u2, f2, default);
        await NewStore().SetActiveAsync(u1, f2, default);   // u1 cambia: u2 no se ve afectado

        Assert.Equal(f2, (await NewStore().GetActiveAsync(u1.ObjectId, default)).Selection!.Configuration.CarpetaId);
        Assert.Equal(f2, (await NewStore().GetActiveAsync(u2.ObjectId, default)).Selection!.Configuration.CarpetaId);
        await NewStore().SetActiveAsync(u2, f1, default);
        Assert.Equal(f2, (await NewStore().GetActiveAsync(u1.ObjectId, default)).Selection!.Configuration.CarpetaId);
        Assert.Null((await NewStore().GetActiveAsync(Guid.NewGuid(), default)).Selection);   // desconocido: nada
    }

    [Fact]
    public async Task Concurrent_activations_for_a_new_user_create_one_user_and_one_selection()
    {
        var user = NewUser();
        var folder = await NewFolderAsync();
        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => NewStore().SetActiveAsync(user, folder, default)));

        Assert.All(results, r => Assert.True(r.Succeeded, r.Message));
        await using var db = new SpagoszohobookDbContext(fixture.Options());
        var users = await db.Usuarios.Where(x => x.EntraObjectId == user.ObjectId).ToListAsync();
        Assert.Single(users);
        Assert.Equal(1, await db.Selecciones.CountAsync(x => x.UsuarioId == users[0].UsuarioId));
    }

    [Fact]
    public async Task Unknown_or_missing_folders_cannot_be_activated()
    {
        var result = await NewStore().SetActiveAsync(NewUser(), 2_000_000_000, default);
        Assert.False(result.Succeeded);
        Assert.False((await NewStore().SetActiveAsync(NewUser(email: ""), await NewFolderAsync(), default)).Succeeded);
    }

    [Fact]
    public async Task The_incremental_script_is_idempotent_and_refuses_the_wrong_database()
    {
        var script = await File.ReadAllTextAsync(TempDatabaseFixture.ScriptPath("03_SeleccionUsuario.sql"));
        Assert.DoesNotMatch(@"(?im)^\s*(DROP|DELETE|TRUNCATE|UPDATE|INSERT)\b", script);

        // Segunda ejecución sobre la base de pruebas: no falla ni duplica objetos.
        await using (var conn = new SqlConnection(fixture.ConnectionString))
        {
            await conn.OpenAsync();
            foreach (var batch in Regex.Split(script, @"(?im)^\s*GO\s*$").Where(b => b.Trim().Length > 0))
            {
                await using var cmd = conn.CreateCommand(); cmd.CommandText = batch; await cmd.ExecuteNonQueryAsync();
            }
        }
        await using var check = new SqlConnection(fixture.ConnectionString);
        await check.OpenAsync();
        await using var count = check.CreateCommand();
        count.CommandText = "SELECT COUNT(*) FROM sys.tables WHERE name = 'SharePointSeleccionUsuario'";
        Assert.Equal(1, (int)(await count.ExecuteScalarAsync())!);
        count.CommandText = "SELECT COUNT(*) FROM sys.tables";
        Assert.Equal(29, (int)(await count.ExecuteScalarAsync())!);   // 28 existentes + 1

        // En una base cualquiera (aquí master) el script debe abortar sin crear nada.
        await using var master = new SqlConnection(@"Server=(localdb)\MSSQLLocalDB;Database=master;Trusted_Connection=True;TrustServerCertificate=True;");
        await master.OpenAsync();
        var failed = false;
        try
        {
            foreach (var batch in Regex.Split(script, @"(?im)^\s*GO\s*$").Where(b => b.Trim().Length > 0))
            {
                await using var cmd = master.CreateCommand(); cmd.CommandText = batch; await cmd.ExecuteNonQueryAsync();
            }
        }
        catch (SqlException) { failed = true; }
        Assert.True(failed);
        master.Close();   // la sesión quedó con NOEXEC ON por el aborto del script: se consulta con una conexión nueva
        SqlConnection.ClearAllPools();
        await using var fresh = new SqlConnection(@"Server=(localdb)\MSSQLLocalDB;Database=master;Trusted_Connection=True;TrustServerCertificate=True;");
        await fresh.OpenAsync();
        await using var probe = fresh.CreateCommand();
        probe.CommandText = "SELECT COUNT(*) FROM sys.tables WHERE name = 'SharePointSeleccionUsuario'";
        Assert.Equal(0, (int)(await probe.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Main_database_is_never_the_one_under_test()
    {
        Assert.StartsWith("SpagoszohobookTest_", fixture.DatabaseName);
        await using var db = new SpagoszohobookDbContext(fixture.Options());
        Assert.NotEqual("spagoszohobookdb", db.Database.GetDbConnection().Database.ToLowerInvariant());
    }
}

public class SharePointConfigurationServiceTests
{
    private const string Site = "https://contoso.sharepoint.com/sites/finanzas";
    private static readonly SharePointSiteModel SiteModel = new("contoso.sharepoint.com,1,2", "Finanzas", Site);

    private sealed class FakeStore : ISharePointConfigurationStore
    {
        public List<SharePointConfigurationToSave> Saved { get; } = [];
        public SavedSharePointConfiguration? ToReturn { get; set; }
        public List<(UserIdentity User, int CarpetaId)> Activations { get; } = [];
        public ActiveSelection? Active { get; set; }
        public Task<OperationResult> SetActiveAsync(UserIdentity user, int carpetaId, CancellationToken ct)
        {
            Activations.Add((user, carpetaId));
            return Task.FromResult(new OperationResult(true, "ok"));
        }
        public Task<ActiveLookup> GetActiveAsync(Guid oid, CancellationToken ct) => Task.FromResult(new ActiveLookup(true, Active, ""));
        public Task<SaveResult> SaveAsync(SharePointConfigurationToSave c, CancellationToken ct)
        {
            Saved.Add(c);
            return Task.FromResult(new SaveResult(SaveStatus.Created, "ok"));
        }
        public Task<ListResult> ListAsync(CancellationToken ct) => Task.FromResult(new ListResult(true, [], ""));
        public Task<SavedSharePointConfiguration?> GetAsync(int id, CancellationToken ct) => Task.FromResult(ToReturn);
    }

    private static readonly Guid Oid1 = Guid.Parse("11111111-aaaa-4aaa-8aaa-111111111111");

    private sealed class FakeUser(string? key) : IUserContext
    {
        public bool IsAuthenticated => key is not null;
        public string? UserKey => key;
        public string? DisplayName => "Usuario Uno";
        public string? Email => "uno@contoso.com";
    }

    private sealed class FakeExplorer : ISharePointExplorerService
    {
        public string[] Drives { get; set; } = ["drive-1"];
        public bool FolderOk { get; set; } = true;
        public bool ResolveOk { get; set; } = true;
        public SharePointSiteModel? Selected { get; set; } = SiteModel;
        public Task<SharePointExplorerResult<SharePointSiteModel>> ResolveSiteAsync(string url, CancellationToken ct) =>
            Task.FromResult(ResolveOk ? SharePointExplorerResult<SharePointSiteModel>.Success(SiteModel)
                : SharePointExplorerResult<SharePointSiteModel>.Failure(SharePointExplorerStatus.Forbidden, "Sin acceso."));
        public SharePointSiteModel? GetSelectedSite() => Selected;
        public Task<SharePointExplorerResult<IReadOnlyList<SharePointLibraryModel>>> ListDocumentLibrariesAsync(SharePointSiteModel site, CancellationToken ct) =>
            Task.FromResult(SharePointExplorerResult<IReadOnlyList<SharePointLibraryModel>>.Success(
                Drives.Select(d => new SharePointLibraryModel(d, "Documentos", "")).ToList()));
        public Task<SharePointExplorerResult<IReadOnlyList<SharePointFolderModel>>> ListFoldersAsync(string d, string f, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SharePointExplorerResult<SharePointFolderContents>> ListFolderItemsAsync(string d, string f, CancellationToken ct)
        {
            if (!FolderOk) return Task.FromResult(SharePointExplorerResult<SharePointFolderContents>.Failure(SharePointExplorerStatus.NotFound, "No existe."));
            var folder = new SharePointFolderModel(f, "2026", "/Facturas/2026", d, 0);
            return Task.FromResult(SharePointExplorerResult<SharePointFolderContents>.Success(new(folder, [], [], [])));
        }
        public Task<SharePointExplorerResult<SharePointDocumentModel>> GetFileMetadataAsync(string d, string i, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task<SharePointExplorerResult<bool>> FolderExistsAsync(string d, string f, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static GraphAuthStatus Status(bool graph) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["SharePoint:Provider"] = graph ? "Graph" : "Mock" }).Build());

    private static (SharePointConfigurationService Service, FakeStore Store, FakeExplorer Explorer, InMemoryAnalysisStore Analysis) Create(
        string? userKey = "11111111-aaaa-4aaa-8aaa-111111111111", bool graph = true)
    {
        var store = new FakeStore();
        var explorer = new FakeExplorer();
        var analysis = new InMemoryAnalysisStore(new MemoryCache(new MemoryCacheOptions()));
        return (new SharePointConfigurationService(explorer, store, new FakeUser(userKey), Status(graph)), store, explorer, analysis);
    }

    [Fact]
    public async Task Unauthenticated_users_are_rejected_and_nothing_reaches_the_store()
    {
        var (service, store, _, _) = Create(userKey: null);

        var save = await service.SaveSelectionAsync("drive-1", "01FOLDER", default);
        var activate = await service.ActivateAsync(1, default);
        var list = await service.ListAsync(default);

        Assert.Equal(SaveStatus.Rejected, save.Status);
        Assert.False(activate.Succeeded);
        Assert.False(list.Succeeded);
        Assert.Empty(store.Saved);
    }

    [Fact]
    public async Task Mock_mode_never_writes_to_the_database()
    {
        var (service, store, _, _) = Create(graph: false);
        var save = await service.SaveSelectionAsync("drive-1", "01FOLDER", default);
        Assert.Equal(SaveStatus.Rejected, save.Status);
        Assert.Empty(store.Saved);
    }

    [Fact]
    public async Task Save_uses_values_confirmed_by_graph()
    {
        var (service, store, _, _) = Create();
        var result = await service.SaveSelectionAsync("drive-1", "01FOLDER", default);

        Assert.True(result.IsPersisted);
        var saved = Assert.Single(store.Saved);
        Assert.Equal(Site, saved.SiteUrl);
        Assert.Equal("Finanzas", saved.SiteName);
        Assert.Equal("/Facturas/2026", saved.RelativePath);   // proviene de Graph, no del formulario
        Assert.Equal("01FOLDER", saved.FolderItemId);
    }

    [Theory]
    [InlineData("drive-ajeno", "01FOLDER")]
    [InlineData("", "01FOLDER")]
    [InlineData("drive-1", "")]
    public async Task Identifiers_not_returned_by_graph_are_rejected(string drive, string folder)
    {
        var (service, store, _, _) = Create();
        var result = await service.SaveSelectionAsync(drive, folder, default);
        Assert.Equal(SaveStatus.Rejected, result.Status);
        Assert.Empty(store.Saved);
    }

    [Fact]
    public async Task A_folder_graph_cannot_open_is_rejected()
    {
        var (service, store, explorer, _) = Create();
        explorer.FolderOk = false;
        var result = await service.SaveSelectionAsync("drive-1", "01FOLDER", default);
        Assert.Equal(SaveStatus.Rejected, result.Status);
        Assert.Empty(store.Saved);
    }

    [Fact]
    public async Task Saving_without_a_verified_site_is_rejected()
    {
        var (service, store, explorer, _) = Create();
        explorer.Selected = null;
        Assert.Equal(SaveStatus.Rejected, (await service.SaveSelectionAsync("drive-1", "01FOLDER", default)).Status);
        Assert.Empty(store.Saved);
    }

    private static SavedSharePointConfiguration SavedRow(string? itemId = "01FOLDER") =>
        new(7, "Finanzas", Site, "Documentos", "drive-1", "2026", "/Facturas/2026", itemId, DateTime.Now);

    [Fact]
    public async Task Activating_revalidates_with_graph_and_persists_for_the_oid_in_the_token()
    {
        var (service, store, _, _) = Create();
        store.ToReturn = SavedRow();

        var result = await service.ActivateAsync(7, default);

        Assert.True(result.Succeeded);
        var (identity, carpetaId) = Assert.Single(store.Activations);
        Assert.Equal(Oid1, identity.ObjectId);   // el usuario sale del token, nunca del cliente
        Assert.Equal(7, carpetaId);
    }

    [Fact]
    public async Task Activation_fails_when_the_current_user_has_no_graph_access()
    {
        var (service, store, explorer, _) = Create();
        store.ToReturn = SavedRow();
        explorer.ResolveOk = false;

        var result = await service.ActivateAsync(7, default);

        Assert.False(result.Succeeded);
        Assert.Empty(store.Activations);
    }

    [Fact]
    public async Task Lost_permissions_make_the_active_folder_unusable_with_a_message()
    {
        var (service, store, explorer, _) = Create();
        store.Active = new ActiveSelection(SavedRow(), DateTime.UtcNow);

        Assert.True((await service.GetVerifiedActiveAsync(default)).CanUse);

        explorer.FolderOk = false;   // el usuario ya no puede abrir la carpeta
        var lost = await service.GetVerifiedActiveAsync(default);
        Assert.Equal(ActiveFolderState.AccessLost, lost.State);
        Assert.False(lost.CanUse);
        Assert.Null(lost.Folder);
        Assert.False(string.IsNullOrWhiteSpace(lost.Message));

        explorer.FolderOk = true; explorer.ResolveOk = false;
        Assert.Equal(ActiveFolderState.AccessLost, (await service.GetVerifiedActiveAsync(default)).State);
    }

    [Fact]
    public async Task Without_an_active_folder_there_is_nothing_to_use()
    {
        var (service, _, _, _) = Create();
        Assert.Equal(ActiveFolderState.None, (await service.GetVerifiedActiveAsync(default)).State);
        var (anon, _, _, _) = Create(userKey: null);
        Assert.False((await anon.GetVerifiedActiveAsync(default)).CanUse);
    }

    [Fact]
    public async Task Viewing_another_site_does_not_switch_the_site_to_verify_the_active_folder()
    {
        var (service, store, explorer, _) = Create();
        store.Active = new ActiveSelection(SavedRow(), DateTime.UtcNow);
        explorer.Selected = new SharePointSiteModel("x", "Otro", "https://contoso.sharepoint.com/sites/otro");

        var view = await service.GetActiveAsync(preserveBrowsingSite: true, default);
        Assert.Equal(ActiveFolderState.Unverified, view.State);
        Assert.False(view.CanUse);   // sin verificar nunca se utiliza para procesar
    }

    [Fact]
    public async Task Activation_of_unknown_or_incomplete_configurations_fails()
    {
        var (service, store, _, _) = Create();
        Assert.False((await service.ActivateAsync(99, default)).Succeeded);
        store.ToReturn = SavedRow(itemId: null);
        Assert.False((await service.ActivateAsync(7, default)).Succeeded);
        Assert.Empty(store.Activations);
    }
}
