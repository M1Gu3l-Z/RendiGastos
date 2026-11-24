using RendiGastos.Modelos.Gastos;
using RendiGastos.Modelos.Rendiciones;
using RendiGastos.Modelos.Usuario;
using SQLite;

namespace RendiGastos.Servicios.BaseDatos;

/// <summary>
/// Servicio central de persistencia local en SQLite para RendiGastos.
/// Almacena usuarios locales, categorías, gastos, comprobantes (OCR Scanit 2.0) y rendiciones.
/// </summary>
public class SqliteServicio
{
    public const int VersionEsquemaActual = 1;

    private const SQLiteOpenFlags Flags =
        SQLiteOpenFlags.ReadWrite |
        SQLiteOpenFlags.Create |
        SQLiteOpenFlags.SharedCache;

    private const SQLiteOpenFlags FlagsInspeccion =
        SQLiteOpenFlags.ReadWrite |
        SQLiteOpenFlags.Create;

    private readonly SemaphoreSlim _initLock = new(1, 1);
    private readonly string _rutaBaseDatos;
    private SQLiteAsyncConnection? _database;
    private volatile bool _inicializado;

    public static readonly IReadOnlyList<CategoriaGasto> CategoriasPredeterminadas = new List<CategoriaGasto>
    {
        new() { Id = "cat_alimentacion", Nombre = "Alimentación y Viáticos", Descripcion = "Consumos en restaurantes y alimentación de trabajo", Activo = true },
        new() { Id = "cat_transporte", Nombre = "Transporte y Movilidad", Descripcion = "Taxis, pasajes terrestres/aéreos y traslados", Activo = true },
        new() { Id = "cat_hospedaje", Nombre = "Alojamiento y Hospedaje", Descripcion = "Hoteles y estadías en comisión de servicios", Activo = true },
        new() { Id = "cat_combustible", Nombre = "Combustible y Peajes", Descripcion = "Abastecimiento vehicular, peajes y cochera", Activo = true },
        new() { Id = "cat_materiales", Nombre = "Materiales y Suministros", Descripcion = "Útiles de oficina, repuestos, ferretería e insumos", Activo = true },
        new() { Id = "cat_servicios", Nombre = "Servicios y Otros", Descripcion = "Servicios diversos, envíos y gastos operativos", Activo = true }
    };

    private sealed record ColumnaEsperada(string Nombre, string Tipo, int NotNull, int Pk, bool AutoIncrement = false);

    private static readonly IReadOnlyDictionary<string, IReadOnlyList<ColumnaEsperada>> EsquemaEsperadoTablas =
        new Dictionary<string, IReadOnlyList<ColumnaEsperada>>(StringComparer.Ordinal)
        {
            ["usuarios_locales"] = new List<ColumnaEsperada>
            {
                new("Id", "integer", 1, 1, AutoIncrement: true),
                new("Uid", "varchar", 0, 0),
                new("Correo", "varchar", 0, 0),
                new("NombreCompleto", "varchar", 0, 0),
                new("Token", "varchar", 0, 0),
                new("FechaExpiracionToken", "bigint", 0, 0),
                new("SesionIniciada", "integer", 0, 0)
            },
            ["categorias_gasto"] = new List<ColumnaEsperada>
            {
                new("Id", "varchar", 1, 1),
                new("Nombre", "varchar", 0, 0),
                new("Descripcion", "varchar", 0, 0),
                new("Activo", "integer", 0, 0)
            },
            ["comprobantes"] = new List<ColumnaEsperada>
            {
                new("Id", "varchar", 1, 1),
                new("TipoComprobante", "varchar", 0, 0),
                new("SerieNumero", "varchar", 0, 0),
                new("RucEmisor", "varchar", 0, 0),
                new("RazonSocialEmisor", "varchar", 0, 0),
                new("FechaEmision", "bigint", 0, 0),
                new("Moneda", "varchar", 0, 0),
                new("SimboloMoneda", "varchar", 0, 0),
                new("Subtotal", "float", 0, 0),
                new("Igv", "float", 0, 0),
                new("Total", "float", 0, 0),
                new("ConfianzaOcr", "float", 0, 0),
                new("ImagenRuta", "varchar", 0, 0),
                new("ItemsResumen", "varchar", 0, 0)
            },
            ["gastos"] = new List<ColumnaEsperada>
            {
                new("Id", "varchar", 1, 1),
                new("UsuarioId", "varchar", 0, 0),
                new("Descripcion", "varchar", 0, 0),
                new("Monto", "float", 0, 0),
                new("Moneda", "varchar", 0, 0),
                new("SimboloMoneda", "varchar", 0, 0),
                new("Fecha", "bigint", 0, 0),
                new("CategoriaGastoId", "varchar", 0, 0),
                new("ComprobanteId", "varchar", 0, 0),
                new("Estado", "varchar", 0, 0),
                new("RendicionId", "varchar", 0, 0),
                new("OrigenScanit", "integer", 0, 0)
            },
            ["rendiciones"] = new List<ColumnaEsperada>
            {
                new("Id", "varchar", 1, 1),
                new("Titulo", "varchar", 0, 0),
                new("Descripcion", "varchar", 0, 0),
                new("FechaCreacion", "bigint", 0, 0),
                new("FechaEnvio", "bigint", 0, 0),
                new("Total", "float", 0, 0),
                new("Moneda", "varchar", 0, 0),
                new("SimboloMoneda", "varchar", 0, 0),
                new("Estado", "varchar", 0, 0),
                new("UsuarioId", "varchar", 0, 0),
                new("CantidadGastos", "integer", 0, 0)
            },
            ["rendiciones_gastos"] = new List<ColumnaEsperada>
            {
                new("Id", "varchar", 1, 1),
                new("RendicionId", "varchar", 0, 0),
                new("GastoId", "varchar", 0, 0),
                new("Monto", "float", 0, 0)
            }
        };

    private static readonly IReadOnlyList<string> IndicesEsperadosV1 = new List<string>
    {
        "usuarios_locales_Uid",
        "gastos_UsuarioId",
        "gastos_CategoriaGastoId",
        "gastos_ComprobanteId",
        "gastos_RendicionId",
        "rendiciones_UsuarioId",
        "rendiciones_gastos_RendicionId",
        "rendiciones_gastos_GastoId",
        "idx_gastos_usuario_fecha",
        "idx_gastos_usuario_estado_rendicion",
        "idx_rendiciones_usuario_fecha",
        "idx_comprobantes_ruc_tipo_serie"
    };

    private sealed class PragmaTableInfoRow
    {
        public int cid { get; set; }
        public string name { get; set; } = string.Empty;
        public string type { get; set; } = string.Empty;
        public int notnull { get; set; }
        public string? dflt_value { get; set; }
        public int pk { get; set; }
    }

    private sealed class SqliteMasterRow
    {
        public string type { get; set; } = string.Empty;
        public string name { get; set; } = string.Empty;
        public string tbl_name { get; set; } = string.Empty;
        public string? sql { get; set; }
    }

    private sealed class WalCheckpointRow
    {
        public int busy { get; set; }
        public int log { get; set; }
        public int checkpointed { get; set; }
    }

    public SqliteServicio()
    {
        _rutaBaseDatos = Path.Combine(FileSystem.AppDataDirectory, "rendigastos.db3");
    }

    private SqliteServicio(string rutaPersonalizada)
    {
        if (string.IsNullOrWhiteSpace(rutaPersonalizada))
            throw new ArgumentException("La ruta de la base de datos no puede estar vacía.", nameof(rutaPersonalizada));

        _rutaBaseDatos = rutaPersonalizada;
    }

    public static SqliteServicio CrearParaRuta(string rutaBaseDatos) => new(rutaBaseDatos);

    public string RutaBaseDatos => _rutaBaseDatos;

    public string? UltimoRespaldoMigracion { get; private set; }

    public async Task<SQLiteAsyncConnection> ObtenerConexionAsync()
    {
        if (_inicializado && _database is not null)
        {
            return _database;
        }

        await _initLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_inicializado && _database is not null)
            {
                return _database;
            }

            if (_database is not null)
            {
                await _database.CloseAsync().ConfigureAwait(false);
                _database = null;
            }

            InicializarYValidarEsquemaSincrono();

            _database = new SQLiteAsyncConnection(RutaBaseDatos, Flags);
            _inicializado = true;
            return _database;
        }
        finally
        {
            _initLock.Release();
        }
    }

    public async Task EjecutarEnTransaccionAsync(Action<SQLiteConnection> accion)
    {
        ArgumentNullException.ThrowIfNull(accion);
        var db = await ObtenerConexionAsync().ConfigureAwait(false);
        await db.RunInTransactionAsync(accion).ConfigureAwait(false);
    }

    public async Task CerrarConexionAsync()
    {
        await _initLock.WaitAsync().ConfigureAwait(false);
        try
        {
            _inicializado = false;
            if (_database is not null)
            {
                await _database.CloseAsync().ConfigureAwait(false);
                _database = null;
            }
        }
        finally
        {
            _initLock.Release();
        }
    }

    private void InicializarYValidarEsquemaSincrono()
    {
        var dirDb = Path.GetDirectoryName(RutaBaseDatos);
        if (!string.IsNullOrWhiteSpace(dirDb) && !Directory.Exists(dirDb))
        {
            Directory.CreateDirectory(dirDb);
        }

        bool archivoExistiaAntes = File.Exists(RutaBaseDatos) && new FileInfo(RutaBaseDatos).Length > 0;

        using var conn = new SQLiteConnection(RutaBaseDatos, FlagsInspeccion);
        conn.BusyTimeout = TimeSpan.Zero;

        // 1. Verificar integridad física de la base antes de cualquier operación
        var integridadInicial = conn.ExecuteScalar<string>("PRAGMA integrity_check;");
        if (!string.Equals(integridadInicial, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"La base de datos SQLite no superó PRAGMA integrity_check ('{integridadInicial}'). Inicialización detenida sin modificar archivos.");
        }

        // 2. Consultar PRAGMA user_version
        int userVersion = conn.ExecuteScalar<int>("PRAGMA user_version;");
        if (userVersion < 0 || userVersion > VersionEsquemaActual)
        {
            throw new InvalidOperationException(
                $"La versión de esquema de la base de datos (user_version={userVersion}) no es compatible con la versión admitida ({VersionEsquemaActual}). Inicialización detenida sin modificar la base.");
        }

        // 3. Inspeccionar tablas existentes en sqlite_master
        var tablasUsuario = conn.Query<SqliteMasterRow>(
            "SELECT type, name, tbl_name, sql FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';");

        // 4. Validar que todas las tablas existentes pertenezcan al esquema conocido y tengan la estructura exacta
        foreach (var tabla in tablasUsuario)
        {
            if (!EsquemaEsperadoTablas.TryGetValue(tabla.name, out var columnasEsperadas))
            {
                throw new InvalidOperationException(
                    $"Esquema de base de datos desconocido o incompatible: se encontró la tabla no reconocida '{tabla.name}'. Inicialización detenida sin modificar la base.");
            }

            ValidarEstructuraTabla(conn, tabla, columnasEsperadas);
        }

        // 5. Si la base ya tiene user_version == VersionEsquemaActual (1), verificar que estén las 6 tablas y los 12 índices
        if (userVersion == VersionEsquemaActual)
        {
            if (tablasUsuario.Count != EsquemaEsperadoTablas.Count)
            {
                throw new InvalidOperationException(
                    $"Base de datos inconsistente: user_version={userVersion} pero solo existen {tablasUsuario.Count} de las {EsquemaEsperadoTablas.Count} tablas requeridas. Inicialización detenida sin modificar la base.");
            }

            var indicesExistentes = conn.Query<SqliteMasterRow>(
                    "SELECT type, name, tbl_name, sql FROM sqlite_master WHERE type = 'index' AND name NOT LIKE 'sqlite_%';")
                .Select(i => i.name)
                .ToHashSet(StringComparer.Ordinal);

            foreach (var idxEsperado in IndicesEsperadosV1)
            {
                if (!indicesExistentes.Contains(idxEsperado))
                {
                    throw new InvalidOperationException(
                        $"Base de datos inconsistente: user_version={userVersion} pero falta el índice esperado '{idxEsperado}'. Inicialización detenida sin modificar la base.");
                }
            }

            ConfigurarWalFueraDeTransaccion(conn);
            conn.Close();
            return;
        }

        // 6. Estado 1 (Base nueva vacía) vs Estado 3 (Base existente con user_version < 1 que requiere migración V1)
        var conteosOrigen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var tabla in tablasUsuario)
        {
            int count = conn.ExecuteScalar<int>($"SELECT COUNT(*) FROM \"{tabla.name}\";");
            conteosOrigen[tabla.name] = count;
        }

        string? rutaBackup = null;
        if (archivoExistiaAntes || tablasUsuario.Count > 0)
        {
            // Ejecutar checkpoint WAL controlado antes del respaldo
            EjecutarYVerificarCheckpointWal(conn);

            // Crear respaldo autocontenido usando SQLiteConnection.Backup mientras conn permanece abierta
            rutaBackup = CrearYVerificarRespaldoConBackupApi(conn, userVersion, conteosOrigen);
            UltimoRespaldoMigracion = rutaBackup;
        }

        // 7. Configurar WAL fuera de cualquier transacción
        ConfigurarWalFueraDeTransaccion(conn);

        // 8. Ejecutar Migración V1 en una transacción explícita sin anidar RunInTransaction
        bool transaccionIniciada = false;
        try
        {
            conn.Execute("BEGIN IMMEDIATE TRANSACTION;");
            transaccionIniciada = true;

            conn.CreateTable<UsuarioLocal>();
            conn.CreateTable<CategoriaGasto>();
            conn.CreateTable<Comprobante>();
            conn.CreateTable<Gasto>();
            conn.CreateTable<Rendicion>();
            conn.CreateTable<RendicionGasto>();

            conn.Execute("CREATE INDEX IF NOT EXISTS \"idx_gastos_usuario_fecha\" ON \"gastos\"(\"UsuarioId\", \"Fecha\" DESC);");
            conn.Execute("CREATE INDEX IF NOT EXISTS \"idx_gastos_usuario_estado_rendicion\" ON \"gastos\"(\"UsuarioId\", \"Estado\", \"RendicionId\");");
            conn.Execute("CREATE INDEX IF NOT EXISTS \"idx_rendiciones_usuario_fecha\" ON \"rendiciones\"(\"UsuarioId\", \"FechaCreacion\" DESC);");
            conn.Execute("CREATE INDEX IF NOT EXISTS \"idx_comprobantes_ruc_tipo_serie\" ON \"comprobantes\"(\"RucEmisor\", \"TipoComprobante\", \"SerieNumero\");");

            foreach (var cat in CategoriasPredeterminadas)
            {
                conn.Execute(
                    "INSERT OR IGNORE INTO \"categorias_gasto\" (\"Id\", \"Nombre\", \"Descripcion\", \"Activo\") VALUES (?, ?, ?, ?);",
                    cat.Id,
                    cat.Nombre,
                    cat.Descripcion,
                    cat.Activo ? 1 : 0);
            }

            // Verificar dentro de la transacción que las 6 tablas tengan exactamente la estructura esperada
            var tablasPost = conn.Query<SqliteMasterRow>(
                "SELECT type, name, tbl_name, sql FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';");

            if (tablasPost.Count != EsquemaEsperadoTablas.Count)
            {
                throw new InvalidOperationException(
                    $"La migración no completó las {EsquemaEsperadoTablas.Count} tablas esperadas (actuales={tablasPost.Count}).");
            }

            foreach (var tablaPost in tablasPost)
            {
                if (!EsquemaEsperadoTablas.TryGetValue(tablaPost.name, out var colsEsperadas))
                {
                    throw new InvalidOperationException($"Tabla inesperada tras migración: '{tablaPost.name}'.");
                }

                ValidarEstructuraTabla(conn, tablaPost, colsEsperadas);
            }

            // Verificar que ningún registro previo se haya perdido
            foreach (var kvp in conteosOrigen)
            {
                int conteoDespues = conn.ExecuteScalar<int>($"SELECT COUNT(*) FROM \"{kvp.Key}\";");
                if (string.Equals(kvp.Key, "categorias_gasto", StringComparison.Ordinal))
                {
                    if (conteoDespues < kvp.Value)
                    {
                        throw new InvalidOperationException(
                            $"Pérdida de registros detectada en '{kvp.Key}': antes={kvp.Value}, después={conteoDespues}.");
                    }
                }
                else if (conteoDespues != kvp.Value)
                {
                    throw new InvalidOperationException(
                        $"Alteración de registros detectada en '{kvp.Key}': antes={kvp.Value}, después={conteoDespues}.");
                }
            }

            // Actualizar PRAGMA user_version únicamente al final de la migración antes de COMMIT
            conn.Execute($"PRAGMA user_version = {VersionEsquemaActual};");

            conn.Execute("COMMIT;");
            transaccionIniciada = false;
        }
        catch (Exception ex)
        {
            string estadoRollback = "No requerido";
            if (transaccionIniciada)
            {
                try
                {
                    conn.Execute("ROLLBACK;");
                    var checkPostRollback = conn.ExecuteScalar<string>("PRAGMA integrity_check;");
                    estadoRollback = string.Equals(checkPostRollback, "ok", StringComparison.OrdinalIgnoreCase)
                        ? "ROLLBACK ejecutado correctamente e integridad verificada ('ok')."
                        : $"ROLLBACK ejecutado pero integrity_check devolvió '{checkPostRollback}'.";
                }
                catch (Exception rbEx)
                {
                    estadoRollback = $"Fallo al ejecutar ROLLBACK: {rbEx.Message}";
                }
            }

            try
            {
                conn.Close();
            }
            catch
            {
                // Ignorar error de cierre secundario
            }

            throw new InvalidOperationException(
                $"Error durante la migración SQLite a V{VersionEsquemaActual}: {ex.Message}. Estado recuperación: {estadoRollback}. " +
                $"Respaldo conservado en: '{rutaBackup ?? "N/A"}'. No se sobrescribió la base original.",
                ex);
        }

        conn.Close();
    }

    private static void ValidarEstructuraTabla(
        SQLiteConnection conn,
        SqliteMasterRow tablaMaster,
        IReadOnlyList<ColumnaEsperada> columnasEsperadas)
    {
        var columnasReales = conn.Query<PragmaTableInfoRow>($"PRAGMA table_info(\"{tablaMaster.name}\");");
        if (columnasReales.Count != columnasEsperadas.Count)
        {
            throw new InvalidOperationException(
                $"La tabla '{tablaMaster.name}' tiene {columnasReales.Count} columnas, pero se esperaban {columnasEsperadas.Count}. Inicialización detenida.");
        }

        for (int i = 0; i < columnasEsperadas.Count; i++)
        {
            var esperada = columnasEsperadas[i];
            var real = columnasReales.FirstOrDefault(c => string.Equals(c.name, esperada.Nombre, StringComparison.Ordinal));
            if (real is null)
            {
                throw new InvalidOperationException(
                    $"La tabla '{tablaMaster.name}' no contiene la columna esperada '{esperada.Nombre}' (con coincidencia exacta). Inicialización detenida.");
            }

            if (!string.Equals(real.type, esperada.Tipo, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"La columna '{tablaMaster.name}.{real.name}' tiene tipo '{real.type}', pero se esperaba '{esperada.Tipo}'. Inicialización detenida.");
            }

            if (real.notnull != esperada.NotNull)
            {
                throw new InvalidOperationException(
                    $"La columna '{tablaMaster.name}.{real.name}' tiene notnull={real.notnull}, pero se esperaba notnull={esperada.NotNull}. Inicialización detenida.");
            }

            if (real.pk != esperada.Pk)
            {
                throw new InvalidOperationException(
                    $"La columna '{tablaMaster.name}.{real.name}' tiene pk={real.pk}, pero se esperaba pk={esperada.Pk}. Inicialización detenida.");
            }

            if (real.dflt_value is not null)
            {
                throw new InvalidOperationException(
                    $"La columna '{tablaMaster.name}.{real.name}' tiene un valor predeterminado inesperado ('{real.dflt_value}'). Inicialización detenida.");
            }

            if (esperada.AutoIncrement)
            {
                var sqlTabla = tablaMaster.sql ?? string.Empty;
                if (!sqlTabla.Contains("AUTOINCREMENT", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException(
                        $"La clave primaria '{tablaMaster.name}.{real.name}' no tiene la restricción AUTOINCREMENT esperada. Inicialización detenida.");
                }
            }
        }
    }

    private static void EjecutarYVerificarCheckpointWal(SQLiteConnection conn)
    {
        var resultado = conn.Query<WalCheckpointRow>("PRAGMA wal_checkpoint(TRUNCATE);").FirstOrDefault();
        if (resultado is null)
        {
            throw new InvalidOperationException(
                "No se pudo obtener respuesta de PRAGMA wal_checkpoint(TRUNCATE). Se aborta el respaldo y la migración.");
        }

        if (resultado.busy != 0 || resultado.log != resultado.checkpointed)
        {
            throw new InvalidOperationException(
                $"El checkpoint WAL no pudo completarse sin bloqueos (busy={resultado.busy}, log={resultado.log}, checkpointed={resultado.checkpointed}). Se aborta el respaldo y la migración para no perder cambios confirmados.");
        }
    }

    private string CrearYVerificarRespaldoConBackupApi(
        SQLiteConnection connOrigen,
        int userVersionOrigen,
        IReadOnlyDictionary<string, int> conteosOrigen)
    {
        var dirDb = Path.GetDirectoryName(RutaBaseDatos)
            ?? throw new InvalidOperationException("No se pudo determinar el directorio de la base de datos.");

        var dirBackups = Path.Combine(dirDb, "backups_migraciones");
        Directory.CreateDirectory(dirBackups);

        var nombreUnico = $"rendigastos_pre_v{userVersionOrigen}_a_v{VersionEsquemaActual}_{DateTime.UtcNow:yyyyMMdd_HHmmss_fff}_{Guid.NewGuid():N}.db3";
        var rutaBackup = Path.Combine(dirBackups, nombreUnico);

        if (File.Exists(rutaBackup))
        {
            throw new InvalidOperationException(
                $"El archivo de respaldo destino ya existe ('{rutaBackup}'). Se detiene la operación para no sobrescribir respaldos anteriores.");
        }

        // Ejecutar Backup API oficial de SQLite manteniendo abierta la conexión de origen
        connOrigen.Backup(rutaBackup, "main");

        if (!File.Exists(rutaBackup) || new FileInfo(rutaBackup).Length == 0)
        {
            throw new InvalidOperationException(
                $"El respaldo generado en '{rutaBackup}' no existe o está vacío.");
        }

        // Abrir el respaldo en modo ESTRICTAMENTE SOLO LECTURA y verificar su integridad y conteo de registros
        using (var connBackup = new SQLiteConnection(rutaBackup, SQLiteOpenFlags.ReadOnly))
        {
            connBackup.BusyTimeout = TimeSpan.Zero;
            var check = connBackup.ExecuteScalar<string>("PRAGMA integrity_check;");
            if (!string.Equals(check, "ok", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"El respaldo en '{rutaBackup}' no superó PRAGMA integrity_check ('{check}'). Se aborta la migración.");
            }

            var tablasEnBackup = connBackup.Query<SqliteMasterRow>(
                    "SELECT type, name, tbl_name, sql FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%';")
                .Select(t => t.name)
                .ToHashSet(StringComparer.Ordinal);

            if (tablasEnBackup.Count != conteosOrigen.Count || !tablasEnBackup.SetEquals(conteosOrigen.Keys))
            {
                throw new InvalidOperationException(
                    $"Las tablas del respaldo ('{rutaBackup}') no coinciden con las tablas de la base de origen.");
            }

            foreach (var kvp in conteosOrigen)
            {
                int countEnBackup = connBackup.ExecuteScalar<int>($"SELECT COUNT(*) FROM \"{kvp.Key}\";");
                if (countEnBackup != kvp.Value)
                {
                    throw new InvalidOperationException(
                        $"El conteo de registros de la tabla '{kvp.Key}' en el respaldo ({countEnBackup}) no coincide con el origen ({kvp.Value}).");
                }
            }

            connBackup.Close();
        }

        return rutaBackup;
    }

    private static void ConfigurarWalFueraDeTransaccion(SQLiteConnection conn)
    {
        var journalMode = conn.ExecuteScalar<string>("PRAGMA journal_mode = WAL;");
        if (!string.Equals(journalMode, "wal", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(journalMode, "memory", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"No se pudo configurar PRAGMA journal_mode = WAL (resultado='{journalMode}').");
        }
    }
}
