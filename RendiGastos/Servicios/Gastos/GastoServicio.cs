using RendiGastos.Modelos.Gastos;
using RendiGastos.Modelos.Rendiciones;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.BaseDatos;
using SQLite;

namespace RendiGastos.Servicios.Gastos;

public class GastoServicio : IGastoServicio
{
    private readonly SqliteServicio _sqlite;
    private readonly IAutenticacionServicio _autenticacion;
    private string? _ultimoError;

    private sealed class ReglaNegocioGastoException : Exception
    {
        public ReglaNegocioGastoException(string message) : base(message) { }
    }

    public GastoServicio(SqliteServicio sqlite, IAutenticacionServicio autenticacion)
    {
        _sqlite = sqlite ?? throw new ArgumentNullException(nameof(sqlite));
        _autenticacion = autenticacion ?? throw new ArgumentNullException(nameof(autenticacion));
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
            _ultimoError = $"No se pudo guardar el gasto en SQLite: {ex.Message}";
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
