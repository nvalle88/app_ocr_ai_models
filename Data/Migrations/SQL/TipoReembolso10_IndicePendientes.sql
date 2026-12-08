/* =============================================================================
   Clasificador de TIPO DE REEMBOLSO — índice de los sobres pendientes de una corrida (Nexus Aud).
   Rama operaciones/clasificacion-tipo-reembolso. Va DESPUÉS de TipoReembolso09_EnvioManual.sql.

   POR QUÉ
     La corrida pide sus sobres pendientes de a una tanda:
        SELECT TOP(n) <todas las columnas> FROM TipoReembolsoLoteItem
        WHERE LoteId = @id AND EvaluacionId IS NULL AND Error IS NULL ORDER BY Id
     El índice filtrado IX_TipoReembolsoLoteItem_Pendientes existe, pero solo tiene (LoteId, Id): para devolver las demás
     columnas tendría que ir a la tabla por cada fila, y SQL prefiere recorrer la tabla entera desde el Id 1
     (Clustered Index Scan, medido en Query Store de db-nexus-aud el 7-dic-2026: 0 búsquedas en el índice, 36.898
     actualizaciones; la consulta fue la que más lecturas hizo de todo el módulo: 655.929 en 1.782 ejecuciones).
     Como cada corrida de cada hora agrega ~4.100 filas, ese recorrido crece con la historia: cada tanda lee también las
     filas de todas las corridas anteriores.

   QUÉ CAMBIA
     Rehace IX_TipoReembolsoLoteItem_Pendientes con el mismo filtro y las columnas que devuelve la consulta (INCLUDE).
     Las columnas del filtro (EvaluacionId, Error) también van: SQL las pide en el índice para no ir a la tabla.
     El índice solo guarda las filas pendientes: al terminar una corrida queda casi vacío.

   No borra ni cambia datos. Idempotente. Correr primero en db-nexus-test.
   Rollback: TipoReembolso10_ROLLBACK.sql
   ============================================================================= */
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET QUOTED_IDENTIFIER ON;   -- los índices filtrados lo exigen; sqlcmd lo trae apagado
SET ANSI_NULLS ON;
GO
IF DB_NAME() NOT IN (N'db-nexus-test', N'db-nexus-aud') AND CAST(SERVERPROPERTY('ServerName') AS nvarchar(200)) NOT LIKE N'%LOCALDB%'
BEGIN
    RAISERROR('Este script es para db-nexus-test (pruebas), db-nexus-aud o una LocalDB. Base actual: %s', 16, 1, @@SERVERNAME);
    RETURN;
END
GO

IF NOT EXISTS (SELECT 1 FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
               WHERE ic.object_id = OBJECT_ID(N'dbo.TipoReembolsoLoteItem')
                 AND ic.index_id = INDEXPROPERTY(OBJECT_ID(N'dbo.TipoReembolsoLoteItem'), N'IX_TipoReembolsoLoteItem_Pendientes', 'IndexID')
                 AND ic.is_included_column = 1 AND c.name = N'NumeroSobre')
BEGIN
    CREATE INDEX IX_TipoReembolsoLoteItem_Pendientes ON dbo.TipoReembolsoLoteItem (LoteId, Id)
        INCLUDE (Ticket, NumeroSobre, EstadoTicket, Agente, Beneficiario, ValorZendesk, CategoriaZendesk, EvaluacionId, Error)
        WHERE EvaluacionId IS NULL AND Error IS NULL
        WITH (DROP_EXISTING = ON, ONLINE = ON);
    PRINT 'IX_TipoReembolsoLoteItem_Pendientes rehecho con sus columnas.';
END
ELSE
    PRINT 'IX_TipoReembolsoLoteItem_Pendientes ya tenía sus columnas: nada que hacer.';
GO

SELECT i.name, i.filter_definition,
       STUFF((SELECT ', ' + c.name FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
              WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1 FOR XML PATH('')), 1, 2, '') AS Incluye
FROM sys.indexes i WHERE i.object_id = OBJECT_ID(N'dbo.TipoReembolsoLoteItem') AND i.name = N'IX_TipoReembolsoLoteItem_Pendientes';
GO
