using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace app_ocr_ai_models.Data
{
    public class ApplicationDbContext : IdentityDbContext
    {
        public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
            : base(options)
        {
        }

        /// <summary>Quién dio de alta, cambió roles o entró (script Req046v_BitacoraSeguridad.sql).</summary>
        public DbSet<app_ocr_ai_models.Services.Seguridad.BitacoraSeguridad> BitacoraSeguridad => Set<app_ocr_ai_models.Services.Seguridad.BitacoraSeguridad>();

        // Revisión humana de los dictámenes (script Req046w_CalidadDictamenes.sql). Van en esta
        // base y no en la de los casos: en producción son la misma (db-nexus-aud) y en local la
        // de Identity es LocalDB, así que probar una revisión no escribe en producción.
        public DbSet<app_ocr_ai_models.Services.Calidad.DictamenVersion> DictamenVersion => Set<app_ocr_ai_models.Services.Calidad.DictamenVersion>();
        public DbSet<app_ocr_ai_models.Services.Calidad.RevisionDictamen> RevisionDictamen => Set<app_ocr_ai_models.Services.Calidad.RevisionDictamen>();
        public DbSet<app_ocr_ai_models.Services.Calidad.RevisionSeccion> RevisionSeccion => Set<app_ocr_ai_models.Services.Calidad.RevisionSeccion>();
        public DbSet<app_ocr_ai_models.Services.Calidad.RevisionCita> RevisionCita => Set<app_ocr_ai_models.Services.Calidad.RevisionCita>();
        public DbSet<app_ocr_ai_models.Services.Calidad.RevisionRespuesta> RevisionRespuesta => Set<app_ocr_ai_models.Services.Calidad.RevisionRespuesta>();
        public DbSet<app_ocr_ai_models.Services.Calidad.CasoControl> CasoControl => Set<app_ocr_ai_models.Services.Calidad.CasoControl>();
        public DbSet<app_ocr_ai_models.Services.Calidad.CorridaControl> CorridaControl => Set<app_ocr_ai_models.Services.Calidad.CorridaControl>();
        public DbSet<app_ocr_ai_models.Services.Calidad.CorridaControlCaso> CorridaControlCaso => Set<app_ocr_ai_models.Services.Calidad.CorridaControlCaso>();
        /// <summary>REQ-046y: lo consultado al SRI, ARCSA, ACESS y a nuestra base sobre cada prestador, con su fecha y vigencia.</summary>
        public DbSet<app_ocr_ai_models.Services.Prestadores.VerificacionPrestador> VerificacionPrestador => Set<app_ocr_ai_models.Services.Prestadores.VerificacionPrestador>();

        /// <summary>Atención al cliente: las atenciones y su historial de tickets (script AtencionCliente01_Atenciones.sql).</summary>
        public DbSet<app_ocr_ai_models.Services.Atencion.Atencion> Atencion => Set<app_ocr_ai_models.Services.Atencion.Atencion>();
        public DbSet<app_ocr_ai_models.Services.Atencion.AtencionTicket> AtencionTicket => Set<app_ocr_ai_models.Services.Atencion.AtencionTicket>();
        public DbSet<app_ocr_ai_models.Services.Atencion.ResumenGuardadoDb> ResumenAtencion => Set<app_ocr_ai_models.Services.Atencion.ResumenGuardadoDb>();
        public DbSet<app_ocr_ai_models.Services.Atencion.PreguntaAtencion> PreguntaAtencion => Set<app_ocr_ai_models.Services.Atencion.PreguntaAtencion>();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            modelBuilder.Entity<app_ocr_ai_models.Services.Atencion.Atencion>(e =>
            {
                e.ToTable("Atencion", "atencion");
                e.HasKey(x => x.Id);
                e.Property(x => x.Usuario).HasMaxLength(256).IsRequired();
                e.Property(x => x.Nombre).HasMaxLength(200);
                e.Property(x => x.Documento).HasMaxLength(20).IsUnicode(false);
                e.Property(x => x.Estado).HasMaxLength(12).IsUnicode(false).IsRequired();
                e.HasMany(x => x.Tickets).WithOne().HasForeignKey(t => t.AtencionId);
                e.Ignore(x => x.Abierta);
            });
            modelBuilder.Entity<app_ocr_ai_models.Services.Atencion.AtencionTicket>(e =>
            {
                e.ToTable("AtencionTicket", "atencion");
                e.HasKey(x => x.Id);
            });
            modelBuilder.Entity<app_ocr_ai_models.Services.Atencion.ResumenGuardadoDb>(e =>
            {
                e.ToTable("Resumen", "atencion");
                e.HasKey(x => x.Id);
                e.Property(x => x.Usuario).HasMaxLength(256).IsRequired();
                e.Property(x => x.Modelo).HasMaxLength(80).IsUnicode(false);
                e.Property(x => x.SinLeer).HasMaxLength(400);
            });
            modelBuilder.Entity<app_ocr_ai_models.Services.Atencion.PreguntaAtencion>(e =>
            {
                e.ToTable("Pregunta", "atencion");
                e.HasKey(x => x.Id);
                e.Property(x => x.Usuario).HasMaxLength(256).IsRequired();
                e.Property(x => x.Texto).HasMaxLength(600).IsRequired();
                e.Property(x => x.Cajon).HasMaxLength(40).IsUnicode(false);
                e.Property(x => x.Modelo).HasMaxLength(80).IsUnicode(false);
            });


            modelBuilder.Entity<IdentityRole>(entity =>
            {
                entity.ToTable("AspNetRoles");
            });

            modelBuilder.Entity<app_ocr_ai_models.Services.Seguridad.BitacoraSeguridad>(e =>
            {
                e.ToTable("BitacoraSeguridad");
                e.HasKey(x => x.Id);
                e.Property(x => x.Usuario).HasMaxLength(256).IsRequired();
                e.Property(x => x.Accion).HasMaxLength(60).IsRequired();
                e.Property(x => x.Entidad).HasMaxLength(60).IsRequired();
                e.Property(x => x.Clave).HasMaxLength(256);
                e.Property(x => x.DireccionIp).HasMaxLength(64);
            });

            modelBuilder.Entity<app_ocr_ai_models.Services.Calidad.DictamenVersion>(e =>
            {
                e.ToTable("DictamenVersion");
                e.HasKey(x => x.Id);
                e.HasIndex(x => new { x.CaseCode, x.Numero }).IsUnique();
                e.Property(x => x.Resolucion).HasMaxLength(80);
                e.Property(x => x.Confianza).HasMaxLength(20);
                e.Property(x => x.RiesgoLegal).HasMaxLength(20);
                e.Property(x => x.Agente).HasMaxLength(60);
                e.Property(x => x.PromptHuella).HasMaxLength(64);
                e.Property(x => x.GeneradoPor).HasMaxLength(256);
                e.Property(x => x.Json).IsRequired();
            });
            modelBuilder.Entity<app_ocr_ai_models.Services.Calidad.RevisionDictamen>(e =>
            {
                e.ToTable("RevisionDictamen");
                e.HasKey(x => x.Id);
                e.HasIndex(x => new { x.VersionId, x.Usuario }).IsUnique();
                e.HasIndex(x => x.CaseCode);
                e.Property(x => x.Usuario).HasMaxLength(256).IsRequired();
                e.Property(x => x.Nombre).HasMaxLength(200);
                e.Property(x => x.VeredictoIa).HasMaxLength(80);
                e.Property(x => x.Veredicto).HasMaxLength(80).IsRequired();
                e.HasMany(x => x.Secciones).WithOne().HasForeignKey(s => s.RevisionId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<app_ocr_ai_models.Services.Calidad.RevisionSeccion>(e =>
            {
                e.ToTable("RevisionSeccion");
                e.HasKey(x => x.Id);
                e.HasIndex(x => new { x.RevisionId, x.Seccion }).IsUnique();
                e.Property(x => x.Seccion).HasMaxLength(40).IsRequired();
                e.Property(x => x.Motivos).HasMaxLength(400);
            });
            modelBuilder.Entity<app_ocr_ai_models.Services.Calidad.RevisionCita>(e =>
            {
                e.ToTable("RevisionCita");
                e.HasKey(x => x.Id);
                e.HasIndex(x => new { x.VersionId, x.Usuario, x.Clave }).IsUnique();
                e.HasIndex(x => x.CaseCode);
                e.Property(x => x.Usuario).HasMaxLength(256).IsRequired();
                e.Property(x => x.Clave).HasMaxLength(64).IsRequired();
                e.Property(x => x.Etiqueta).HasMaxLength(300);
                e.Property(x => x.Texto).HasMaxLength(1000);
                e.Property(x => x.Nota).HasMaxLength(1000);
            });
            modelBuilder.Entity<app_ocr_ai_models.Services.Calidad.RevisionRespuesta>(e =>
            {
                e.ToTable("RevisionRespuesta");
                e.HasKey(x => x.Id);
                e.HasIndex(x => new { x.CaseCode, x.Turno, x.Usuario }).IsUnique();
                e.Property(x => x.Usuario).HasMaxLength(256).IsRequired();
                e.Property(x => x.Nombre).HasMaxLength(200);
                e.Property(x => x.Motivos).HasMaxLength(400);
            });
            modelBuilder.Entity<app_ocr_ai_models.Services.Calidad.CasoControl>(e =>
            {
                e.ToTable("CasoControl");
                e.HasKey(x => x.Id);
                e.HasIndex(x => x.CaseCode);
                e.Property(x => x.NumeroSobre).HasMaxLength(40);
                e.Property(x => x.VeredictoEsperado).HasMaxLength(80).IsRequired();
                e.Property(x => x.AgregadoPor).HasMaxLength(256).IsRequired();
            });
            modelBuilder.Entity<app_ocr_ai_models.Services.Calidad.CorridaControl>(e =>
            {
                e.ToTable("CorridaControl");
                e.HasKey(x => x.Id);
                e.Property(x => x.Usuario).HasMaxLength(256).IsRequired();
                e.Property(x => x.Agente).HasMaxLength(60);
                e.Property(x => x.PromptHuella).HasMaxLength(64);
                e.Property(x => x.Nota).HasMaxLength(500);
                e.Property(x => x.Estado).HasMaxLength(20).IsRequired();
                // Req046z: probar con otro modelo, si la base ya tiene la columna.
                if (EsquemaOpcional.ModeloEnCorrida) e.Property(x => x.ModeloCandidato).HasMaxLength(100).IsUnicode(false);
                else e.Ignore(x => x.ModeloCandidato);
                e.HasMany(x => x.Casos).WithOne().HasForeignKey(c => c.CorridaId).OnDelete(DeleteBehavior.Cascade);
            });
            modelBuilder.Entity<app_ocr_ai_models.Services.Calidad.CorridaControlCaso>(e =>
            {
                e.ToTable("CorridaControlCaso");
                e.HasKey(x => x.Id);
                e.HasIndex(x => x.CorridaId);
                e.Property(x => x.NumeroSobre).HasMaxLength(40);
                e.Property(x => x.VeredictoEsperado).HasMaxLength(80).IsRequired();
                e.Property(x => x.VeredictoObtenido).HasMaxLength(80);
                e.Property(x => x.Error).HasMaxLength(1000);
            });
            modelBuilder.Entity<app_ocr_ai_models.Services.Prestadores.VerificacionPrestador>(e =>
            {
                e.ToTable("VerificacionPrestador");
                e.HasKey(x => x.Id);
                e.HasIndex(x => new { x.Fuente, x.Clave }).IsUnique();
                e.Property(x => x.Fuente).HasMaxLength(20).IsRequired();
                e.Property(x => x.Clave).HasMaxLength(40).IsRequired();
                e.Property(x => x.Error).HasMaxLength(400);
            });
        }
    }
}
