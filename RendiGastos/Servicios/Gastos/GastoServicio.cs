using System.Collections.Concurrent;
using System.Threading;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Modelos.Rendiciones;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.BaseDatos;
using SQLite;

namespace RendiGastos.Servicios.Gastos;

public sealed record InstantaneaConcurrenciaGasto(
    string Id,
    string UsuarioId,
    string Descripcion,
    decimal Monto,
    string Moneda,
    DateTime Fecha,
    string CategoriaGastoId,
    string Estado,
    string? RendicionId,
    string? ComprobanteId,
    bool OrigenScanit,
    string? RendicionEstado,
    string? ComprobanteTipo,
    string? ComprobanteRuc,
    string? ComprobanteSerieNumero,
    decimal ComprobanteSubtotal,
    decimal ComprobanteIgv,
    decimal ComprobanteTotal,
    string? ComprobanteImagenRuta)
{
    public static InstantaneaConcurrenciaGasto DesdeGasto(Gasto gasto, string? rendicionEstado = null)
    {
        ArgumentNullException.ThrowIfNull(gasto);

        return new InstantaneaConcurrenciaGasto(
            Id: gasto.Id ?? string.Empty,
            UsuarioId: gasto.UsuarioId ?? string.Empty,
            Descripcion: gasto.Descripcion ?? string.Empty,
            Monto: gasto.Monto,
            Moneda: gasto.Moneda ?? string.Empty,
            Fecha: gasto.Fecha,
            CategoriaGastoId: gasto.CategoriaGastoId ?? string.Empty,
            Estado: gasto.Estado ?? string.Empty,
            RendicionId: gasto.RendicionId,
            ComprobanteId: gasto.ComprobanteId,
            OrigenScanit: gasto.OrigenScanit,
            RendicionEstado: rendicionEstado,
            ComprobanteTipo: gasto.Comprobante?.TipoComprobante,
            ComprobanteRuc: gasto.Comprobante?.RucEmisor,
            ComprobanteSerieNumero: gasto.Comprobante?.SerieNumero,
            ComprobanteSubtotal: gasto.Comprobante?.Subtotal ?? 0m,
            ComprobanteIgv: gasto.Comprobante?.Igv ?? 0m,
            ComprobanteTotal: gasto.Comprobante?.Total ?? 0m,
            ComprobanteImagenRuta: gasto.Comprobante?.ImagenRuta);
    }
}

public sealed record SolicitudActualizacionGasto(
    string GastoId,
    string Descripcion,
    decimal Monto,
    string Moneda,
    DateTime Fecha,
    string CategoriaGastoId,
    string TipoComprobante,
    string RucEmisor,
    string SerieNumero,
    bool DescartarDesgloseTributario = false,
    InstantaneaConcurrenciaGasto? InstantaneaEsperada = null);

public class GastoServicio : IGastoServicio
{
    private const decimal ImporteMaximoGasto = 999999999.99m;
    private readonly SqliteServicio _sqlite;
    private readonly IAutenticacionServicio _autenticacion;
    private readonly AlmacenamientoComprobantesServicio _almacenamientoComprobantes;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locksMigracionPorUsuario = new(StringComparer.Ordinal);
    private readonly object _migracionSync = new();
    private CancellationTokenSource? _ctsMigracionActiva;
    private string? _ultimoUidMigracionProgramada;
    private long _ultimaGenMigracionProgramada;
    private string? _ultimoError;

    private sealed class ReglaNegocioGastoException : Exception
    {
        public ReglaNegocioGastoException(string message) : base(message) { }
    }

    public GastoServicio(
        SqliteServicio sqlite,
        IAutenticacionServicio autenticacion,
        AlmacenamientoComprobantesServicio? almacenamientoComprobantes = null)
    {
        _sqlite = sqlite ?? throw new ArgumentNullException(nameof(sqlite));
        _autenticacion = autenticacion ?? throw new ArgumentNullException(nameof(autenticacion));
        _almacenamientoComprobantes = almacenamientoComprobantes ?? new AlmacenamientoComprobantesServicio();

        if (_autenticacion is AutenticacionServicio authConcreto)
        {
            authConcreto.SesionCambiada += OnSesionCambiadaMigracion;
        }
    }

    private void OnSesionCambiadaMigracion()
    {
        CancellationTokenSource? ctsAnterior;
        lock (_migracionSync)
        {
            ctsAnterior = _ctsMigracionActiva;
            _ctsMigracionActiva = null;
            _ultimoUidMigracionProgramada = null;
            _ultimaGenMigracionProgramada = 0;
        }

        try
        {
            ctsAnterior?.Cancel();
        }
        catch
        {
            // Ignorar si ya fue liberado.
        }
    }

    public string? UltimoError => _ultimoError;

    private readonly object _borradorSync = new();
    private Gasto? _borradorScanit;
    private string? _borradorUid;
    private long _borradorGeneracionSesion;

    public Gasto? BorradorScanit
    {
        get
        {
            lock (_borradorSync)
            {
                if (_borradorScanit is null)
                    return null;

                if (_autenticacion is AutenticacionServicio authConcreto)
                {
                    if (!authConcreto.EsSesionVigente(_borradorGeneracionSesion, _borradorUid))
                    {
                        LimpiarBorradorBloqueado();
                        return null;
                    }

                    return _borradorScanit;
                }

                var uidActual = _autenticacion.ObtenerUidActual();
                if (string.IsNullOrWhiteSpace(uidActual) ||
                    string.Equals(uidActual, "usuario_local", StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(_borradorUid, uidActual, StringComparison.Ordinal))
                {
                    LimpiarBorradorBloqueado();
                    return null;
                }

                return _borradorScanit;
            }
        }
        set
        {
            lock (_borradorSync)
            {
                if (value is null)
                {
                    LimpiarBorradorBloqueado();
                    return;
                }

                if (_autenticacion is AutenticacionServicio authConcreto)
                {
                    var (generacion, uid) = authConcreto.ObtenerInstantaneaSesion();
                    if (!authConcreto.EsSesionVigente(generacion, uid))
                    {
                        LimpiarBorradorBloqueado();
                        return;
                    }

                    _borradorScanit = value;
                    _borradorUid = uid;
                    _borradorGeneracionSesion = generacion;
                    return;
                }

                var uidActual = _autenticacion.ObtenerUidActual();
                if (string.IsNullOrWhiteSpace(uidActual) ||
                    string.Equals(uidActual, "usuario_local", StringComparison.OrdinalIgnoreCase))
                {
                    LimpiarBorradorBloqueado();
                    return;
                }

                _borradorScanit = value;
                _borradorUid = uidActual;
                _borradorGeneracionSesion = 0;
            }
        }
    }

    public bool TryEstablecerBorradorScanit(Gasto? borrador, long generacionEsperada, string? uidEsperado)
    {
        if (string.IsNullOrWhiteSpace(uidEsperado) ||
            string.Equals(uidEsperado, "usuario_local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        lock (_borradorSync)
        {
            if (_autenticacion is AutenticacionServicio authConcreto)
            {
                if (!authConcreto.EsSesionVigente(generacionEsperada, uidEsperado))
                {
                    return false;
                }

                if (borrador is null)
                {
                    if (_borradorGeneracionSesion == generacionEsperada &&
                        string.Equals(_borradorUid, uidEsperado, StringComparison.Ordinal))
                    {
                        LimpiarBorradorBloqueado();
                    }
                    return true;
                }

                _borradorScanit = borrador;
                _borradorUid = uidEsperado;
                _borradorGeneracionSesion = generacionEsperada;
                return true;
            }

            var uidActual = _autenticacion.ObtenerUidActual();
            if (!string.Equals(uidActual, uidEsperado, StringComparison.Ordinal))
            {
                return false;
            }

            if (borrador is null)
            {
                if (string.Equals(_borradorUid, uidEsperado, StringComparison.Ordinal))
                {
                    LimpiarBorradorBloqueado();
                }
                return true;
            }

            _borradorScanit = borrador;
            _borradorUid = uidEsperado;
            _borradorGeneracionSesion = 0;
            return true;
        }
    }

    public bool TryConsumirBorradorScanit(long generacionEsperada, string? uidEsperado, out Gasto? borrador)
    {
        borrador = null;
        if (string.IsNullOrWhiteSpace(uidEsperado) ||
            string.Equals(uidEsperado, "usuario_local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        lock (_borradorSync)
        {
            if (_borradorScanit is null)
                return false;

            if (_autenticacion is AutenticacionServicio authConcreto)
            {
                if (!authConcreto.EsSesionVigente(_borradorGeneracionSesion, _borradorUid))
                {
                    LimpiarBorradorBloqueado();
                    return false;
                }

                if (!authConcreto.EsSesionVigente(generacionEsperada, uidEsperado) ||
                    _borradorGeneracionSesion != generacionEsperada ||
                    !string.Equals(_borradorUid, uidEsperado, StringComparison.Ordinal))
                {
                    return false;
                }

                borrador = _borradorScanit;
                LimpiarBorradorBloqueado();
                return true;
            }

            var uidActual = _autenticacion.ObtenerUidActual();
            if (string.IsNullOrWhiteSpace(uidActual) ||
                string.Equals(uidActual, "usuario_local", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(_borradorUid, uidActual, StringComparison.Ordinal))
            {
                LimpiarBorradorBloqueado();
                return false;
            }

            if (!string.Equals(uidActual, uidEsperado, StringComparison.Ordinal))
            {
                return false;
            }

            borrador = _borradorScanit;
            LimpiarBorradorBloqueado();
            return true;
        }
    }

    private void LimpiarBorradorBloqueado()
    {
        _borradorScanit = null;
        _borradorUid = null;
        _borradorGeneracionSesion = 0;
    }

    private async Task<string?> ObtenerUidUsuarioActualAsync()
    {
        var uid = _autenticacion.ObtenerUidActual();
        if (string.IsNullOrWhiteSpace(uid))
        {
            var sesion = await _autenticacion.RestaurarSesionAsync();
            uid = sesion?.Uid ?? _autenticacion.ObtenerUidActual();
        }

        if (string.IsNullOrWhiteSpace(uid) ||
            string.Equals(uid, "usuario_local", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return uid;
    }

    private static string GenerarId() => Guid.NewGuid().ToString("N");

    private static bool IntentarNormalizarMoneda(string? monedaEntrada, out string monedaNormalizada, out string simboloNormalizado)
    {
        var limpio = monedaEntrada?.Trim().ToUpperInvariant() ?? string.Empty;
        if (limpio == "PEN" || limpio == "S/" || limpio == "S/." || limpio == "SOLES")
        {
            monedaNormalizada = "PEN";
            simboloNormalizado = "S/";
            return true;
        }

        if (limpio == "USD" || limpio == "$" || limpio == "US$" || limpio == "DOLARES" || limpio == "DÓLARES")
        {
            monedaNormalizada = "USD";
            simboloNormalizado = "$";
            return true;
        }

        monedaNormalizada = string.Empty;
        simboloNormalizado = string.Empty;
        return false;
    }

    private static bool SonComprobantesIdenticos(Comprobante a, Comprobante b)
    {
        if (!string.Equals(a.Id, b.Id, StringComparison.Ordinal))
            return false;
        if (!string.Equals(a.TipoComprobante ?? string.Empty, b.TipoComprobante ?? string.Empty, StringComparison.Ordinal))
            return false;
        if (!string.Equals(a.SerieNumero ?? string.Empty, b.SerieNumero ?? string.Empty, StringComparison.Ordinal))
            return false;
        if (!string.Equals(a.RucEmisor ?? string.Empty, b.RucEmisor ?? string.Empty, StringComparison.Ordinal))
            return false;
        if (!string.Equals(a.RazonSocialEmisor ?? string.Empty, b.RazonSocialEmisor ?? string.Empty, StringComparison.Ordinal))
            return false;
        if (a.FechaEmision != b.FechaEmision)
            return false;
        if (!string.Equals(a.Moneda ?? string.Empty, b.Moneda ?? string.Empty, StringComparison.OrdinalIgnoreCase))
            return false;
        if (!string.Equals(a.SimboloMoneda ?? string.Empty, b.SimboloMoneda ?? string.Empty, StringComparison.Ordinal))
            return false;
        if (a.Subtotal != b.Subtotal)
            return false;
        if (a.Igv != b.Igv)
            return false;
        if (a.Total != b.Total)
            return false;
        if (Math.Abs(a.ConfianzaOcr - b.ConfianzaOcr) > 1e-9)
            return false;
        if (!string.Equals(a.ImagenRuta ?? string.Empty, b.ImagenRuta ?? string.Empty, StringComparison.Ordinal))
            return false;
        if (!string.Equals(a.ItemsResumen ?? string.Empty, b.ItemsResumen ?? string.Empty, StringComparison.Ordinal))
            return false;

        return true;
    }

    private static bool EsEstadoRendicionInmutable(string? estado)
    {
        return string.Equals(estado, "Enviada", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(estado, "Aprobada", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(estado, "Rechazada", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<IEnumerable<Gasto>> ObtenerGastosAsync()
    {
        try
        {
            _ultimoError = null;
            var uid = await ObtenerUidUsuarioActualAsync();
            if (string.IsNullOrWhiteSpace(uid))
            {
                _ultimoError = "No existe una sesión de usuario válida.";
                return Array.Empty<Gasto>();
            }

            var db = await _sqlite.ObtenerConexionAsync();

            var gastos = await db.Table<Gasto>()
                .Where(g => g.UsuarioId == uid)
                .ToListAsync();

            var categorias = (await ObtenerCategoriasAsync())
                .ToDictionary(c => c.Id, c => c, StringComparer.OrdinalIgnoreCase);

            var comprobanteIds = gastos
                .Where(g => !string.IsNullOrWhiteSpace(g.ComprobanteId))
                .Select(g => g.ComprobanteId!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var comprobantes = comprobanteIds.Count > 0
                ? (await db.Table<Comprobante>().ToListAsync())
                    .Where(c => comprobanteIds.Contains(c.Id))
                    .ToDictionary(c => c.Id, c => c, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, Comprobante>(StringComparer.OrdinalIgnoreCase);

            foreach (var gasto in gastos)
            {
                if (!string.IsNullOrWhiteSpace(gasto.CategoriaGastoId) &&
                    categorias.TryGetValue(gasto.CategoriaGastoId, out var cat))
                {
                    gasto.Categoria = cat;
                }
                else
                {
                    gasto.Categoria ??= new CategoriaGasto { Id = "cat_servicios", Nombre = "Servicios y Otros" };
                }

                if (!string.IsNullOrWhiteSpace(gasto.ComprobanteId) &&
                    comprobantes.TryGetValue(gasto.ComprobanteId, out var comp))
                {
                    gasto.Comprobante = comp;
                }
            }

            // H-001: Programar migración incremental no bloqueante en segundo plano (1 vez por sesión válida).
            ProgramarMigracionHistoricaEnSegundoPlano(uid);

            return gastos.OrderByDescending(g => g.Fecha).ToList();
        }
        catch (Exception ex)
        {
            _ultimoError = $"Error al obtener gastos de SQLite: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[SQLITE-GASTOS] {_ultimoError}");
            return Array.Empty<Gasto>();
        }
    }

    public async Task<Gasto?> ObtenerGastoPorIdAsync(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        try
        {
            _ultimoError = null;
            var uid = await ObtenerUidUsuarioActualAsync();
            if (string.IsNullOrWhiteSpace(uid))
            {
                _ultimoError = "No existe una sesión de usuario válida.";
                return null;
            }

            var db = await _sqlite.ObtenerConexionAsync();
            var gasto = await db.Table<Gasto>()
                .Where(g => g.Id == id && g.UsuarioId == uid)
                .FirstOrDefaultAsync();

            if (gasto is null)
                return null;

            if (!string.IsNullOrWhiteSpace(gasto.CategoriaGastoId))
            {
                var categorias = await ObtenerCategoriasAsync();
                gasto.Categoria = categorias.FirstOrDefault(c =>
                    string.Equals(c.Id, gasto.CategoriaGastoId, StringComparison.OrdinalIgnoreCase))
                    ?? new CategoriaGasto { Id = gasto.CategoriaGastoId, Nombre = "Servicios y Otros" };
            }

            if (!string.IsNullOrWhiteSpace(gasto.ComprobanteId))
            {
                gasto.Comprobante = await db.Table<Comprobante>()
                    .Where(c => c.Id == gasto.ComprobanteId)
                    .FirstOrDefaultAsync();
            }

            return gasto;
        }
        catch (Exception ex)
        {
            _ultimoError = $"Error al consultar gasto en SQLite: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[SQLITE-GASTOS] {_ultimoError}");
            return null;
        }
    }

    private bool EsSesionEsperadaVigente(long generacionEsperada, string? uidEsperado)
    {
        if (string.IsNullOrWhiteSpace(uidEsperado) ||
            string.Equals(uidEsperado, "usuario_local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (_autenticacion is AutenticacionServicio authConcreto)
        {
            return authConcreto.EsSesionVigente(generacionEsperada, uidEsperado);
        }

        return string.Equals(_autenticacion.ObtenerUidActual(), uidEsperado, StringComparison.Ordinal);
    }

    public Task<bool> GuardarGastoAsync(Gasto gasto) =>
        GuardarGastoInternoAsync(gasto, generacionEsperada: null, uidEsperado: null);

    public Task<bool> GuardarGastoSiSesionVigenteAsync(Gasto gasto, long generacionEsperada, string? uidEsperado) =>
        GuardarGastoInternoAsync(gasto, generacionEsperada, uidEsperado);

    private async Task<bool> GuardarGastoInternoAsync(Gasto gasto, long? generacionEsperada, string? uidEsperado)
    {
        if (gasto is null)
            return false;

        string? rutaOriginalImagenEnMemoria = null;
        string? rutaNuevaPersistidaParaCompensar = null;
        string? uidCompensacion = null;

        try
        {
            _ultimoError = null;
            string? uid;
            if (generacionEsperada.HasValue)
            {
                if (!EsSesionEsperadaVigente(generacionEsperada.Value, uidEsperado))
                {
                    _ultimoError = "La sesión cambió o expiró antes de guardar el gasto.";
                    return false;
                }
                uid = uidEsperado;
            }
            else
            {
                uid = await ObtenerUidUsuarioActualAsync();
            }

            if (string.IsNullOrWhiteSpace(uid))
            {
                _ultimoError = "No se puede guardar el gasto sin una sesión de usuario válida.";
                return false;
            }
            uidCompensacion = uid;

            if (string.IsNullOrWhiteSpace(gasto.Descripcion))
            {
                _ultimoError = "La descripción del gasto es obligatoria.";
                return false;
            }

            if (gasto.Monto <= 0)
            {
                _ultimoError = "El monto del gasto debe ser mayor a cero.";
                return false;
            }

            // Validar que ComprobanteId y Comprobante.Id no tengan identificadores contradictorios
            if (gasto.Comprobante is not null &&
                !string.IsNullOrWhiteSpace(gasto.ComprobanteId) &&
                !string.IsNullOrWhiteSpace(gasto.Comprobante.Id) &&
                !string.Equals(gasto.ComprobanteId, gasto.Comprobante.Id, StringComparison.Ordinal))
            {
                _ultimoError = "El identificador ComprobanteId del gasto y Comprobante.Id son contradictorios.";
                return false;
            }

            // Validar moneda permitida (PEN o USD) y coherencia con Comprobante en memoria
            string? monedaCandidata = !string.IsNullOrWhiteSpace(gasto.Moneda)
                ? gasto.Moneda
                : gasto.Comprobante?.Moneda;

            if (!IntentarNormalizarMoneda(monedaCandidata, out string monedaNormalizada, out string simboloNormalizado))
            {
                _ultimoError = $"La moneda '{monedaCandidata}' no es válida. Solo se permiten PEN y USD.";
                return false;
            }

            if (gasto.Comprobante is not null && !string.IsNullOrWhiteSpace(gasto.Comprobante.Moneda))
            {
                if (!IntentarNormalizarMoneda(gasto.Comprobante.Moneda, out string monedaCompNorm, out _) ||
                    !string.Equals(monedaNormalizada, monedaCompNorm, StringComparison.OrdinalIgnoreCase))
                {
                    _ultimoError = "La moneda del gasto y la moneda del comprobante no coinciden.";
                    return false;
                }
            }

            var categorias = (await ObtenerCategoriasAsync()).ToList();

            if (generacionEsperada.HasValue && !EsSesionEsperadaVigente(generacionEsperada.Value, uid))
            {
                _ultimoError = "La sesión cambió o expiró antes de confirmar el guardado del gasto.";
                return false;
            }

            // H-001: Persistir la imagen del comprobante en AppDataDirectory/comprobantes/{uid}/
            // con verificación de tamaño, contenido real, SHA-256 y renombrado atómico antes de SQLite.
            if (gasto.Comprobante is not null && !string.IsNullOrWhiteSpace(gasto.Comprobante.ImagenRuta))
            {
                rutaOriginalImagenEnMemoria = gasto.Comprobante.ImagenRuta;
                var resultadoImg = await _almacenamientoComprobantes.PersistirComprobanteDesdeOrigenAsync(
                    rutaOriginalImagenEnMemoria,
                    uid);

                if (!resultadoImg.Exito || string.IsNullOrWhiteSpace(resultadoImg.RutaDefinitiva))
                {
                    _ultimoError = resultadoImg.MensajeError
                        ?? "No se pudo almacenar la imagen del comprobante de forma permanente.";
                    return false;
                }

                if (!resultadoImg.YaEraPermanente)
                {
                    rutaNuevaPersistidaParaCompensar = resultadoImg.RutaDefinitiva;
                }

                // Revalidar sesión H-008 después de la copia; compensar si la sesión cambió.
                if (generacionEsperada.HasValue && !EsSesionEsperadaVigente(generacionEsperada.Value, uid))
                {
                    if (!string.IsNullOrWhiteSpace(rutaNuevaPersistidaParaCompensar))
                    {
                        await CompensarArchivoNuevoSiNoReferenciadoAsync(rutaNuevaPersistidaParaCompensar, uid);
                        rutaNuevaPersistidaParaCompensar = null;
                    }
                    _ultimoError = "La sesión cambió o expiró antes de confirmar el guardado del gasto.";
                    return false;
                }

                gasto.Comprobante.ImagenRuta = resultadoImg.RutaDefinitiva;
            }

            await _sqlite.EjecutarEnTransaccionAsync(tran =>
            {
                if (generacionEsperada.HasValue && !EsSesionEsperadaVigente(generacionEsperada.Value, uid))
                {
                    throw new ReglaNegocioGastoException(
                        "La sesión cambió o expiró antes de confirmar el guardado del gasto.");
                }

                Gasto? gastoExistente = null;
                if (!string.IsNullOrWhiteSpace(gasto.Id))
                {
                    gastoExistente = tran.Find<Gasto>(gasto.Id);
                    if (gastoExistente is not null &&
                        !string.Equals(gastoExistente.UsuarioId, uid, StringComparison.Ordinal))
                    {
                        throw new ReglaNegocioGastoException(
                            "No tiene permisos para modificar un gasto que pertenece a otro usuario.");
                    }
                }
                else
                {
                    gasto.Id = GenerarId();
                }

                // 1. Validar estado real almacenado en SQLite y prohibir auto-aprobación / auto-rechazo
                var estadoSolicitado = gasto.Estado?.Trim() ?? "Pendiente";
                if (string.Equals(estadoSolicitado, "Aprobado", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(estadoSolicitado, "Rechazado", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ReglaNegocioGastoException(
                        $"No está permitido establecer el estado '{estadoSolicitado}' directamente en un gasto.");
                }

                if (gastoExistente is not null)
                {
                    if (string.Equals(gastoExistente.Estado, "Aprobado", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(gastoExistente.Estado, "Rechazado", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ReglaNegocioGastoException(
                            $"No se puede modificar un gasto cuyo estado actual en base de datos es '{gastoExistente.Estado}'.");
                    }
                }

                // 2. Validar relaciones reales del gasto en SQLite (Gasto.RendicionId vs rendiciones_gastos)
                var relacionesExistentes = tran.Table<RendicionGasto>()
                    .Where(rg => rg.GastoId == gasto.Id)
                    .ToList();

                if (relacionesExistentes.Count > 1)
                {
                    throw new ReglaNegocioGastoException(
                        "El gasto presenta múltiples relaciones duplicadas en rendiciones_gastos.");
                }

                string? rendicionIdEnBd = gastoExistente?.RendicionId;
                bool tieneRendicionPorCampo = !string.IsNullOrWhiteSpace(rendicionIdEnBd);
                bool tieneRendicionPorTabla = relacionesExistentes.Count == 1;

                if (tieneRendicionPorCampo != tieneRendicionPorTabla ||
                    (tieneRendicionPorCampo && !string.Equals(rendicionIdEnBd, relacionesExistentes[0].RendicionId, StringComparison.Ordinal)))
                {
                    throw new ReglaNegocioGastoException(
                        "Inconsistencia bilateral detectada entre Gasto.RendicionId y rendiciones_gastos.");
                }

                Rendicion? rendicionActualEnBd = null;
                if (tieneRendicionPorCampo)
                {
                    rendicionActualEnBd = tran.Find<Rendicion>(rendicionIdEnBd!);
                    if (rendicionActualEnBd is null ||
                        !string.Equals(rendicionActualEnBd.UsuarioId, uid, StringComparison.Ordinal))
                    {
                        throw new ReglaNegocioGastoException(
                            "La rendición asociada al gasto no existe o pertenece a otro usuario.");
                    }

                    if (EsEstadoRendicionInmutable(rendicionActualEnBd.Estado))
                    {
                        throw new ReglaNegocioGastoException(
                            $"No se puede modificar un gasto asociado a una rendición en estado '{rendicionActualEnBd.Estado}'.");
                    }

                    if (!string.Equals(rendicionActualEnBd.Estado, "Borrador", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ReglaNegocioGastoException(
                            $"La rendición asociada tiene un estado no editable ('{rendicionActualEnBd.Estado}').");
                    }

                    // Impedir que GuardarGastoAsync desvíe el gasto a otra rendición distinta
                    if (!string.IsNullOrWhiteSpace(gasto.RendicionId) &&
                        !string.Equals(gasto.RendicionId, rendicionActualEnBd.Id, StringComparison.Ordinal))
                    {
                        throw new ReglaNegocioGastoException(
                            "No se puede cambiar la rendición de un gasto directamente; edite la rendición en borrador.");
                    }

                    // Impedir mezclar monedas dentro de la rendición en borrador
                    if (!IntentarNormalizarMoneda(rendicionActualEnBd.Moneda, out string monedaRendNorm, out _) ||
                        !string.Equals(monedaNormalizada, monedaRendNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ReglaNegocioGastoException(
                            $"La moneda del gasto ({monedaNormalizada}) no coincide con la moneda de su rendición ({rendicionActualEnBd.Moneda}).");
                    }

                    gasto.RendicionId = rendicionActualEnBd.Id;
                    gasto.Estado = "En Rendición";
                }
                else
                {
                    // El gasto no estaba asociado a ninguna rendición en SQLite
                    if (!string.IsNullOrWhiteSpace(gasto.RendicionId))
                    {
                        var rendicionDestino = tran.Find<Rendicion>(gasto.RendicionId);
                        if (rendicionDestino is null ||
                            !string.Equals(rendicionDestino.UsuarioId, uid, StringComparison.Ordinal))
                        {
                            throw new ReglaNegocioGastoException(
                                "La rendición indicada para el gasto no existe o pertenece a otro usuario.");
                        }

                        if (!string.Equals(rendicionDestino.Estado, "Borrador", StringComparison.OrdinalIgnoreCase))
                        {
                            throw new ReglaNegocioGastoException(
                                $"No se puede agregar un gasto a una rendición en estado '{rendicionDestino.Estado}'.");
                        }

                        if (!IntentarNormalizarMoneda(rendicionDestino.Moneda, out string monedaRendDest, out _) ||
                            !string.Equals(monedaNormalizada, monedaRendDest, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new ReglaNegocioGastoException(
                                $"La moneda del gasto ({monedaNormalizada}) no coincide con la moneda de la rendición ({rendicionDestino.Moneda}).");
                        }

                        rendicionActualEnBd = rendicionDestino;
                        gasto.Estado = "En Rendición";
                    }
                    else
                    {
                        gasto.RendicionId = null;
                        gasto.Estado = "Pendiente";
                    }
                }

                // 3. Validar Comprobante y proteger comprobantes compartidos
                string? comprobanteIdEfectivo = gasto.Comprobante is not null && !string.IsNullOrWhiteSpace(gasto.Comprobante.Id)
                    ? gasto.Comprobante.Id
                    : gasto.ComprobanteId;

                // Si el gasto ya existía y tenía un ComprobanteId diferente, verificar si el anterior queda huérfano o compartido
                if (gastoExistente is not null &&
                    !string.IsNullOrWhiteSpace(gastoExistente.ComprobanteId) &&
                    !string.Equals(gastoExistente.ComprobanteId, comprobanteIdEfectivo, StringComparison.Ordinal))
                {
                    throw new ReglaNegocioGastoException(
                        "No se permite reemplazar el identificador del comprobante de un gasto existente.");
                }

                if (gasto.Comprobante is not null || !string.IsNullOrWhiteSpace(comprobanteIdEfectivo))
                {
                    if (string.IsNullOrWhiteSpace(comprobanteIdEfectivo))
                    {
                        comprobanteIdEfectivo = GenerarId();
                    }

                    var otrosGastosConMismoComprobante = tran.Table<Gasto>()
                        .Where(g => g.ComprobanteId == comprobanteIdEfectivo && g.Id != gasto.Id)
                        .ToList();

                    if (otrosGastosConMismoComprobante.Any(g => !string.Equals(g.UsuarioId, uid, StringComparison.Ordinal)))
                    {
                        throw new ReglaNegocioGastoException(
                            "El comprobante está asociado a otro usuario.");
                    }

                    var compEnBd = tran.Find<Comprobante>(comprobanteIdEfectivo);

                    if (otrosGastosConMismoComprobante.Count > 0)
                    {
                        // El comprobante está compartido con otros gastos del mismo usuario: es estrictamente INMUTABLE
                        if (compEnBd is null)
                        {
                            throw new ReglaNegocioGastoException(
                                "El comprobante compartido referenciado no existe en la base de datos.");
                        }

                        if (!IntentarNormalizarMoneda(compEnBd.Moneda, out string monedaCompEnBd, out _) ||
                            !string.Equals(monedaNormalizada, monedaCompEnBd, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new ReglaNegocioGastoException(
                                "No se puede cambiar ni asignar una moneda diferente a la del comprobante compartido.");
                        }

                        if (otrosGastosConMismoComprobante.Any(og =>
                            !IntentarNormalizarMoneda(og.Moneda, out string mOg, out _) ||
                            !string.Equals(mOg, monedaNormalizada, StringComparison.OrdinalIgnoreCase)))
                        {
                            throw new ReglaNegocioGastoException(
                                "Inconsistencia de moneda entre gastos que comparten el mismo comprobante.");
                        }

                        if (gasto.Comprobante is not null)
                        {
                            gasto.Comprobante.Id = comprobanteIdEfectivo;
                            if (!SonComprobantesIdenticos(compEnBd, gasto.Comprobante))
                            {
                                throw new ReglaNegocioGastoException(
                                    "No se puede modificar ningún campo de un comprobante que está compartido con otros gastos.");
                            }
                        }

                        gasto.ComprobanteId = comprobanteIdEfectivo;
                        gasto.Moneda = compEnBd.Moneda;
                        gasto.SimboloMoneda = compEnBd.SimboloMoneda;
                    }
                    else
                    {
                        // El comprobante pertenece exclusivamente a este gasto
                        gasto.Moneda = monedaNormalizada;
                        gasto.SimboloMoneda = simboloNormalizado;

                        if (gasto.Comprobante is not null)
                        {
                            gasto.Comprobante.Id = comprobanteIdEfectivo;
                            gasto.Comprobante.Moneda = monedaNormalizada;
                            gasto.Comprobante.SimboloMoneda = simboloNormalizado;
                            gasto.ComprobanteId = comprobanteIdEfectivo;

                            if (compEnBd is null)
                            {
                                tran.Insert(gasto.Comprobante);
                            }
                            else
                            {
                                tran.Update(gasto.Comprobante);
                            }
                        }
                        else
                        {
                            if (compEnBd is null)
                            {
                                throw new ReglaNegocioGastoException(
                                    "El comprobante referenciado por ComprobanteId no existe en la base de datos.");
                            }

                            if (!string.Equals(compEnBd.Moneda, monedaNormalizada, StringComparison.OrdinalIgnoreCase) ||
                                !string.Equals(compEnBd.SimboloMoneda, simboloNormalizado, StringComparison.Ordinal))
                            {
                                compEnBd.Moneda = monedaNormalizada;
                                compEnBd.SimboloMoneda = simboloNormalizado;
                                tran.Update(compEnBd);
                            }

                            gasto.ComprobanteId = comprobanteIdEfectivo;
                        }
                    }
                }
                else
                {
                    gasto.Moneda = monedaNormalizada;
                    gasto.SimboloMoneda = simboloNormalizado;
                }

                // 4. Sincronizar categoría
                if (gasto.Categoria is null && !string.IsNullOrWhiteSpace(gasto.CategoriaGastoId))
                {
                    gasto.Categoria = categorias.FirstOrDefault(c =>
                        string.Equals(c.Id, gasto.CategoriaGastoId, StringComparison.OrdinalIgnoreCase));
                }
                else if (gasto.Categoria is not null && string.IsNullOrWhiteSpace(gasto.CategoriaGastoId))
                {
                    gasto.CategoriaGastoId = gasto.Categoria.Id;
                }

                gasto.UsuarioId = uid;

                if (gastoExistente is null)
                {
                    tran.Insert(gasto);
                }
                else
                {
                    tran.Update(gasto);
                }

                // 5. Si el gasto pertenece a una rendición en Borrador, sincronizar relación y recalcular totales
                if (rendicionActualEnBd is not null)
                {
                    var relId = $"{rendicionActualEnBd.Id}_{gasto.Id}";
                    var relActual = relacionesExistentes.FirstOrDefault();
                    if (relActual is null)
                    {
                        tran.Insert(new RendicionGasto
                        {
                            Id = relId,
                            RendicionId = rendicionActualEnBd.Id,
                            GastoId = gasto.Id,
                            Monto = gasto.Monto
                        });
                    }
                    else
                    {
                        relActual.Monto = gasto.Monto;
                        tran.Update(relActual);
                    }

                    RecalcularRendicionBorradorEnTransaccion(tran, rendicionActualEnBd, uid);
                }

                // H-001: Confirmar que el comprobante persistido en SQLite apunta al archivo definitivo existente.
                if (!string.IsNullOrWhiteSpace(rutaNuevaPersistidaParaCompensar) &&
                    !string.IsNullOrWhiteSpace(gasto.ComprobanteId))
                {
                    var compVerificado = tran.Find<Comprobante>(gasto.ComprobanteId);
                    if (compVerificado is null ||
                        !string.Equals(compVerificado.ImagenRuta, rutaNuevaPersistidaParaCompensar, StringComparison.Ordinal) ||
                        !File.Exists(rutaNuevaPersistidaParaCompensar))
                    {
                        throw new ReglaNegocioGastoException(
                            "No se pudo confirmar la referencia definitiva del comprobante en SQLite.");
                    }
                }
            });

            rutaNuevaPersistidaParaCompensar = null;
            return true;
        }
        catch (ReglaNegocioGastoException ex)
        {
            if (gasto.Comprobante is not null && rutaOriginalImagenEnMemoria is not null)
            {
                gasto.Comprobante.ImagenRuta = rutaOriginalImagenEnMemoria;
            }
            if (!string.IsNullOrWhiteSpace(rutaNuevaPersistidaParaCompensar) && !string.IsNullOrWhiteSpace(uidCompensacion))
            {
                await CompensarArchivoNuevoSiNoReferenciadoAsync(rutaNuevaPersistidaParaCompensar, uidCompensacion);
            }
            _ultimoError = ex.Message;
            System.Diagnostics.Debug.WriteLine($"[SQLITE-GASTOS-VALIDACION] {_ultimoError}");
            return false;
        }
        catch (Exception ex)
        {
            if (gasto.Comprobante is not null && rutaOriginalImagenEnMemoria is not null)
            {
                gasto.Comprobante.ImagenRuta = rutaOriginalImagenEnMemoria;
            }
            if (!string.IsNullOrWhiteSpace(rutaNuevaPersistidaParaCompensar) && !string.IsNullOrWhiteSpace(uidCompensacion))
            {
                await CompensarArchivoNuevoSiNoReferenciadoAsync(rutaNuevaPersistidaParaCompensar, uidCompensacion);
            }
            _ultimoError = $"No se pudo guardar el gasto en SQLite: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[SQLITE-GASTOS] {_ultimoError}");
            return false;
        }
    }

    private async Task CompensarArchivoNuevoSiNoReferenciadoAsync(string rutaArchivoNuevo, string uid)
    {
        try
        {
            var db = await _sqlite.ObtenerConexionAsync();
            int referencias = await db.Table<Comprobante>()
                .Where(c => c.ImagenRuta == rutaArchivoNuevo)
                .CountAsync();

            if (referencias > 0)
                return;

            bool limpio = _almacenamientoComprobantes.IntentarLimpiarArchivoNuevoNoReferenciado(rutaArchivoNuevo, uid);
            if (!limpio)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[H001-RECUPERACION] Archivo definitivo sin referencia pendiente de recuperación: {Path.GetFileName(rutaArchivoNuevo)}");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[H001-RECUPERACION] Error verificando referencias antes de compensar ({ex.GetType().Name}).");
        }
    }

    private void ProgramarMigracionHistoricaEnSegundoPlano(string uid)
    {
        if (!AlmacenamientoComprobantesServicio.TryValidarUidSeguro(uid, out _))
            return;

        long? generacionEsperada = null;
        if (_autenticacion is AutenticacionServicio authConcreto)
        {
            var (gen, uidActual) = authConcreto.ObtenerInstantaneaSesion();
            if (!authConcreto.EsSesionVigente(gen, uidActual) ||
                !string.Equals(uidActual, uid, StringComparison.Ordinal))
            {
                return;
            }
            generacionEsperada = gen;
        }

        CancellationToken token;
        lock (_migracionSync)
        {
            long genClave = generacionEsperada ?? 0;
            if (string.Equals(_ultimoUidMigracionProgramada, uid, StringComparison.Ordinal) &&
                _ultimaGenMigracionProgramada == genClave &&
                _ctsMigracionActiva is not null &&
                !_ctsMigracionActiva.IsCancellationRequested)
            {
                return;
            }

            try { _ctsMigracionActiva?.Cancel(); } catch { }
            _ctsMigracionActiva = new CancellationTokenSource();
            _ultimoUidMigracionProgramada = uid;
            _ultimaGenMigracionProgramada = genClave;
            token = _ctsMigracionActiva.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await MigrarComprobantesHistoricosInternoAsync(
                    generacionEsperada,
                    uid,
                    omitirSiOcupado: true,
                    token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Cancelación esperada ante cambio de sesión.
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[H001-MIGRACION] Aviso en migración en segundo plano: {ex.GetType().Name}");
            }
        });
    }

    public Task<ResultadoMigracionComprobantes> MigrarComprobantesHistoricosAsync(
        long? generacionEsperada = null,
        string? uidEsperado = null,
        CancellationToken cancellationToken = default)
    {
        return MigrarComprobantesHistoricosInternoAsync(
            generacionEsperada,
            uidEsperado,
            omitirSiOcupado: false,
            cancellationToken);
    }

    private async Task<ResultadoMigracionComprobantes> MigrarComprobantesHistoricosInternoAsync(
        long? generacionEsperada,
        string? uidEsperado,
        bool omitirSiOcupado,
        CancellationToken cancellationToken)
    {
        string? uid;
        if (generacionEsperada.HasValue)
        {
            if (!EsSesionEsperadaVigente(generacionEsperada.Value, uidEsperado))
            {
                return new ResultadoMigracionComprobantes(0, 0, 0, 0, 0, 0, CanceladaPorSesion: true);
            }
            uid = uidEsperado;
        }
        else if (!string.IsNullOrWhiteSpace(uidEsperado))
        {
            var uidActual = await ObtenerUidUsuarioActualAsync();
            if (!string.Equals(uidActual, uidEsperado, StringComparison.Ordinal))
            {
                return new ResultadoMigracionComprobantes(0, 0, 0, 0, 0, 0, CanceladaPorSesion: true);
            }
            uid = uidEsperado;
        }
        else
        {
            uid = await ObtenerUidUsuarioActualAsync();
        }

        if (string.IsNullOrWhiteSpace(uid) || !AlmacenamientoComprobantesServicio.TryValidarUidSeguro(uid, out var uidSeguro))
        {
            return new ResultadoMigracionComprobantes(0, 0, 0, 0, 0, 0, CanceladaPorSesion: true);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new ResultadoMigracionComprobantes(0, 0, 0, 0, 0, 0, CanceladaPorSesion: true);
        }

        var semaforo = _locksMigracionPorUsuario.GetOrAdd(uidSeguro, _ => new SemaphoreSlim(1, 1));
        bool adquirido;
        try
        {
            adquirido = omitirSiOcupado
                ? await semaforo.WaitAsync(0, cancellationToken).ConfigureAwait(false)
                : await semaforo.WaitAsync(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return new ResultadoMigracionComprobantes(0, 0, 0, 0, 0, 0, CanceladaPorSesion: true);
        }

        if (!adquirido)
        {
            return new ResultadoMigracionComprobantes(0, 0, 0, 0, 0, 0, CanceladaPorSesion: false);
        }

        int evaluados = 0;
        int migrados = 0;
        int yaPermanentes = 0;
        int origenesFaltantes = 0;
        int omitidos = 0;
        int errores = 0;
        bool cancelada = false;

        try
        {
            var db = await _sqlite.ObtenerConexionAsync().ConfigureAwait(false);
            var gastosUsuario = await db.Table<Gasto>()
                .Where(g => g.UsuarioId == uidSeguro)
                .ToListAsync()
                .ConfigureAwait(false);

            var comprobanteIds = gastosUsuario
                .Where(g => !string.IsNullOrWhiteSpace(g.ComprobanteId))
                .Select(g => g.ComprobanteId!)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            foreach (var compId in comprobanteIds)
            {
                if (cancellationToken.IsCancellationRequested || !EsSesionMigracionVigente(generacionEsperada, uidSeguro))
                {
                    cancelada = true;
                    break;
                }

                evaluados++;

                // Verificar propiedad exclusiva (sin compartir entre registros ni propiedad ambigua).
                var gastosRef = await db.Table<Gasto>()
                    .Where(g => g.ComprobanteId == compId)
                    .ToListAsync()
                    .ConfigureAwait(false);

                if (gastosRef.Count != 1 ||
                    !string.Equals(gastosRef[0].UsuarioId, uidSeguro, StringComparison.Ordinal))
                {
                    omitidos++;
                    continue;
                }

                var comp = await db.Table<Comprobante>()
                    .Where(c => c.Id == compId)
                    .FirstOrDefaultAsync()
                    .ConfigureAwait(false);

                if (comp is null || string.IsNullOrWhiteSpace(comp.ImagenRuta))
                    continue;

                string rutaAnterior = comp.ImagenRuta;

                // Ya está en almacenamiento permanente válido del mismo usuario -> omitir (idempotente).
                if (_almacenamientoComprobantes.EsRutaPermanenteValidaParaUsuario(rutaAnterior, uidSeguro, out _))
                {
                    yaPermanentes++;
                    continue;
                }

                if (_almacenamientoComprobantes.PerteneceADirectorioPermanenteDeOtroUsuario(rutaAnterior, uidSeguro))
                {
                    omitidos++;
                    continue;
                }

                if (!_almacenamientoComprobantes.EsRutaTemporalAutorizada(rutaAnterior, out _, out bool archivoExiste))
                {
                    errores++;
                    System.Diagnostics.Debug.WriteLine($"[H001-MIGRACION] Ruta no autorizada omitida para comprobante {compId}.");
                    continue;
                }

                if (!archivoExiste)
                {
                    // Archivo histórico ausente: conservar gasto, comprobante, importes y ruta sin inventar imagen.
                    origenesFaltantes++;
                    System.Diagnostics.Debug.WriteLine($"[H001-MIGRACION] Archivo histórico ausente para comprobante {compId}; gasto preservado.");
                    continue;
                }

                ResultadoPersistenciaComprobante resCopia;
                try
                {
                    resCopia = await _almacenamientoComprobantes.PersistirComprobanteDesdeOrigenAsync(
                        rutaAnterior,
                        uidSeguro,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    cancelada = true;
                    break;
                }

                if (!resCopia.Exito || string.IsNullOrWhiteSpace(resCopia.RutaDefinitiva))
                {
                    if (resCopia.ArchivoOrigenNoEncontrado)
                        origenesFaltantes++;
                    else
                        errores++;
                    continue;
                }

                string rutaDefinitiva = resCopia.RutaDefinitiva;
                bool archivoEsNuevo = !resCopia.YaEraPermanente;

                if (cancellationToken.IsCancellationRequested || !EsSesionMigracionVigente(generacionEsperada, uidSeguro))
                {
                    if (archivoEsNuevo)
                    {
                        await CompensarArchivoNuevoSiNoReferenciadoAsync(rutaDefinitiva, uidSeguro).ConfigureAwait(false);
                    }
                    cancelada = true;
                    break;
                }

                try
                {
                    await _sqlite.EjecutarEnTransaccionAsync(tran =>
                    {
                        if (cancellationToken.IsCancellationRequested || !EsSesionMigracionVigente(generacionEsperada, uidSeguro))
                        {
                            throw new OperationCanceledException();
                        }

                        var refsActuales = tran.Table<Gasto>()
                            .Where(g => g.ComprobanteId == compId)
                            .ToList();

                        if (refsActuales.Count != 1 ||
                            !string.Equals(refsActuales[0].UsuarioId, uidSeguro, StringComparison.Ordinal))
                        {
                            throw new ReglaNegocioGastoException("Propiedad compartida o ambigua detectada durante migración.");
                        }

                        var compEnBd = tran.Find<Comprobante>(compId);
                        if (compEnBd is null)
                        {
                            throw new ReglaNegocioGastoException("El comprobante ya no existe en SQLite.");
                        }

                        // Confirmar que la ruta anterior no cambió concurrentemente.
                        if (!string.Equals(compEnBd.ImagenRuta, rutaAnterior, StringComparison.Ordinal))
                        {
                            throw new ReglaNegocioGastoException("La ruta del comprobante cambió concurrentemente.");
                        }

                        if (!File.Exists(rutaDefinitiva))
                        {
                            throw new ReglaNegocioGastoException("El archivo definitivo del comprobante no está disponible.");
                        }

                        // Modificar EXCLUSIVAMENTE ImagenRuta conservando todos los demás campos financieros/OCR.
                        compEnBd.ImagenRuta = rutaDefinitiva;
                        tran.Update(compEnBd);

                        var compVerificado = tran.Find<Comprobante>(compId);
                        if (compVerificado is null ||
                            !string.Equals(compVerificado.ImagenRuta, rutaDefinitiva, StringComparison.Ordinal))
                        {
                            throw new ReglaNegocioGastoException("No se pudo confirmar ImagenRuta tras actualizar SQLite.");
                        }
                    }).ConfigureAwait(false);

                    migrados++;
                }
                catch (OperationCanceledException)
                {
                    if (archivoEsNuevo)
                    {
                        await CompensarArchivoNuevoSiNoReferenciadoAsync(rutaDefinitiva, uidSeguro).ConfigureAwait(false);
                    }
                    cancelada = true;
                    break;
                }
                catch (Exception ex)
                {
                    if (archivoEsNuevo)
                    {
                        await CompensarArchivoNuevoSiNoReferenciadoAsync(rutaDefinitiva, uidSeguro).ConfigureAwait(false);
                    }
                    errores++;
                    System.Diagnostics.Debug.WriteLine($"[H001-MIGRACION] Error actualizando SQLite para {compId}: {ex.Message}");
                }
            }
        }
        finally
        {
            semaforo.Release();
        }

        return new ResultadoMigracionComprobantes(
            evaluados,
            migrados,
            yaPermanentes,
            origenesFaltantes,
            omitidos,
            errores,
            cancelada);
    }

    private bool EsSesionMigracionVigente(long? generacionEsperada, string uidEsperado)
    {
        if (generacionEsperada.HasValue)
        {
            return EsSesionEsperadaVigente(generacionEsperada.Value, uidEsperado);
        }

        if (_autenticacion is AutenticacionServicio authConcreto)
        {
            return authConcreto.TieneSesionValida() &&
                   string.Equals(authConcreto.ObtenerUidActual(), uidEsperado, StringComparison.Ordinal);
        }

        return string.Equals(_autenticacion.ObtenerUidActual(), uidEsperado, StringComparison.Ordinal);
    }

    private static bool TieneMaximoDosDecimales(decimal valor)
    {
        return decimal.Round(valor, 2, MidpointRounding.AwayFromZero) == valor;
    }

    private static bool EsRucEstructuralmenteValido(string ruc)
    {
        if (ruc.Length != 11)
            return false;

        foreach (char c in ruc)
        {
            if (!char.IsAsciiDigit(c))
                return false;
        }

        return true;
    }

    private static bool EsTipoReciboPorHonorarios(string? tipoComprobante)
    {
        return !string.IsNullOrWhiteSpace(tipoComprobante) &&
               (string.Equals(tipoComprobante.Trim(), "Recibo por Honorarios", StringComparison.OrdinalIgnoreCase) ||
                tipoComprobante.Contains("Honorarios", StringComparison.OrdinalIgnoreCase));
    }

    private static bool CoincideInstantaneaConcurrencia(
        InstantaneaConcurrenciaGasto esperada,
        Gasto actual,
        Rendicion? rendicionActual,
        Comprobante? comprobanteActual)
    {
        if (!string.Equals(esperada.Id, actual.Id, StringComparison.Ordinal) ||
            !string.Equals(esperada.UsuarioId, actual.UsuarioId, StringComparison.Ordinal) ||
            !string.Equals(esperada.Descripcion ?? string.Empty, actual.Descripcion ?? string.Empty, StringComparison.Ordinal) ||
            esperada.Monto != actual.Monto ||
            esperada.Fecha.Ticks != actual.Fecha.Ticks ||
            !string.Equals(esperada.CategoriaGastoId ?? string.Empty, actual.CategoriaGastoId ?? string.Empty, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(esperada.Estado ?? string.Empty, actual.Estado ?? string.Empty, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(esperada.RendicionId ?? string.Empty, actual.RendicionId ?? string.Empty, StringComparison.Ordinal) ||
            !string.Equals(esperada.ComprobanteId ?? string.Empty, actual.ComprobanteId ?? string.Empty, StringComparison.Ordinal) ||
            esperada.OrigenScanit != actual.OrigenScanit)
        {
            return false;
        }

        string monedaEspNorm = IntentarNormalizarMoneda(esperada.Moneda, out var mEsp, out _)
            ? mEsp
            : (esperada.Moneda?.Trim().ToUpperInvariant() ?? string.Empty);
        string monedaActNorm = IntentarNormalizarMoneda(actual.Moneda, out var mAct, out _)
            ? mAct
            : (actual.Moneda?.Trim().ToUpperInvariant() ?? string.Empty);
        if (!string.Equals(monedaEspNorm, monedaActNorm, StringComparison.OrdinalIgnoreCase))
            return false;

        if (!string.IsNullOrWhiteSpace(esperada.RendicionId) || rendicionActual is not null)
        {
            if (rendicionActual is null)
                return false;

            if (!string.IsNullOrWhiteSpace(esperada.RendicionEstado) &&
                !string.Equals(esperada.RendicionEstado, rendicionActual.Estado, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        if (comprobanteActual is not null)
        {
            if (!string.Equals(esperada.ComprobanteTipo ?? string.Empty, comprobanteActual.TipoComprobante ?? string.Empty, StringComparison.Ordinal) ||
                !string.Equals(esperada.ComprobanteRuc ?? string.Empty, comprobanteActual.RucEmisor ?? string.Empty, StringComparison.Ordinal) ||
                !string.Equals(esperada.ComprobanteSerieNumero ?? string.Empty, comprobanteActual.SerieNumero ?? string.Empty, StringComparison.Ordinal) ||
                esperada.ComprobanteSubtotal != comprobanteActual.Subtotal ||
                esperada.ComprobanteIgv != comprobanteActual.Igv ||
                esperada.ComprobanteTotal != comprobanteActual.Total ||
                !string.Equals(esperada.ComprobanteImagenRuta ?? string.Empty, comprobanteActual.ImagenRuta ?? string.Empty, StringComparison.Ordinal))
            {
                return false;
            }
        }
        else if (!string.IsNullOrWhiteSpace(esperada.ComprobanteId))
        {
            return false;
        }

        return true;
    }

    public Task<bool> ActualizarGastoAsync(SolicitudActualizacionGasto solicitud) =>
        ActualizarGastoInternoAsync(solicitud, generacionEsperada: null, uidEsperado: null);

    public Task<bool> ActualizarGastoSiSesionVigenteAsync(
        SolicitudActualizacionGasto solicitud,
        long generacionEsperada,
        string? uidEsperado) =>
        ActualizarGastoInternoAsync(solicitud, generacionEsperada, uidEsperado);

    private async Task<bool> ActualizarGastoInternoAsync(
        SolicitudActualizacionGasto solicitud,
        long? generacionEsperada,
        string? uidEsperado)
    {
        if (solicitud is null || string.IsNullOrWhiteSpace(solicitud.GastoId))
        {
            _ultimoError = "No se especificó el identificador del gasto a actualizar.";
            return false;
        }

        try
        {
            _ultimoError = null;
            string? uid;
            if (generacionEsperada.HasValue)
            {
                if (!EsSesionEsperadaVigente(generacionEsperada.Value, uidEsperado))
                {
                    _ultimoError = "La sesión cambió o expiró antes de actualizar el gasto.";
                    return false;
                }
                uid = uidEsperado;
            }
            else
            {
                uid = await ObtenerUidUsuarioActualAsync();
            }

            if (string.IsNullOrWhiteSpace(uid))
            {
                _ultimoError = "No se puede actualizar el gasto sin una sesión de usuario válida.";
                return false;
            }

            string gastoId = solicitud.GastoId.Trim();
            string descripcionLimpia = solicitud.Descripcion?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(descripcionLimpia))
            {
                _ultimoError = "La descripción del gasto es obligatoria.";
                return false;
            }

            if (solicitud.Monto <= 0m)
            {
                _ultimoError = "El importe del gasto debe ser mayor a cero.";
                return false;
            }

            if (solicitud.Monto > ImporteMaximoGasto)
            {
                _ultimoError = "El importe excede el límite máximo autorizado de 999,999,999.99.";
                return false;
            }

            if (!TieneMaximoDosDecimales(solicitud.Monto))
            {
                _ultimoError = "El importe del gasto admite como máximo dos decimales.";
                return false;
            }

            if (!IntentarNormalizarMoneda(solicitud.Moneda, out string monedaNormalizada, out string simboloNormalizado))
            {
                _ultimoError = $"La moneda '{solicitud.Moneda}' no es válida. Solo se permiten PEN y USD.";
                return false;
            }

            string rucLimpio = solicitud.RucEmisor?.Trim() ?? string.Empty;
            if (!string.IsNullOrEmpty(rucLimpio) && !EsRucEstructuralmenteValido(rucLimpio))
            {
                _ultimoError = "El RUC emisor debe contener exactamente 11 dígitos numéricos.";
                return false;
            }

            string tipoLimpio = solicitud.TipoComprobante?.Trim() ?? string.Empty;
            string serieLimpia = solicitud.SerieNumero?.Trim() ?? string.Empty;
            string categoriaIdLimpia = solicitud.CategoriaGastoId?.Trim() ?? string.Empty;

            var categorias = (await ObtenerCategoriasAsync()).ToList();
            if (string.IsNullOrWhiteSpace(categoriaIdLimpia) ||
                !categorias.Any(c => string.Equals(c.Id, categoriaIdLimpia, StringComparison.OrdinalIgnoreCase)))
            {
                _ultimoError = "La categoría seleccionada no es válida.";
                return false;
            }

            var categoriaCanon = categorias.First(c =>
                string.Equals(c.Id, categoriaIdLimpia, StringComparison.OrdinalIgnoreCase));

            if (generacionEsperada.HasValue && !EsSesionEsperadaVigente(generacionEsperada.Value, uid))
            {
                _ultimoError = "La sesión cambió o expiró antes de confirmar la actualización del gasto.";
                return false;
            }

            await _sqlite.EjecutarEnTransaccionAsync(tran =>
            {
                // 1. Validar UID y generación de sesión dentro de la transacción (H-008).
                if (generacionEsperada.HasValue && !EsSesionEsperadaVigente(generacionEsperada.Value, uid))
                {
                    throw new ReglaNegocioGastoException(
                        "La sesión cambió o expiró antes de confirmar la actualización del gasto.");
                }

                // 2. Consultar gasto actual dentro de la transacción (nunca insertar duplicados).
                var gastoActual = tran.Find<Gasto>(gastoId);
                if (gastoActual is null)
                {
                    throw new ReglaNegocioGastoException(
                        "El gasto que intentas editar ya no existe.");
                }

                // 3. Confirmar propiedad por UID (aislamiento multiusuario).
                if (!string.Equals(gastoActual.UsuarioId, uid, StringComparison.Ordinal))
                {
                    throw new ReglaNegocioGastoException(
                        "No tiene permisos para modificar un gasto que pertenece a otro usuario.");
                }

                // 4. Verificar que el gasto sigue siendo editable (H-002).
                if (string.Equals(gastoActual.Estado, "Aprobado", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(gastoActual.Estado, "Rechazado", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ReglaNegocioGastoException(
                        $"No se puede editar un gasto en estado '{gastoActual.Estado}'.");
                }

                var relacionesExistentes = tran.Table<RendicionGasto>()
                    .Where(rg => rg.GastoId == gastoActual.Id)
                    .ToList();

                if (relacionesExistentes.Count > 1)
                {
                    throw new ReglaNegocioGastoException(
                        "El gasto presenta múltiples relaciones duplicadas en rendiciones_gastos.");
                }

                string? rendicionIdEnBd = gastoActual.RendicionId;
                bool tieneRendicionPorCampo = !string.IsNullOrWhiteSpace(rendicionIdEnBd);
                bool tieneRendicionPorTabla = relacionesExistentes.Count == 1;

                if (tieneRendicionPorCampo != tieneRendicionPorTabla ||
                    (tieneRendicionPorCampo && !string.Equals(rendicionIdEnBd, relacionesExistentes[0].RendicionId, StringComparison.Ordinal)))
                {
                    throw new ReglaNegocioGastoException(
                        "Inconsistencia bilateral detectada entre Gasto.RendicionId y rendiciones_gastos.");
                }

                Rendicion? rendicionActualEnBd = null;
                if (tieneRendicionPorCampo)
                {
                    rendicionActualEnBd = tran.Find<Rendicion>(rendicionIdEnBd!);
                    if (rendicionActualEnBd is null ||
                        !string.Equals(rendicionActualEnBd.UsuarioId, uid, StringComparison.Ordinal))
                    {
                        throw new ReglaNegocioGastoException(
                            "La rendición asociada al gasto no existe o pertenece a otro usuario.");
                    }

                    if (EsEstadoRendicionInmutable(rendicionActualEnBd.Estado) ||
                        !string.Equals(rendicionActualEnBd.Estado, "Borrador", StringComparison.OrdinalIgnoreCase))
                    {
                        var etiquetaEstado = string.Equals(rendicionActualEnBd.Estado, "Enviada", StringComparison.OrdinalIgnoreCase)
                            ? "Pendiente de envío"
                            : rendicionActualEnBd.Estado;

                        throw new ReglaNegocioGastoException(
                            $"No se puede editar un gasto asociado a una rendición en estado '{etiquetaEstado}'.");
                    }

                    // GB07: bloquear cambio de moneda en gasto vinculado a rendición.
                    string monedaGastoActualNorm = IntentarNormalizarMoneda(gastoActual.Moneda, out var mGastoAct, out _)
                        ? mGastoAct
                        : (gastoActual.Moneda?.Trim().ToUpperInvariant() ?? string.Empty);

                    if (!string.Equals(monedaNormalizada, monedaGastoActualNorm, StringComparison.OrdinalIgnoreCase) ||
                        !IntentarNormalizarMoneda(rendicionActualEnBd.Moneda, out string monedaRendNorm, out _) ||
                        !string.Equals(monedaNormalizada, monedaRendNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ReglaNegocioGastoException(
                            "No se puede cambiar la moneda de un gasto vinculado a una rendición.");
                    }
                }

                Comprobante? compEnBd = null;
                if (!string.IsNullOrWhiteSpace(gastoActual.ComprobanteId))
                {
                    compEnBd = tran.Find<Comprobante>(gastoActual.ComprobanteId);
                    if (compEnBd is null)
                    {
                        throw new ReglaNegocioGastoException(
                            "El comprobante asociado al gasto no existe en la base de datos.");
                    }
                }

                // 5. Comprobar concurrencia optimista (GB13 / GB23).
                if (solicitud.InstantaneaEsperada is not null &&
                    !CoincideInstantaneaConcurrencia(solicitud.InstantaneaEsperada, gastoActual, rendicionActualEnBd, compEnBd))
                {
                    throw new ReglaNegocioGastoException(
                        "El gasto o su rendición fue modificado por otra operación. Vuelve a abrir el detalle para ver los datos actualizados.");
                }

                // 6. Actualizar únicamente campos autorizados del comprobante existente conservando Id, ruta y metadatos OCR.
                if (compEnBd is not null)
                {
                    var otrosGastosConMismoComprobante = tran.Table<Gasto>()
                        .Where(g => g.ComprobanteId == compEnBd.Id && g.Id != gastoActual.Id)
                        .ToList();

                    if (otrosGastosConMismoComprobante.Any(g => !string.Equals(g.UsuarioId, uid, StringComparison.Ordinal)))
                    {
                        throw new ReglaNegocioGastoException(
                            "El comprobante está asociado a otro usuario.");
                    }

                    string monedaCompActualNorm = IntentarNormalizarMoneda(compEnBd.Moneda, out var mCompAct, out _)
                        ? mCompAct
                        : (compEnBd.Moneda?.Trim().ToUpperInvariant() ?? string.Empty);

                    if (otrosGastosConMismoComprobante.Count > 0)
                    {
                        // Comprobante compartido: estrictamente inmutable.
                        if (!string.Equals(monedaNormalizada, monedaCompActualNorm, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new ReglaNegocioGastoException(
                                "No se puede cambiar la moneda de un gasto cuyo comprobante está compartido con otros gastos.");
                        }

                        bool intentaAlterarComprobanteCompartido =
                            solicitud.DescartarDesgloseTributario ||
                            (!string.IsNullOrWhiteSpace(tipoLimpio) && !string.Equals(tipoLimpio, compEnBd.TipoComprobante ?? string.Empty, StringComparison.Ordinal)) ||
                            !string.Equals(rucLimpio, compEnBd.RucEmisor ?? string.Empty, StringComparison.Ordinal) ||
                            !string.Equals(serieLimpia, compEnBd.SerieNumero ?? string.Empty, StringComparison.Ordinal) ||
                            compEnBd.Total != solicitud.Monto ||
                            compEnBd.FechaEmision.Date != solicitud.Fecha.Date;

                        if (intentaAlterarComprobanteCompartido)
                        {
                            throw new ReglaNegocioGastoException(
                                "No se puede modificar un comprobante que está compartido con otros gastos.");
                        }
                    }
                    else
                    {
                        string tipoEfectivo = !string.IsNullOrWhiteSpace(tipoLimpio)
                            ? tipoLimpio
                            : compEnBd.TipoComprobante;

                        // Validar coherencia tributaria sin inventar ni recalcular IGV automáticamente.
                        bool tieneDesglosePersistido = compEnBd.Subtotal != 0m || compEnBd.Igv != 0m;
                        if (tieneDesglosePersistido && !solicitud.DescartarDesgloseTributario)
                        {
                            bool monedaCambiada = !string.Equals(monedaCompActualNorm, monedaNormalizada, StringComparison.OrdinalIgnoreCase);
                            bool totalCambiado = gastoActual.Monto != solicitud.Monto || compEnBd.Total != solicitud.Monto;
                            bool esRxH = EsTipoReciboPorHonorarios(tipoEfectivo);

                            if (monedaCambiada)
                            {
                                throw new ReglaNegocioGastoException(
                                    "La moneda cambió respecto al desglose tributario registrado. Confirma guardar solo el importe total.");
                            }

                            if (esRxH && compEnBd.Igv > 0m)
                            {
                                throw new ReglaNegocioGastoException(
                                    "Un Recibo por Honorarios no corresponde a un IGV positivo. Confirma guardar solo el importe total.");
                            }

                            if (totalCambiado)
                            {
                                bool sumaExacta = compEnBd.Subtotal > 0m &&
                                                  compEnBd.Igv > 0m &&
                                                  (compEnBd.Subtotal + compEnBd.Igv) == solicitud.Monto;

                                if (!sumaExacta)
                                {
                                    throw new ReglaNegocioGastoException(
                                        "El importe total modificado no coincide con el desglose tributario registrado. Confirma guardar solo el importe total.");
                                }
                            }
                            else if (esRxH && compEnBd.Subtotal > 0m && compEnBd.Subtotal != solicitud.Monto)
                            {
                                throw new ReglaNegocioGastoException(
                                    "El subtotal registrado no coincide con el total del Recibo por Honorarios. Confirma guardar solo el importe total.");
                            }
                        }

                        if (!gastoActual.OrigenScanit &&
                            (string.IsNullOrWhiteSpace(compEnBd.RazonSocialEmisor) ||
                             string.Equals(compEnBd.RazonSocialEmisor, gastoActual.Descripcion, StringComparison.Ordinal)))
                        {
                            compEnBd.RazonSocialEmisor = descripcionLimpia;
                        }

                        compEnBd.TipoComprobante = tipoEfectivo;
                        compEnBd.RucEmisor = rucLimpio;
                        compEnBd.SerieNumero = serieLimpia;
                        compEnBd.FechaEmision = solicitud.Fecha;
                        compEnBd.Moneda = monedaNormalizada;
                        compEnBd.SimboloMoneda = simboloNormalizado;
                        compEnBd.Total = solicitud.Monto;

                        if (solicitud.DescartarDesgloseTributario)
                        {
                            compEnBd.Subtotal = 0m;
                            compEnBd.Igv = 0m;
                        }

                        // Conservar intactos: compEnBd.Id, compEnBd.ImagenRuta, compEnBd.ConfianzaOcr, compEnBd.ItemsResumen.
                        tran.Update(compEnBd);
                    }
                }

                // 7. Actualizar únicamente campos autorizados del gasto (conservar Id, UsuarioId, Estado, RendicionId, ComprobanteId, OrigenScanit).
                gastoActual.Descripcion = descripcionLimpia;
                gastoActual.Monto = solicitud.Monto;
                gastoActual.Moneda = monedaNormalizada;
                gastoActual.SimboloMoneda = simboloNormalizado;
                gastoActual.Fecha = solicitud.Fecha;
                gastoActual.CategoriaGastoId = categoriaCanon.Id;

                tran.Update(gastoActual);

                // 8. Recalcular totales de la rendición borrador en la misma transacción.
                if (rendicionActualEnBd is not null)
                {
                    var relActual = relacionesExistentes[0];
                    relActual.Monto = gastoActual.Monto;
                    tran.Update(relActual);

                    RecalcularRendicionBorradorEnTransaccion(tran, rendicionActualEnBd, uid);
                }
            });

            return true;
        }
        catch (ReglaNegocioGastoException ex)
        {
            _ultimoError = ex.Message;
            System.Diagnostics.Debug.WriteLine($"[SQLITE-GASTOS-VALIDACION] {_ultimoError}");
            return false;
        }
        catch (Exception ex)
        {
            _ultimoError = $"No se pudo actualizar el gasto en SQLite: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[SQLITE-GASTOS] {_ultimoError}");
            return false;
        }
    }

    public Task<bool> EliminarGastoAsync(string id) =>
        EliminarGastoInternoAsync(id, generacionEsperada: null, uidEsperado: null);

    public Task<bool> EliminarGastoSiSesionVigenteAsync(string id, long generacionEsperada, string? uidEsperado) =>
        EliminarGastoInternoAsync(id, generacionEsperada, uidEsperado);

    private async Task<bool> EliminarGastoInternoAsync(string id, long? generacionEsperada, string? uidEsperado)
    {
        if (string.IsNullOrWhiteSpace(id))
            return false;

        try
        {
            _ultimoError = null;
            string? uid;
            if (generacionEsperada.HasValue)
            {
                if (!EsSesionEsperadaVigente(generacionEsperada.Value, uidEsperado))
                {
                    _ultimoError = "La sesión cambió o expiró antes de eliminar el gasto.";
                    return false;
                }
                uid = uidEsperado;
            }
            else
            {
                uid = await ObtenerUidUsuarioActualAsync();
            }

            if (string.IsNullOrWhiteSpace(uid))
            {
                _ultimoError = "No se puede eliminar el gasto sin una sesión de usuario válida.";
                return false;
            }

            await _sqlite.EjecutarEnTransaccionAsync(tran =>
            {
                if (generacionEsperada.HasValue && !EsSesionEsperadaVigente(generacionEsperada.Value, uid))
                {
                    throw new ReglaNegocioGastoException(
                        "La sesión cambió o expiró antes de confirmar la eliminación del gasto.");
                }

                var gasto = tran.Find<Gasto>(id);
                if (gasto is null || !string.Equals(gasto.UsuarioId, uid, StringComparison.Ordinal))
                {
                    throw new ReglaNegocioGastoException(
                        "El gasto no existe o no pertenece al usuario actual.");
                }

                // Regla de integridad financiera (H-002): no permitir eliminar gastos con estado administrativo
                if (string.Equals(gasto.Estado, "Aprobado", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(gasto.Estado, "Rechazado", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ReglaNegocioGastoException(
                        $"No se puede eliminar un gasto en estado '{gasto.Estado}'.");
                }

                var relaciones = tran.Table<RendicionGasto>()
                    .Where(rg => rg.GastoId == id)
                    .ToList();

                if (relaciones.Count > 1)
                {
                    throw new ReglaNegocioGastoException(
                        "No se puede eliminar el gasto porque existen relaciones duplicadas en rendiciones_gastos.");
                }

                bool tieneCampo = !string.IsNullOrWhiteSpace(gasto.RendicionId);
                bool tieneTabla = relaciones.Count == 1;
                if (tieneCampo != tieneTabla ||
                    (tieneCampo && !string.Equals(gasto.RendicionId, relaciones[0].RendicionId, StringComparison.Ordinal)))
                {
                    throw new ReglaNegocioGastoException(
                        "No se puede eliminar el gasto porque presenta relaciones inconsistentes entre Gasto.RendicionId y rendiciones_gastos.");
                }

                if (tieneCampo)
                {
                    var rendicion = tran.Find<Rendicion>(gasto.RendicionId!);
                    if (rendicion is null || !string.Equals(rendicion.UsuarioId, uid, StringComparison.Ordinal))
                    {
                        throw new ReglaNegocioGastoException(
                            "No se puede eliminar el gasto porque la rendición asociada no existe o pertenece a otro usuario.");
                    }

                    // Solo se permite eliminar gastos asociados a una rendición en Borrador,
                    // recalculando relaciones, cantidad y total atómicamente.
                    if (!string.Equals(rendicion.Estado, "Borrador", StringComparison.OrdinalIgnoreCase))
                    {
                        var etiquetaEstado = string.Equals(rendicion.Estado, "Enviada", StringComparison.OrdinalIgnoreCase)
                            ? "Pendiente de envío"
                            : rendicion.Estado;

                        throw new ReglaNegocioGastoException(
                            $"No se puede eliminar un gasto asociado a una rendición en estado '{etiquetaEstado}'.");
                    }

                    gasto.RendicionId = null;
                    gasto.Estado = "Pendiente";
                    tran.Update(gasto);

                    foreach (var rel in relaciones)
                    {
                        tran.Delete(rel);
                    }

                    RecalcularRendicionBorradorEnTransaccion(tran, rendicion, uid);
                }
                else
                {
                    foreach (var rel in relaciones)
                    {
                        tran.Delete(rel);
                    }
                }

                tran.Delete<Gasto>(id);

                // Eliminar el comprobante ÚNICAMENTE si ningún otro gasto lo referencia
                if (!string.IsNullOrWhiteSpace(gasto.ComprobanteId))
                {
                    int otrasReferencias = tran.Table<Gasto>()
                        .Count(g => g.ComprobanteId == gasto.ComprobanteId && g.Id != id);

                    if (otrasReferencias == 0)
                    {
                        tran.Delete<Comprobante>(gasto.ComprobanteId);
                    }
                }
            });

            return true;
        }
        catch (ReglaNegocioGastoException ex)
        {
            _ultimoError = ex.Message;
            System.Diagnostics.Debug.WriteLine($"[SQLITE-GASTOS-VALIDACION] {_ultimoError}");
            return false;
        }
        catch (Exception ex)
        {
            _ultimoError = $"No se pudo eliminar el gasto de SQLite: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[SQLITE-GASTOS] {_ultimoError}");
            return false;
        }
    }

    private static void RecalcularRendicionBorradorEnTransaccion(
        SQLiteConnection tran,
        Rendicion rendicionBorrador,
        string uid)
    {
        var gastosEnRendicion = tran.Table<Gasto>()
            .Where(g => g.RendicionId == rendicionBorrador.Id)
            .ToList();

        var relacionesEnRendicion = tran.Table<RendicionGasto>()
            .Where(rg => rg.RendicionId == rendicionBorrador.Id)
            .ToList();

        if (gastosEnRendicion.Any(g => !string.Equals(g.UsuarioId, uid, StringComparison.Ordinal)))
        {
            throw new ReglaNegocioGastoException(
                "Inconsistencia detectada: la rendición en borrador contiene gastos de otro usuario.");
        }

        var idsPorCampo = gastosEnRendicion.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        var idsPorTabla = relacionesEnRendicion.Select(rg => rg.GastoId).ToHashSet(StringComparer.Ordinal);

        if (gastosEnRendicion.Count != relacionesEnRendicion.Count || !idsPorCampo.SetEquals(idsPorTabla))
        {
            throw new ReglaNegocioGastoException(
                "Inconsistencia bilateral detectada al recalcular la rendición en borrador.");
        }

        rendicionBorrador.Total = gastosEnRendicion.Sum(g => g.Monto);
        rendicionBorrador.CantidadGastos = gastosEnRendicion.Count;
        tran.Update(rendicionBorrador);
    }

    public async Task<IEnumerable<CategoriaGasto>> ObtenerCategoriasAsync()
    {
        try
        {
            var db = await _sqlite.ObtenerConexionAsync();
            var categorias = await db.Table<CategoriaGasto>()
                .Where(c => c.Activo)
                .ToListAsync();

            if (categorias.Count > 0)
            {
                return categorias;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLITE-GASTOS] Error leyendo categorías: {ex.Message}");
        }

        return SqliteServicio.CategoriasPredeterminadas;
    }
}
