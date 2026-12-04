using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Maui.Storage;

namespace RendiGastos.Servicios.Gastos;

public sealed record ResultadoPersistenciaComprobante(
    bool Exito,
    string? RutaDefinitiva,
    bool YaEraPermanente,
    string? Sha256Hex,
    long TamanoBytes,
    string? MensajeError,
    bool ArchivoOrigenNoEncontrado = false);

public sealed record ResultadoMigracionComprobantes(
    int Evaluados,
    int Migrados,
    int YaPermanentes,
    int OrigenesFaltantes,
    int OmitidosPorCompartidoOPropiedad,
    int Errores,
    bool CanceladaPorSesion);

/// <summary>
/// Servicio de almacenamiento persistente de comprobantes (H-001).
/// Guarda las imágenes definitivas bajo AppDataDirectory/comprobantes/{uid}/{id}.{ext}
/// con validación estricta de rutas, contenido real de imagen, verificación SHA-256
/// y publicación atómica dentro del mismo volumen.
/// </summary>
public sealed class AlmacenamientoComprobantesServicio
{
    public const long TamanoMaximoComprobanteBytes = 16L * 1024L * 1024L;
    public const int TamanoMinimoComprobanteBytes = 12;
    public const int DimensionMaximaPixeles = 16384;
    public const long PixelesMaximosTotales = 64_000_000L;
    public const long MargenEspacioLibreMinimoBytes = 2L * 1024L * 1024L;
    public const string SubdirectorioComprobantes = "comprobantes";

    private static readonly HashSet<string> ExtensionesImagenPermitidas = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg",
        ".jpeg",
        ".png",
        ".webp",
        ".bmp"
    };

    private static readonly string[] SubdirectoriosCachePermitidos =
    [
        "scanit_captures",
        "scanit_preprocessed",
        "scanit_mlkit_pages",
        "scanit_visionkit_pages"
    ];

    private static readonly string[] SubdirectoriosAppDataOrigenPermitidos =
    [
        SubdirectorioComprobantes,
        "scanit_captures",
        "scanit_preprocessed"
    ];

    private readonly Func<string?> _obtenerAppDataDirectory;
    private readonly Func<string?> _obtenerCacheDirectory;
    private readonly Func<string, long?> _obtenerEspacioLibreBytes;

    public AlmacenamientoComprobantesServicio()
        : this(
            () => ObtenerDirectorioSeguro(() => FileSystem.AppDataDirectory),
            () => ObtenerDirectorioSeguro(() => FileSystem.CacheDirectory),
            ObtenerEspacioLibrePorDefecto)
    {
    }

    public AlmacenamientoComprobantesServicio(
        string appDataDirectory,
        string cacheDirectory,
        Func<string, long?>? obtenerEspacioLibreBytes = null)
        : this(
            () => appDataDirectory,
            () => cacheDirectory,
            obtenerEspacioLibreBytes ?? ObtenerEspacioLibrePorDefecto)
    {
    }

    private AlmacenamientoComprobantesServicio(
        Func<string?> obtenerAppDataDirectory,
        Func<string?> obtenerCacheDirectory,
        Func<string, long?> obtenerEspacioLibreBytes)
    {
        _obtenerAppDataDirectory = obtenerAppDataDirectory;
        _obtenerCacheDirectory = obtenerCacheDirectory;
        _obtenerEspacioLibreBytes = obtenerEspacioLibreBytes;
    }

    private static string? ObtenerDirectorioSeguro(Func<string> proveedor)
    {
        try
        {
            var valor = proveedor();
            return string.IsNullOrWhiteSpace(valor) ? null : valor;
        }
        catch
        {
            return null;
        }
    }

    public static long? ObtenerEspacioLibrePorDefecto(string rutaDirectorio)
    {
        if (string.IsNullOrWhiteSpace(rutaDirectorio))
            return null;

        try
        {
            var rutaCanon = Path.GetFullPath(rutaDirectorio);
            if (!Directory.Exists(rutaCanon))
                return null;

#if ANDROID
            using var statFs = new Android.OS.StatFs(rutaCanon);
            long disponibles = statFs.AvailableBytes;
            return disponibles >= 0 ? disponibles : null;
#elif WINDOWS
            var raiz = Path.GetPathRoot(rutaCanon);
            if (string.IsNullOrWhiteSpace(raiz))
                return null;

            var drive = new DriveInfo(raiz);
            if (!drive.IsReady)
                return null;

            long disponibles = drive.AvailableFreeSpace;
            return disponibles >= 0 ? disponibles : null;
#else
            if (OperatingSystem.IsWindows())
            {
                var raiz = Path.GetPathRoot(rutaCanon);
                if (string.IsNullOrWhiteSpace(raiz))
                    return null;

                var drive = new DriveInfo(raiz);
                if (!drive.IsReady)
                    return null;

                long disponibles = drive.AvailableFreeSpace;
                return disponibles >= 0 ? disponibles : null;
            }
            else
            {
                // En plataformas Unix/POSIX consultar directamente el directorio existente
                // en su volumen montado real (evitando colapsar a "/" con Path.GetPathRoot).
                var drive = new DriveInfo(rutaCanon);
                if (!drive.IsReady)
                    return null;

                long disponibles = drive.AvailableFreeSpace;
                return disponibles >= 0 ? disponibles : null;
            }
#endif
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[H001-STORAGE] No se pudo consultar espacio disponible ({ex.GetType().Name}).");
            return null;
        }
    }

    private long? ConsultarEspacioLibreSeguro(string rutaDirectorio)
    {
        try
        {
            long? disponible = _obtenerEspacioLibreBytes(rutaDirectorio);
            if (!disponible.HasValue)
                return null;

            // Un valor negativo indica lectura no disponible/inválida; no interpretarlo como 0 bytes.
            return disponible.Value >= 0 ? disponible.Value : null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[H001-STORAGE] Consulta de espacio no disponible ({ex.GetType().Name}); se intentará copia controlada.");
            return null;
        }
    }

    private static bool EsErrorEspacioInsuficiente(IOException ex)
    {
        const int ErrorHandleDiskFull = unchecked((int)0x80070027);
        const int ErrorDiskFull = unchecked((int)0x80070070);
        const int PosixEnospc = 28;

        int hr = ex.HResult;
        if (hr == ErrorHandleDiskFull || hr == ErrorDiskFull)
            return true;

        if (!OperatingSystem.IsWindows() && (hr == PosixEnospc || (hr & 0xFFFF) == PosixEnospc))
            return true;

        return false;
    }

    public static bool TryValidarUidSeguro(string? uid, out string uidSeguro)
    {
        uidSeguro = string.Empty;
        if (string.IsNullOrWhiteSpace(uid))
            return false;

        string limpio = uid.Trim();
        if (limpio.Length == 0 ||
            limpio.Length > 128 ||
            string.Equals(limpio, "usuario_local", StringComparison.OrdinalIgnoreCase) ||
            limpio == "." ||
            limpio == "..")
        {
            return false;
        }

        foreach (char c in limpio)
        {
            bool permitido = (c >= 'a' && c <= 'z') ||
                             (c >= 'A' && c <= 'Z') ||
                             (c >= '0' && c <= '9') ||
                             c == '_' ||
                             c == '-';
            if (!permitido)
                return false;
        }

        uidSeguro = limpio;
        return true;
    }

    public string? ObtenerDirectorioPermanenteUsuario(string uid)
    {
        if (!TryValidarUidSeguro(uid, out var uidSeguro))
            return null;

        var appData = _obtenerAppDataDirectory();
        if (string.IsNullOrWhiteSpace(appData))
            return null;

        try
        {
            var baseCanon = Path.GetFullPath(appData).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return Path.Combine(baseCanon, SubdirectorioComprobantes, uidSeguro);
        }
        catch
        {
            return null;
        }
    }

    public bool EsRutaPermanenteValidaParaUsuario(string? rutaCruda, string uid, out string rutaCanonizada)
    {
        rutaCanonizada = string.Empty;
        if (!TryValidarUidSeguro(uid, out var uidSeguro))
            return false;

        var dirUsuario = ObtenerDirectorioPermanenteUsuario(uidSeguro);
        if (string.IsNullOrWhiteSpace(dirUsuario))
            return false;

        if (!TryResolverRutaEnDirectoriosAutorizados(rutaCruda, new[] { dirUsuario }, exigirExistenciaArchivo: true, out var candidata))
            return false;

        // Exigir que sea archivo directo dentro de AppDataDirectory/comprobantes/{uid}
        var padre = Path.GetDirectoryName(candidata)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var dirCanon = Path.GetFullPath(dirUsuario).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var comp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(padre, dirCanon, comp))
            return false;

        rutaCanonizada = candidata;
        return true;
    }

    public bool PerteneceADirectorioPermanenteDeOtroUsuario(string? rutaCruda, string uidActual)
    {
        if (string.IsNullOrWhiteSpace(rutaCruda) || !TryValidarUidSeguro(uidActual, out var uidSeguro))
            return false;

        var appData = _obtenerAppDataDirectory();
        if (string.IsNullOrWhiteSpace(appData))
            return false;

        try
        {
            string rutaCanon = Path.GetFullPath(rutaCruda.Trim());
            string raizComprobantes = Path.GetFullPath(Path.Combine(appData, SubdirectorioComprobantes))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string prefijo = raizComprobantes + Path.DirectorySeparatorChar;
            var comp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

            if (!rutaCanon.StartsWith(prefijo, comp))
                return false;

            string resto = rutaCanon[prefijo.Length..];
            var segmentos = resto.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            if (segmentos.Length < 2)
                return false;

            // Si el primer segmento bajo comprobantes/ es un UID distinto del usuario actual, bloquear.
            return !string.Equals(segmentos[0], uidSeguro, comp);
        }
        catch
        {
            return true;
        }
    }

    public bool EsRutaTemporalAutorizada(string? rutaCruda, out string rutaCanonizada, out bool archivoExiste)
    {
        rutaCanonizada = string.Empty;
        archivoExiste = false;

        var directoriosTemporales = ObtenerDirectoriosTemporalesAutorizados();
        if (directoriosTemporales.Count == 0)
            return false;

        if (TryResolverRutaEnDirectoriosAutorizados(rutaCruda, directoriosTemporales, exigirExistenciaArchivo: true, out var existente))
        {
            rutaCanonizada = existente;
            archivoExiste = true;
            return true;
        }

        if (TryResolverRutaEnDirectoriosAutorizados(rutaCruda, directoriosTemporales, exigirExistenciaArchivo: false, out var faltante))
        {
            rutaCanonizada = faltante;
            archivoExiste = File.Exists(faltante);
            return true;
        }

        return false;
    }

    public async Task<ResultadoPersistenciaComprobante> PersistirComprobanteDesdeOrigenAsync(
        string? rutaOrigenCruda,
        string uid,
        CancellationToken cancellationToken = default)
    {
        if (!TryValidarUidSeguro(uid, out var uidSeguro))
        {
            return new ResultadoPersistenciaComprobante(
                false, null, false, null, 0,
                "La sesión de usuario no es válida para almacenar comprobantes.");
        }

        if (string.IsNullOrWhiteSpace(rutaOrigenCruda))
        {
            return new ResultadoPersistenciaComprobante(
                false, null, false, null, 0,
                "La ruta de la imagen del comprobante está vacía.");
        }

        if (PerteneceADirectorioPermanenteDeOtroUsuario(rutaOrigenCruda, uidSeguro))
        {
            return new ResultadoPersistenciaComprobante(
                false, null, false, null, 0,
                "La imagen del comprobante pertenece a otro usuario y no puede utilizarse.");
        }

        // Si ya está en almacenamiento permanente válido del mismo usuario, validar integridad y retornar idempotentemente.
        if (EsRutaPermanenteValidaParaUsuario(rutaOrigenCruda, uidSeguro, out var rutaPermanenteExistente))
        {
            if (!TryValidarArchivoImagenReal(rutaPermanenteExistente, out _, out long tamPerm, out string errPerm))
            {
                return new ResultadoPersistenciaComprobante(false, null, false, null, 0, errPerm);
            }

            string shaPerm = await CalcularSha256ArchivoAsync(rutaPermanenteExistente, cancellationToken).ConfigureAwait(false);
            return new ResultadoPersistenciaComprobante(true, rutaPermanenteExistente, true, shaPerm, tamPerm, null);
        }

        var directoriosOrigen = ObtenerDirectoriosOrigenAutorizados();
        if (!TryResolverRutaEnDirectoriosAutorizados(rutaOrigenCruda, directoriosOrigen, exigirExistenciaArchivo: false, out var rutaOrigenCanonizada))
        {
            return new ResultadoPersistenciaComprobante(
                false, null, false, null, 0,
                "La ruta de la imagen del comprobante no corresponde a un directorio autorizado de la aplicación.");
        }

        if (!File.Exists(rutaOrigenCanonizada))
        {
            return new ResultadoPersistenciaComprobante(
                false, null, false, null, 0,
                "El archivo de imagen del comprobante ya no existe en el origen.",
                ArchivoOrigenNoEncontrado: true);
        }

        if (!TryResolverRutaEnDirectoriosAutorizados(rutaOrigenCanonizada, directoriosOrigen, exigirExistenciaArchivo: true, out rutaOrigenCanonizada))
        {
            return new ResultadoPersistenciaComprobante(
                false, null, false, null, 0,
                "El archivo de origen del comprobante no supera las validaciones de seguridad o tamaño.");
        }

        if (!TryValidarArchivoImagenReal(rutaOrigenCanonizada, out string extensionValidada, out long tamanoOrigen, out string errorImagen))
        {
            return new ResultadoPersistenciaComprobante(false, null, false, null, 0, errorImagen);
        }

        cancellationToken.ThrowIfCancellationRequested();

        if (!TryPrepararDirectorioPermanenteSeguro(uidSeguro, out string dirUsuarioCanon, out string errorDir))
        {
            return new ResultadoPersistenciaComprobante(false, null, false, null, 0, errorDir);
        }

        long? espacioLibre = ConsultarEspacioLibreSeguro(dirUsuarioCanon);
        long requerido = checked(tamanoOrigen + MargenEspacioLibreMinimoBytes);
        if (espacioLibre.HasValue && espacioLibre.Value < requerido)
        {
            Debug.WriteLine($"[H001-STORAGE] Espacio libre insuficiente para persistir comprobante (disponible={espacioLibre.Value}, requerido={requerido}).");
            return new ResultadoPersistenciaComprobante(
                false, null, false, null, 0,
                "No hay espacio disponible suficiente en el dispositivo para guardar el comprobante de forma permanente.");
        }

        string idUnico = $"comp_{Guid.NewGuid():N}";
        string rutaTemp = Path.Combine(dirUsuarioCanon, $"{idUnico}.tmp");
        string rutaDefinitiva = Path.Combine(dirUsuarioCanon, $"{idUnico}{extensionValidada}");

        try
        {
            byte[] hashOrigen;
            long bytesCopiados = 0;

            using (var origen = new FileStream(rutaOrigenCanonizada, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
            using (var destino = new FileStream(rutaTemp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                var buffer = new byte[81920];
                int leidos;
                while ((leidos = await origen.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
                {
                    bytesCopiados += leidos;
                    if (bytesCopiados > TamanoMaximoComprobanteBytes)
                    {
                        throw new InvalidOperationException("El archivo del comprobante excede el tamaño máximo autorizado.");
                    }

                    sha.AppendData(buffer, 0, leidos);
                    await destino.WriteAsync(buffer, 0, leidos, cancellationToken).ConfigureAwait(false);
                }

                await destino.FlushAsync(cancellationToken).ConfigureAwait(false);
                destino.Flush(flushToDisk: true);
                hashOrigen = sha.GetHashAndReset();
            }

            if (bytesCopiados != tamanoOrigen || bytesCopiados < TamanoMinimoComprobanteBytes)
            {
                EliminarArchivoTemporalSeguro(rutaTemp);
                return new ResultadoPersistenciaComprobante(
                    false, null, false, null, 0,
                    "El tamaño del comprobante copiado no coincide con el archivo original.");
            }

            // Verificar independientemente tamaño y SHA-256 del archivo destino antes de publicarlo.
            var infoTemp = new FileInfo(rutaTemp);
            if (!infoTemp.Exists || EsEnlaceOReparsePoint(infoTemp) || infoTemp.Length != bytesCopiados)
            {
                EliminarArchivoTemporalSeguro(rutaTemp);
                return new ResultadoPersistenciaComprobante(
                    false, null, false, null, 0,
                    "No se pudo verificar la integridad del archivo temporal del comprobante.");
            }

            byte[] hashDestino = await CalcularSha256BytesAsync(rutaTemp, cancellationToken).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(hashOrigen, hashDestino))
            {
                EliminarArchivoTemporalSeguro(rutaTemp);
                return new ResultadoPersistenciaComprobante(
                    false, null, false, null, 0,
                    "La verificación SHA-256 del comprobante copiado no coincide con el original.");
            }

            cancellationToken.ThrowIfCancellationRequested();

            // Publicación atómica dentro del mismo volumen (AppDataDirectory/comprobantes/{uid}).
            File.Move(rutaTemp, rutaDefinitiva, overwrite: false);

            var infoFinal = new FileInfo(rutaDefinitiva);
            if (!infoFinal.Exists || EsEnlaceOReparsePoint(infoFinal) || infoFinal.Length != bytesCopiados)
            {
                return new ResultadoPersistenciaComprobante(
                    false, null, false, null, 0,
                    "No se pudo confirmar la publicación definitiva del comprobante.");
            }

            string shaHex = Convert.ToHexString(hashDestino);
            return new ResultadoPersistenciaComprobante(true, rutaDefinitiva, false, shaHex, bytesCopiados, null);
        }
        catch (OperationCanceledException)
        {
            EliminarArchivoTemporalSeguro(rutaTemp);
            throw;
        }
        catch (UnauthorizedAccessException ex)
        {
            EliminarArchivoTemporalSeguro(rutaTemp);
            Debug.WriteLine($"[H001-STORAGE] Error de permisos persistiendo comprobante: {ex.GetType().Name}");
            return new ResultadoPersistenciaComprobante(
                false, null, false, null, 0,
                "No se cuenta con permisos suficientes para guardar el comprobante en el almacenamiento permanente.");
        }
        catch (DirectoryNotFoundException ex)
        {
            EliminarArchivoTemporalSeguro(rutaTemp);
            Debug.WriteLine($"[H001-STORAGE] Error de ruta persistiendo comprobante: {ex.GetType().Name}");
            return new ResultadoPersistenciaComprobante(
                false, null, false, null, 0,
                "La ruta de destino del comprobante no está disponible en el dispositivo.");
        }
        catch (PathTooLongException ex)
        {
            EliminarArchivoTemporalSeguro(rutaTemp);
            Debug.WriteLine($"[H001-STORAGE] Error de longitud de ruta persistiendo comprobante: {ex.GetType().Name}");
            return new ResultadoPersistenciaComprobante(
                false, null, false, null, 0,
                "La ruta de destino del comprobante excede el límite permitido por el sistema.");
        }
        catch (IOException ex)
        {
            EliminarArchivoTemporalSeguro(rutaTemp);
            if (EsErrorEspacioInsuficiente(ex))
            {
                Debug.WriteLine($"[H001-STORAGE] Error real de espacio insuficiente durante escritura: {ex.GetType().Name}");
                return new ResultadoPersistenciaComprobante(
                    false, null, false, null, 0,
                    "No hay espacio disponible suficiente en el dispositivo para guardar el comprobante de forma permanente.");
            }

            Debug.WriteLine($"[H001-STORAGE] Error E/S persistiendo comprobante: {ex.GetType().Name}");
            return new ResultadoPersistenciaComprobante(
                false, null, false, null, 0,
                "No se pudo copiar la imagen del comprobante al almacenamiento permanente.");
        }
        catch (Exception ex)
        {
            EliminarArchivoTemporalSeguro(rutaTemp);
            Debug.WriteLine($"[H001-STORAGE] Error inesperado persistiendo comprobante: {ex.GetType().Name}");
            return new ResultadoPersistenciaComprobante(
                false, null, false, null, 0,
                "No se pudo almacenar el comprobante de forma permanente.");
        }
    }

    /// <summary>
    /// Compensa un archivo recién creado que NO quedó referenciado en SQLite.
    /// Jamás elimina archivos fuera de AppDataDirectory/comprobantes/{uid}.
    /// </summary>
    public bool IntentarLimpiarArchivoNuevoNoReferenciado(string? rutaArchivoNuevo, string uid)
    {
        if (string.IsNullOrWhiteSpace(rutaArchivoNuevo) || !TryValidarUidSeguro(uid, out var uidSeguro))
            return false;

        try
        {
            if (!EsRutaPermanenteValidaParaUsuario(rutaArchivoNuevo, uidSeguro, out var rutaCanon))
                return false;

            var info = new FileInfo(rutaCanon);
            if (!info.Exists || EsEnlaceOReparsePoint(info))
                return false;

            File.Delete(rutaCanon);
            return !File.Exists(rutaCanon);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[H001-RECUPERACION] No se pudo limpiar archivo no referenciado ({ex.GetType().Name}).");
            return false;
        }
    }

    private static void EliminarArchivoTemporalSeguro(string rutaTemp)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(rutaTemp) && File.Exists(rutaTemp))
            {
                var info = new FileInfo(rutaTemp);
                if (!EsEnlaceOReparsePoint(info))
                {
                    File.Delete(rutaTemp);
                }
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[H001-RECUPERACION] No se pudo limpiar temporal ({ex.GetType().Name}).");
        }
    }

    private bool TryPrepararDirectorioPermanenteSeguro(string uidSeguro, out string dirUsuarioCanon, out string mensajeError)
    {
        dirUsuarioCanon = string.Empty;
        mensajeError = string.Empty;

        var appData = _obtenerAppDataDirectory();
        if (string.IsNullOrWhiteSpace(appData))
        {
            mensajeError = "No está disponible el directorio permanente de datos de la aplicación.";
            return false;
        }

        try
        {
            var appDataCanon = Path.GetFullPath(appData).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            Directory.CreateDirectory(appDataCanon);
            var appDataInfo = new DirectoryInfo(appDataCanon);
            if (!appDataInfo.Exists || EsEnlaceOReparsePoint(appDataInfo))
            {
                mensajeError = "El directorio base de datos de la aplicación no es seguro.";
                return false;
            }

            var raizComprobantes = Path.Combine(appDataCanon, SubdirectorioComprobantes);
            Directory.CreateDirectory(raizComprobantes);
            var raizInfo = new DirectoryInfo(raizComprobantes);
            if (!raizInfo.Exists || EsEnlaceOReparsePoint(raizInfo))
            {
                mensajeError = "El directorio permanente de comprobantes presenta una redirección no autorizada.";
                return false;
            }

            var dirUsuario = Path.Combine(raizComprobantes, uidSeguro);
            Directory.CreateDirectory(dirUsuario);
            var usuarioInfo = new DirectoryInfo(dirUsuario);
            if (!usuarioInfo.Exists || EsEnlaceOReparsePoint(usuarioInfo))
            {
                mensajeError = "El directorio de comprobantes del usuario presenta una redirección no autorizada.";
                return false;
            }

            dirUsuarioCanon = Path.GetFullPath(dirUsuario).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[H001-STORAGE] Error preparando directorio permanente: {ex.GetType().Name}");
            mensajeError = "No se pudo preparar el directorio permanente de comprobantes.";
            return false;
        }
    }

    private IReadOnlyList<string> ObtenerDirectoriosTemporalesAutorizados()
    {
        var directorios = new List<string>(SubdirectoriosCachePermitidos.Length + 2);
        var cacheDir = _obtenerCacheDirectory();
        if (!string.IsNullOrWhiteSpace(cacheDir))
        {
            foreach (var sub in SubdirectoriosCachePermitidos)
            {
                directorios.Add(Path.Combine(cacheDir, sub));
            }
        }

        var appDataDir = _obtenerAppDataDirectory();
        if (!string.IsNullOrWhiteSpace(appDataDir))
        {
            directorios.Add(Path.Combine(appDataDir, "scanit_captures"));
            directorios.Add(Path.Combine(appDataDir, "scanit_preprocessed"));
        }

        return directorios;
    }

    private IReadOnlyList<string> ObtenerDirectoriosOrigenAutorizados()
    {
        var directorios = new List<string>(SubdirectoriosCachePermitidos.Length + SubdirectoriosAppDataOrigenPermitidos.Length);

        var cacheDir = _obtenerCacheDirectory();
        if (!string.IsNullOrWhiteSpace(cacheDir))
        {
            foreach (var sub in SubdirectoriosCachePermitidos)
            {
                directorios.Add(Path.Combine(cacheDir, sub));
            }
        }

        var appDataDir = _obtenerAppDataDirectory();
        if (!string.IsNullOrWhiteSpace(appDataDir))
        {
            foreach (var sub in SubdirectoriosAppDataOrigenPermitidos)
            {
                directorios.Add(Path.Combine(appDataDir, sub));
            }
        }

        return directorios;
    }

    private static bool TryResolverRutaEnDirectoriosAutorizados(
        string? rutaCruda,
        IReadOnlyList<string> directoriosAutorizados,
        bool exigirExistenciaArchivo,
        out string rutaCanonizada)
    {
        rutaCanonizada = string.Empty;

        if (string.IsNullOrWhiteSpace(rutaCruda) || directoriosAutorizados is null || directoriosAutorizados.Count == 0)
            return false;

        var rutaLimpia = rutaCruda.Trim();
        if (rutaLimpia.Length == 0 ||
            rutaLimpia.IndexOf('\0') >= 0 ||
            rutaLimpia.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return false;
        }

        // Rechazar rutas UNC, prefijos de dispositivo Windows (\\?\, \\.\, \??\) o esquemas URI
        if (rutaLimpia.StartsWith(@"\\", StringComparison.Ordinal) ||
            rutaLimpia.StartsWith("//", StringComparison.Ordinal) ||
            rutaLimpia.StartsWith(@"\??\", StringComparison.Ordinal))
        {
            return false;
        }

        if (rutaLimpia.Contains("://", StringComparison.Ordinal))
            return false;

        // En Windows rechazar Alternate Data Streams (':' fuera de la unidad C:)
        if (OperatingSystem.IsWindows())
        {
            int indicePrimerDosPuntos = rutaLimpia.IndexOf(':');
            if (indicePrimerDosPuntos >= 0)
            {
                bool esUnidadValida = indicePrimerDosPuntos == 1 && char.IsLetter(rutaLimpia[0]);
                bool tieneOtroDosPuntos = rutaLimpia.IndexOf(':', indicePrimerDosPuntos + 1) >= 0;
                if (!esUnidadValida || tieneOtroDosPuntos)
                    return false;
            }
        }
        else if (rutaLimpia.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        if (!Path.IsPathFullyQualified(rutaLimpia) || ContieneSegmentosNoPermitidos(rutaLimpia))
            return false;

        string candidatoCanonico;
        try
        {
            candidatoCanonico = Path.GetFullPath(rutaLimpia);
        }
        catch
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(candidatoCanonico))
            return false;

        var nombreArchivo = Path.GetFileName(candidatoCanonico);
        if (string.IsNullOrWhiteSpace(nombreArchivo) ||
            nombreArchivo.EndsWith('.') ||
            nombreArchivo.EndsWith(' ') ||
            nombreArchivo.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        var extension = Path.GetExtension(candidatoCanonico);
        if (string.IsNullOrWhiteSpace(extension) || !ExtensionesImagenPermitidas.Contains(extension))
            return false;

        var comparacion = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (var directorio in directoriosAutorizados)
        {
            if (string.IsNullOrWhiteSpace(directorio))
                continue;

            string dirCanonico;
            try
            {
                dirCanonico = Path.GetFullPath(directorio)
                    .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(dirCanonico))
                continue;

            string prefijoAutorizado = dirCanonico + Path.DirectorySeparatorChar;
            if (candidatoCanonico.Length <= prefijoAutorizado.Length ||
                !candidatoCanonico.StartsWith(prefijoAutorizado, comparacion))
            {
                continue;
            }

            if (exigirExistenciaArchivo)
            {
                if (!VerificarSinRedireccionEnComponentes(dirCanonico, candidatoCanonico))
                    return false;
            }
            else if (Directory.Exists(dirCanonico) && EsEnlaceOReparsePoint(new DirectoryInfo(dirCanonico)))
            {
                return false;
            }

            rutaCanonizada = candidatoCanonico;
            return true;
        }

        return false;
    }

    private static bool ContieneSegmentosNoPermitidos(string ruta)
    {
        var segmentos = ruta.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.None);
        foreach (var segmento in segmentos)
        {
            if (segmento == ".." || segmento == ".")
                return true;
        }

        return false;
    }

    private static bool VerificarSinRedireccionEnComponentes(string directorioAutorizadoCanonico, string rutaArchivoCanonizada)
    {
        try
        {
            var dirBaseInfo = new DirectoryInfo(directorioAutorizadoCanonico);
            if (!dirBaseInfo.Exists || EsEnlaceOReparsePoint(dirBaseInfo))
                return false;

            string rutaRelativa = rutaArchivoCanonizada[(directorioAutorizadoCanonico.Length + 1)..];
            if (string.IsNullOrWhiteSpace(rutaRelativa))
                return false;

            var segmentos = rutaRelativa.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries);

            if (segmentos.Length == 0)
                return false;

            string rutaActual = directorioAutorizadoCanonico;
            for (int i = 0; i < segmentos.Length - 1; i++)
            {
                rutaActual = Path.Combine(rutaActual, segmentos[i]);
                var dirIntermedio = new DirectoryInfo(rutaActual);
                if (!dirIntermedio.Exists || EsEnlaceOReparsePoint(dirIntermedio))
                    return false;
            }

            var archivoInfo = new FileInfo(rutaArchivoCanonizada);
            if (!archivoInfo.Exists)
                return false;

            var atributos = archivoInfo.Attributes;
            if ((atributos & FileAttributes.Directory) != 0 ||
                (atributos & FileAttributes.Device) != 0)
            {
                return false;
            }

            if (EsEnlaceOReparsePoint(archivoInfo))
                return false;

            return archivoInfo.Length >= TamanoMinimoComprobanteBytes &&
                   archivoInfo.Length <= TamanoMaximoComprobanteBytes;
        }
        catch
        {
            return false;
        }
    }

    private static bool EsEnlaceOReparsePoint(FileSystemInfo info)
    {
        try
        {
            if (!info.Exists)
                return true;

            if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
                return true;

            if (!string.IsNullOrEmpty(info.LinkTarget))
                return true;

            var destinoFinal = info.ResolveLinkTarget(returnFinalTarget: true);
            if (destinoFinal is not null)
                return true;

            return false;
        }
        catch
        {
            return true;
        }
    }

    public static bool TryValidarArchivoImagenReal(
        string rutaArchivo,
        out string extensionValidada,
        out long tamanoBytes,
        out string mensajeError)
    {
        extensionValidada = string.Empty;
        tamanoBytes = 0;
        mensajeError = string.Empty;

        try
        {
            var info = new FileInfo(rutaArchivo);
            if (!info.Exists || EsEnlaceOReparsePoint(info))
            {
                mensajeError = "El archivo de imagen no existe o no es seguro.";
                return false;
            }

            tamanoBytes = info.Length;
            if (tamanoBytes < TamanoMinimoComprobanteBytes)
            {
                mensajeError = "El archivo del comprobante está vacío o corrupto.";
                return false;
            }

            if (tamanoBytes > TamanoMaximoComprobanteBytes)
            {
                mensajeError = "La imagen del comprobante excede el límite máximo de 16 MB.";
                return false;
            }

            using var stream = new FileStream(rutaArchivo, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (!TryValidarContenidoYDimensionesImagen(stream, out extensionValidada, out int ancho, out int alto))
            {
                mensajeError = "El archivo no corresponde a una imagen válida admitida (JPG, PNG, WEBP o BMP).";
                return false;
            }

            if (ancho <= 0 || alto <= 0 ||
                ancho > DimensionMaximaPixeles || alto > DimensionMaximaPixeles ||
                (long)ancho * alto > PixelesMaximosTotales)
            {
                mensajeError = "Las dimensiones de la imagen del comprobante exceden los límites permitidos.";
                return false;
            }

            return true;
        }
        catch
        {
            mensajeError = "No se pudo validar el formato real de la imagen del comprobante.";
            return false;
        }
    }

    private static bool TryValidarContenidoYDimensionesImagen(
        Stream stream,
        out string extensionValidada,
        out int ancho,
        out int alto)
    {
        extensionValidada = string.Empty;
        ancho = 0;
        alto = 0;

        var cabecera = new byte[32];
        int leidos = stream.Read(cabecera, 0, cabecera.Length);
        if (leidos < TamanoMinimoComprobanteBytes)
            return false;

        // PNG: 89 50 4E 47 0D 0A 1A 0A + IHDR (ancho/alto en bytes 16..23)
        if (leidos >= 24 &&
            cabecera[0] == 0x89 && cabecera[1] == 0x50 && cabecera[2] == 0x4E && cabecera[3] == 0x47 &&
            cabecera[4] == 0x0D && cabecera[5] == 0x0A && cabecera[6] == 0x1A && cabecera[7] == 0x0A &&
            cabecera[12] == (byte)'I' && cabecera[13] == (byte)'H' && cabecera[14] == (byte)'D' && cabecera[15] == (byte)'R')
        {
            ancho = BinaryPrimitives.ReadInt32BigEndian(cabecera.AsSpan(16, 4));
            alto = BinaryPrimitives.ReadInt32BigEndian(cabecera.AsSpan(20, 4));
            extensionValidada = ".png";
            return ancho > 0 && alto > 0;
        }

        // JPEG: FF D8 FF -> localizar marcador SOF para leer dimensiones reales
        if (cabecera[0] == 0xFF && cabecera[1] == 0xD8 && cabecera[2] == 0xFF)
        {
            extensionValidada = ".jpg";
            stream.Position = 2;
            return TryLeerDimensionesJpeg(stream, out ancho, out alto);
        }

        // WEBP: RIFF....WEBP + chunk VP8 / VP8L / VP8X
        if (leidos >= 30 &&
            cabecera[0] == (byte)'R' && cabecera[1] == (byte)'I' && cabecera[2] == (byte)'F' && cabecera[3] == (byte)'F' &&
            cabecera[8] == (byte)'W' && cabecera[9] == (byte)'E' && cabecera[10] == (byte)'B' && cabecera[11] == (byte)'P')
        {
            extensionValidada = ".webp";
            return TryLeerDimensionesWebp(cabecera.AsSpan(0, leidos), out ancho, out alto);
        }

        // BMP: BM + cabecera DIB válida
        if (leidos >= 26 && cabecera[0] == (byte)'B' && cabecera[1] == (byte)'M')
        {
            int dibSize = BinaryPrimitives.ReadInt32LittleEndian(cabecera.AsSpan(14, 4));
            if (dibSize == 12)
            {
                ancho = BinaryPrimitives.ReadUInt16LittleEndian(cabecera.AsSpan(18, 2));
                alto = BinaryPrimitives.ReadUInt16LittleEndian(cabecera.AsSpan(20, 2));
                extensionValidada = ".bmp";
                return ancho > 0 && alto > 0;
            }

            if (dibSize is 40 or 52 or 56 or 108 or 124)
            {
                ancho = BinaryPrimitives.ReadInt32LittleEndian(cabecera.AsSpan(18, 4));
                alto = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(cabecera.AsSpan(22, 4)));
                extensionValidada = ".bmp";
                return ancho > 0 && alto > 0;
            }
        }

        return false;
    }

    private static bool TryLeerDimensionesJpeg(Stream stream, out int ancho, out int alto)
    {
        ancho = 0;
        alto = 0;

        var lenBuf = new byte[2];
        var sofBuf = new byte[5];
        int segmentosRevisados = 0;

        while (segmentosRevisados++ < 4096)
        {
            int b = stream.ReadByte();
            if (b == -1)
                return false;

            if (b != 0xFF)
                continue;

            int marker;
            do
            {
                marker = stream.ReadByte();
                if (marker == -1)
                    return false;
            }
            while (marker == 0xFF);

            if (marker == 0x00 || (marker >= 0xD0 && marker <= 0xD7) || marker == 0x01)
                continue;

            if (marker == 0xD9 || marker == 0xDA) // EOI o SOS sin SOF previo
                return false;

            if (stream.Read(lenBuf, 0, 2) != 2)
                return false;

            int segmentLength = BinaryPrimitives.ReadUInt16BigEndian(lenBuf);
            if (segmentLength < 2)
                return false;

            bool esSof = (marker >= 0xC0 && marker <= 0xC3) ||
                         (marker >= 0xC5 && marker <= 0xC7) ||
                         (marker >= 0xC9 && marker <= 0xCB) ||
                         (marker >= 0xCD && marker <= 0xCF);

            if (esSof)
            {
                if (segmentLength < 7 || stream.Read(sofBuf, 0, 5) != 5)
                    return false;

                alto = BinaryPrimitives.ReadUInt16BigEndian(sofBuf.AsSpan(1, 2));
                ancho = BinaryPrimitives.ReadUInt16BigEndian(sofBuf.AsSpan(3, 2));
                return ancho > 0 && alto > 0;
            }

            long siguientePos = stream.Position + (segmentLength - 2);
            if (siguientePos > stream.Length)
                return false;
            stream.Position = siguientePos;
        }

        return false;
    }

    private static bool TryLeerDimensionesWebp(ReadOnlySpan<byte> cabecera, out int ancho, out int alto)
    {
        ancho = 0;
        alto = 0;

        if (cabecera.Length < 30)
            return false;

        // VP8X (extended)
        if (cabecera[12] == (byte)'V' && cabecera[13] == (byte)'P' && cabecera[14] == (byte)'8' && cabecera[15] == (byte)'X')
        {
            ancho = 1 + (cabecera[24] | (cabecera[25] << 8) | (cabecera[26] << 16));
            alto = 1 + (cabecera[27] | (cabecera[28] << 8) | (cabecera[29] << 16));
            return ancho > 0 && alto > 0;
        }

        // VP8L (lossless)
        if (cabecera[12] == (byte)'V' && cabecera[13] == (byte)'P' && cabecera[14] == (byte)'8' && cabecera[15] == (byte)'L' &&
            cabecera[20] == 0x2F)
        {
            uint bits = BinaryPrimitives.ReadUInt32LittleEndian(cabecera.Slice(21, 4));
            ancho = (int)((bits & 0x3FFF) + 1);
            alto = (int)(((bits >> 14) & 0x3FFF) + 1);
            return ancho > 0 && alto > 0;
        }

        // VP8 (lossy)
        if (cabecera[12] == (byte)'V' && cabecera[13] == (byte)'P' && cabecera[14] == (byte)'8' && cabecera[15] == (byte)' ' &&
            cabecera[23] == 0x9D && cabecera[24] == 0x01 && cabecera[25] == 0x2A)
        {
            ancho = BinaryPrimitives.ReadUInt16LittleEndian(cabecera.Slice(26, 2)) & 0x3FFF;
            alto = BinaryPrimitives.ReadUInt16LittleEndian(cabecera.Slice(28, 2)) & 0x3FFF;
            return ancho > 0 && alto > 0;
        }

        return false;
    }

    public static async Task<string> CalcularSha256ArchivoAsync(string rutaArchivo, CancellationToken cancellationToken = default)
    {
        var hash = await CalcularSha256BytesAsync(rutaArchivo, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private static async Task<byte[]> CalcularSha256BytesAsync(string rutaArchivo, CancellationToken cancellationToken)
    {
        using var stream = new FileStream(rutaArchivo, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        int leidos;
        while ((leidos = await stream.ReadAsync(buffer, 0, buffer.Length, cancellationToken).ConfigureAwait(false)) > 0)
        {
            sha.AppendData(buffer, 0, leidos);
        }

        return sha.GetHashAndReset();
    }
}
