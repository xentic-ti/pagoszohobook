using Microsoft.EntityFrameworkCore;

namespace Spagoszohobook.Data;

// Mapeo explícito MÍNIMO sobre tablas existentes (Database First manual). El esquema lo gestionan los scripts de /scripts:
// EF Core no crea, migra ni elimina nada. Solo se mapean las 3 tablas de configuración de SharePoint.
public sealed class SharePointSitio
{
    public int SitioId { get; set; }
    public string Nombre { get; set; } = "";
    public string UrlSitio { get; set; } = "";
    public string? GraphSiteId { get; set; }
    public bool Activo { get; set; } = true;
    public DateTime FechaCreacion { get; set; }
    public int? UsuarioCreacionId { get; set; }
    public List<SharePointBiblioteca> Bibliotecas { get; set; } = [];
}

public sealed class SharePointBiblioteca
{
    public int BibliotecaId { get; set; }
    public int SitioId { get; set; }
    public string Nombre { get; set; } = "";
    public string GraphDriveId { get; set; } = "";
    public bool Activa { get; set; } = true;
    public DateTime FechaCreacion { get; set; }
    public SharePointSitio Sitio { get; set; } = null!;
    public List<SharePointCarpeta> Carpetas { get; set; } = [];
}

public sealed class SharePointCarpeta
{
    public int CarpetaId { get; set; }
    public int BibliotecaId { get; set; }
    public string Nombre { get; set; } = "";
    public string RutaRelativa { get; set; } = "";
    public string? GraphItemId { get; set; }
    public string? Descripcion { get; set; }
    public bool Activa { get; set; } = true;
    public DateTime FechaCreacion { get; set; }
    public int? UsuarioCreacionId { get; set; }
    public SharePointBiblioteca Biblioteca { get; set; } = null!;
}

/// <summary>Fila de dbo.Usuarios (tabla existente). Se identifica por EntraObjectId; no se asignan roles administrativos.</summary>
public sealed class Usuario
{
    public int UsuarioId { get; set; }
    public string Nombre { get; set; } = "";
    public string Correo { get; set; } = "";
    public string Rol { get; set; } = "";
    public bool Activo { get; set; } = true;
    public Guid? EntraObjectId { get; set; }
}

/// <summary>dbo.SharePointSeleccionUsuario (script 03): como máximo una carpeta activa por usuario.</summary>
public sealed class SharePointSeleccionUsuario
{
    public int UsuarioId { get; set; }
    public int CarpetaId { get; set; }
    public DateTime FechaActualizacion { get; set; }
}

public sealed class SpagoszohobookDbContext(DbContextOptions<SpagoszohobookDbContext> options) : DbContext(options)
{
    public DbSet<SharePointSitio> Sitios => Set<SharePointSitio>();
    public DbSet<SharePointBiblioteca> Bibliotecas => Set<SharePointBiblioteca>();
    public DbSet<SharePointCarpeta> Carpetas => Set<SharePointCarpeta>();

    public DbSet<Usuario> Usuarios => Set<Usuario>();
    public DbSet<SharePointSeleccionUsuario> Selecciones => Set<SharePointSeleccionUsuario>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Usuario>(e =>
        {
            e.ToTable("Usuarios");
            e.HasKey(x => x.UsuarioId);
            e.Property(x => x.Nombre).HasMaxLength(150);
            e.Property(x => x.Correo).HasMaxLength(255);
            e.Property(x => x.Rol).HasMaxLength(50);
            e.Property(x => x.Activo).HasDefaultValue(true);
        });
        b.Entity<SharePointSeleccionUsuario>(e =>
        {
            e.ToTable("SharePointSeleccionUsuario");
            e.HasKey(x => x.UsuarioId);
            e.Property(x => x.UsuarioId).ValueGeneratedNever();
            e.Property(x => x.FechaActualizacion).HasColumnType("datetime2(0)");
        });
        b.Entity<SharePointSitio>(e =>
        {
            e.ToTable("SharePointSitios");
            e.HasKey(x => x.SitioId);
            e.Property(x => x.Nombre).HasMaxLength(200);
            e.Property(x => x.UrlSitio).HasMaxLength(500);
            e.Property(x => x.GraphSiteId).HasMaxLength(200);
            e.Property(x => x.Activo).HasDefaultValue(true);
            e.Property(x => x.FechaCreacion).HasColumnType("datetime2(0)").HasDefaultValueSql("SYSDATETIME()").ValueGeneratedOnAdd();
        });
        b.Entity<SharePointBiblioteca>(e =>
        {
            e.ToTable("SharePointBibliotecas");
            e.HasKey(x => x.BibliotecaId);
            e.Property(x => x.Nombre).HasMaxLength(200);
            e.Property(x => x.GraphDriveId).HasMaxLength(200);
            e.Property(x => x.Activa).HasDefaultValue(true);
            e.Property(x => x.FechaCreacion).HasColumnType("datetime2(0)").HasDefaultValueSql("SYSDATETIME()").ValueGeneratedOnAdd();
            e.HasOne(x => x.Sitio).WithMany(s => s.Bibliotecas).HasForeignKey(x => x.SitioId).OnDelete(DeleteBehavior.NoAction);
        });
        b.Entity<SharePointCarpeta>(e =>
        {
            e.ToTable("SharePointCarpetas");
            e.HasKey(x => x.CarpetaId);
            e.Property(x => x.Nombre).HasMaxLength(255);
            e.Property(x => x.RutaRelativa).HasMaxLength(800);
            e.Property(x => x.GraphItemId).HasMaxLength(200);
            e.Property(x => x.Descripcion).HasMaxLength(500);
            e.Property(x => x.Activa).HasDefaultValue(true);
            e.Property(x => x.FechaCreacion).HasColumnType("datetime2(0)").HasDefaultValueSql("SYSDATETIME()").ValueGeneratedOnAdd();
            e.HasOne(x => x.Biblioteca).WithMany(l => l.Carpetas).HasForeignKey(x => x.BibliotecaId).OnDelete(DeleteBehavior.NoAction);
        });
    }
}
