using RendiGastos.Modelos.Gastos;
using RendiGastos.Modelos.Rendiciones;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.BaseDatos;
using SQLite;

namespace RendiGastos.Servicios.Rendiciones;

public class RendicionServicio : IRendicionServicio
{
    private readonly SqliteServicio _sqlite;
    private readonly IAutenticacionServicio _autenticacion;
    private string? _ultimoError;

    private sealed class ReglaNegocioRendicionException : Exception
    {
        public ReglaNegocioRendicionException(string message) : base(message) { }
    }

    public RendicionServicio(SqliteServicio sqlite, IAutenticacionServicio autenticacion)
    {
        _sqlite = sqlite ?? throw new ArgumentNullException(nameof(sqlite));
        _autenticacion = autenticacion ?? throw new ArgumentNullException(nameof(autenticacion));
    }

    public string? UltimoError => _ultimoError;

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

    private static bool PermiteLiberarGastoAPendiente(string? estadoActual)
    {
        return string.Equals(estadoActual, "En Rendición", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(estadoActual, "Pendiente", StringComparison.OrdinalIgnoreCase);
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

    private static async Task<List<RendicionGasto>> ObtenerRelacionesPorRendicionesAsync(
        SQLiteAsyncConnection db,
        IReadOnlyCollection<string> rendicionIds)
    {
        var resultado = new List<RendicionGasto>();
        if (rendicionIds.Count == 0)
            return resultado;

        var ids = rendicionIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        const int tamanoLote = 100;
        for (int i = 0; i < ids.Count; i += tamanoLote)
        {
            var lote = ids.Skip(i).Take(tamanoLote).ToList();
            var placeholders = string.Join(",", Enumerable.Repeat("?", lote.Count));
            var sql = $"SELECT * FROM \"rendiciones_gastos\" WHERE \"RendicionId\" IN ({placeholders});";
            var filas = await db.QueryAsync<RendicionGasto>(sql, lote.Cast<object>().ToArray());
            resultado.AddRange(filas);
        }

        return resultado;
    }

    private static async Task<List<Gasto>> ObtenerGastosPorIdsDeUsuarioAsync(
        SQLiteAsyncConnection db,
        string uid,
        IReadOnlyCollection<string> gastoIds)
    {
        var resultado = new List<Gasto>();
        if (gastoIds.Count == 0)
            return resultado;

        var ids = gastoIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        const int tamanoLote = 100;
        for (int i = 0; i < ids.Count; i += tamanoLote)
        {
            var lote = ids.Skip(i).Take(tamanoLote).ToList();
            var placeholders = string.Join(",", Enumerable.Repeat("?", lote.Count));
            var sql = $"SELECT * FROM \"gastos\" WHERE \"UsuarioId\" = ? AND \"Id\" IN ({placeholders});";
            var parametros = new object[lote.Count + 1];
            parametros[0] = uid;
            for (int j = 0; j < lote.Count; j++)
            {
                parametros[j + 1] = lote[j];
            }

            var filas = await db.QueryAsync<Gasto>(sql, parametros);
            resultado.AddRange(filas);
        }

        return resultado;
    }

    private static async Task<List<Comprobante>> ObtenerComprobantesPorIdsAsync(
        SQLiteAsyncConnection db,
        IReadOnlyCollection<string> comprobanteIds)
    {
        var resultado = new List<Comprobante>();
        if (comprobanteIds.Count == 0)
            return resultado;

        var ids = comprobanteIds.Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToList();
        const int tamanoLote = 100;
        for (int i = 0; i < ids.Count; i += tamanoLote)
        {
            var lote = ids.Skip(i).Take(tamanoLote).ToList();
            var placeholders = string.Join(",", Enumerable.Repeat("?", lote.Count));
            var sql = $"SELECT * FROM \"comprobantes\" WHERE \"Id\" IN ({placeholders});";
            var filas = await db.QueryAsync<Comprobante>(sql, lote.Cast<object>().ToArray());
            resultado.AddRange(filas);
        }

        return resultado;
    }

    private static void CalcularTotalesPorMoneda(
        IEnumerable<Gasto> gastos,
        out decimal totalPen,
        out decimal totalUsd,
        out bool tienePen,
        out bool tieneUsd)
    {
        totalPen = 0m;
        totalUsd = 0m;
        tienePen = false;
        tieneUsd = false;

        foreach (var g in gastos)
        {
            if (IntentarNormalizarMoneda(g.Moneda, out var monedaNorm, out _) &&
                string.Equals(monedaNorm, "USD", StringComparison.OrdinalIgnoreCase))
            {
                totalUsd += g.Monto;
                tieneUsd = true;
            }
            else
            {
                totalPen += g.Monto;
                tienePen = true;
            }
        }
    }

    public async Task<IEnumerable<Rendicion>> ObtenerRendicionesAsync()
    {
        var resumenes = await ObtenerRendicionesConResumenAsync();
        return resumenes.Select(r => r.Rendicion).ToList();
    }

    public async Task<IReadOnlyList<RendicionResumenLista>> ObtenerRendicionesConResumenAsync()
    {
        try
        {
            _ultimoError = null;
            var uid = await ObtenerUidUsuarioActualAsync();
            if (string.IsNullOrWhiteSpace(uid))
            {
                _ultimoError = "No existe una sesión de usuario válida.";
                return Array.Empty<RendicionResumenLista>();
            }

            var db = await _sqlite.ObtenerConexionAsync();

            var rendiciones = await db.Table<Rendicion>()
                .Where(r => r.UsuarioId == uid)
                .ToListAsync();

            if (rendiciones.Count == 0)
            {
                return Array.Empty<RendicionResumenLista>();
            }

            var idsRendicionesUsuario = rendiciones
                .Select(r => r.Id)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var relaciones = await ObtenerRelacionesPorRendicionesAsync(db, idsRendicionesUsuario);

            var relacionesPorRendicion = relaciones
                .GroupBy(rg => rg.RendicionId, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Select(x => x.GastoId).ToList(), StringComparer.OrdinalIgnoreCase);

            var gastoIds = relaciones
                .Select(rg => rg.GastoId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var gastosUsuario = await ObtenerGastosPorIdsDeUsuarioAsync(db, uid, gastoIds);
            var gastosPorId = gastosUsuario.ToDictionary(g => g.Id, StringComparer.Ordinal);

            var resultado = new List<RendicionResumenLista>(rendiciones.Count);
            foreach (var rendicion in rendiciones.OrderByDescending(r => r.FechaCreacion))
            {
                var gastosAsociados = new List<Gasto>();
                if (relacionesPorRendicion.TryGetValue(rendicion.Id, out var gastosIds))
                {
                    rendicion.GastosIds = gastosIds;
                    if (rendicion.CantidadGastos == 0)
                    {
                        rendicion.CantidadGastos = gastosIds.Count;
                    }

                    foreach (var gId in gastosIds)
                    {
                        if (gastosPorId.TryGetValue(gId, out var gasto))
                        {
                            gastosAsociados.Add(gasto);
                        }
                    }
                }

                CalcularTotalesPorMoneda(
                    gastosAsociados,
                    out var totalPen,
                    out var totalUsd,
                    out var tienePen,
                    out var tieneUsd);

                if (!tienePen && !tieneUsd && rendicion.Total > 0)
                {
                    if (IntentarNormalizarMoneda(rendicion.Moneda, out var monedaRend, out _) &&
                        string.Equals(monedaRend, "USD", StringComparison.OrdinalIgnoreCase))
                    {
                        totalUsd = rendicion.Total;
                        tieneUsd = true;
                    }
                    else
                    {
                        totalPen = rendicion.Total;
                        tienePen = true;
                    }
                }

                resultado.Add(new RendicionResumenLista
                {
                    Rendicion = rendicion,
                    TotalPen = totalPen,
                    TotalUsd = totalUsd,
                    TieneGastosPen = tienePen,
                    TieneGastosUsd = tieneUsd
                });
            }

            return resultado;
        }
        catch (Exception ex)
        {
            _ultimoError = $"Error al obtener rendiciones de SQLite: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[SQLITE-RENDICIONES] {_ultimoError}");
            return Array.Empty<RendicionResumenLista>();
        }
    }

    public async Task<Rendicion?> ObtenerRendicionPorIdAsync(string id)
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
            var rendicion = await db.Table<Rendicion>()
                .Where(r => r.Id == id && r.UsuarioId == uid)
                .FirstOrDefaultAsync();

            if (rendicion is null)
                return null;

            var relaciones = await db.Table<RendicionGasto>()
                .Where(rg => rg.RendicionId == id)
                .ToListAsync();

            rendicion.GastosIds = relaciones.Select(rg => rg.GastoId).ToList();
            return rendicion;
        }
        catch (Exception ex)
        {
            _ultimoError = $"Error al obtener rendición en SQLite: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[SQLITE-RENDICIONES] {_ultimoError}");
            return null;
        }
    }

    public async Task<RendicionDetalleInfo?> ObtenerDetalleRendicionAsync(string id)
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
            var rendicion = await db.Table<Rendicion>()
                .Where(r => r.Id == id && r.UsuarioId == uid)
                .FirstOrDefaultAsync();

            if (rendicion is null)
                return null;

            var relaciones = await db.Table<RendicionGasto>()
                .Where(rg => rg.RendicionId == id)
                .ToListAsync();

            var gastosIds = relaciones
                .Select(rg => rg.GastoId)
                .Where(gId => !string.IsNullOrWhiteSpace(gId))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            rendicion.GastosIds = gastosIds;

            var gastos = await ObtenerGastosPorIdsDeUsuarioAsync(db, uid, gastosIds);
            var categorias = await db.Table<CategoriaGasto>().ToListAsync();
            var categoriasPorId = categorias.ToDictionary(c => c.Id, StringComparer.OrdinalIgnoreCase);

            var comprobanteIds = gastos
                .Where(g => !string.IsNullOrWhiteSpace(g.ComprobanteId))
                .Select(g => g.ComprobanteId!)
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var comprobantes = await ObtenerComprobantesPorIdsAsync(db, comprobanteIds);
            var comprobantesPorId = comprobantes.ToDictionary(c => c.Id, StringComparer.Ordinal);

            foreach (var g in gastos)
            {
                if (!string.IsNullOrWhiteSpace(g.CategoriaGastoId) &&
                    categoriasPorId.TryGetValue(g.CategoriaGastoId, out var cat))
                {
                    g.Categoria = cat;
                }

                if (!string.IsNullOrWhiteSpace(g.ComprobanteId) &&
                    comprobantesPorId.TryGetValue(g.ComprobanteId, out var comp))
                {
                    g.Comprobante = comp;
                }
            }

            var gastosOrdenados = gastos.OrderByDescending(g => g.Fecha).ToList();
            CalcularTotalesPorMoneda(
                gastosOrdenados,
                out var totalPen,
                out var totalUsd,
                out var tienePen,
                out var tieneUsd);

            return new RendicionDetalleInfo
            {
                Rendicion = rendicion,
                Gastos = gastosOrdenados,
                TotalPen = totalPen,
                TotalUsd = totalUsd,
                TieneGastosPen = tienePen,
                TieneGastosUsd = tieneUsd
            };
        }
        catch (Exception ex)
        {
            _ultimoError = $"Error al obtener el detalle de la rendición: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[SQLITE-RENDICIONES] {_ultimoError}");
            return null;
        }
    }

    public Task<bool> CrearRendicionAsync(Rendicion rendicion)
    {
        return GuardarRendicionInternoAsync(rendicion, generacionEsperada: null, uidEsperado: null);
    }

    public Task<bool> GuardarRendicionAsync(Rendicion rendicion)
    {
        return GuardarRendicionInternoAsync(rendicion, generacionEsperada: null, uidEsperado: null);
    }

    public Task<bool> GuardarRendicionSiSesionVigenteAsync(Rendicion rendicion, long generacionEsperada, string? uidEsperado)
    {
        return GuardarRendicionInternoAsync(rendicion, generacionEsperada, uidEsperado);
    }

    private async Task<bool> GuardarRendicionInternoAsync(Rendicion rendicion, long? generacionEsperada, string? uidEsperado)
    {
        if (rendicion is null)
            return false;

        try
        {
            _ultimoError = null;
            string? uid;
            if (generacionEsperada.HasValue)
            {
                if (!EsSesionEsperadaVigente(generacionEsperada.Value, uidEsperado))
                {
                    _ultimoError = "La sesión cambió o expiró antes de guardar la rendición.";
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
                _ultimoError = "No se puede guardar la rendición sin una sesión de usuario válida.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(rendicion.Titulo))
            {
                _ultimoError = "El título de la rendición es obligatorio.";
                return false;
            }

            // 1. Validar estado destino permitido (únicamente Borrador o Enviada; nunca Aprobada ni Rechazada)
            string estadoDestino = string.IsNullOrWhiteSpace(rendicion.Estado)
                ? "Borrador"
                : rendicion.Estado.Trim();

            if (string.Equals(estadoDestino, "Borrador", StringComparison.OrdinalIgnoreCase))
            {
                estadoDestino = "Borrador";
            }
            else if (string.Equals(estadoDestino, "Enviada", StringComparison.OrdinalIgnoreCase))
            {
                estadoDestino = "Enviada";
            }
            else
            {
                _ultimoError = $"No está permitido guardar una rendición con el estado '{estadoDestino}'. Solo se permiten 'Borrador' y 'Enviada'.";
                return false;
            }

            // 2. Validar lista GastosIds (rechazar identificadores nulos/vacíos o duplicados)
            var listaIdsEntrada = rendicion.GastosIds ?? new List<string>();
            if (listaIdsEntrada.Any(string.IsNullOrWhiteSpace))
            {
                _ultimoError = "La lista de gastos de la rendición contiene identificadores vacíos o inválidos.";
                return false;
            }

            var idsSolicitadosSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var idsSolicitadosOrdenados = new List<string>(listaIdsEntrada.Count);
            foreach (var rawId in listaIdsEntrada)
            {
                var limpioId = rawId.Trim();
                if (!idsSolicitadosSet.Add(limpioId))
                {
                    _ultimoError = $"La lista de gastos contiene el identificador duplicado '{limpioId}'.";
                    return false;
                }
                idsSolicitadosOrdenados.Add(limpioId);
            }

            if (estadoDestino == "Enviada" && idsSolicitadosOrdenados.Count == 0)
            {
                _ultimoError = "No se puede preparar para envío una rendición sin gastos asociados.";
                return false;
            }

            if (generacionEsperada.HasValue && !EsSesionEsperadaVigente(generacionEsperada.Value, uid))
            {
                _ultimoError = "La sesión cambió o expiró antes de confirmar el guardado de la rendición.";
                return false;
            }

            await _sqlite.EjecutarEnTransaccionAsync(tran =>
            {
                if (generacionEsperada.HasValue && !EsSesionEsperadaVigente(generacionEsperada.Value, uid))
                {
                    throw new ReglaNegocioRendicionException(
                        "La sesión cambió o expiró antes de confirmar el guardado de la rendición.");
                }

                Rendicion? rendicionEnBd = null;
                if (!string.IsNullOrWhiteSpace(rendicion.Id))
                {
                    rendicionEnBd = tran.Find<Rendicion>(rendicion.Id);
                }
                else
                {
                    rendicion.Id = GenerarId();
                }

                List<Gasto> gastosPreviosPorCampo;
                List<RendicionGasto> relacionesPreviasEnTabla;

                if (rendicionEnBd is not null)
                {
                    // Validar propiedad por UID real en SQLite
                    if (!string.Equals(rendicionEnBd.UsuarioId, uid, StringComparison.Ordinal))
                    {
                        throw new ReglaNegocioRendicionException(
                            "No tiene permisos para modificar una rendición que pertenece a otro usuario.");
                    }

                    // Validar estado real en SQLite: solo Borrador es editable (Enviada, Aprobada y Rechazada son inmutables)
                    if (!string.Equals(rendicionEnBd.Estado, "Borrador", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ReglaNegocioRendicionException(
                            $"No se puede modificar una rendición cuyo estado actual en base de datos es '{rendicionEnBd.Estado}'.");
                    }

                    // Verificar integridad bilateral previa de la rendición en Borrador antes de modificar datos
                    ValidarIntegridadBilateralRendicionExistente(
                        tran,
                        rendicionEnBd.Id,
                        uid,
                        out gastosPreviosPorCampo,
                        out relacionesPreviasEnTabla);
                }
                else
                {
                    // Es una rendición nueva: verificar que no existan relaciones huérfanas previas con ese mismo Id
                    gastosPreviosPorCampo = tran.Table<Gasto>()
                        .Where(g => g.RendicionId == rendicion.Id)
                        .ToList();

                    relacionesPreviasEnTabla = tran.Table<RendicionGasto>()
                        .Where(rg => rg.RendicionId == rendicion.Id)
                        .ToList();

                    if (gastosPreviosPorCampo.Count > 0 || relacionesPreviasEnTabla.Count > 0)
                    {
                        throw new ReglaNegocioRendicionException(
                            "Existen relaciones huérfanas previas en la base de datos para el identificador de rendición indicado.");
                    }
                }

                // 3. Validar cada gasto que sería desasociado del Borrador (solo se puede devolver a Pendiente si su estado lo permite)
                var gastosADesasociar = gastosPreviosPorCampo
                    .Where(g => !idsSolicitadosSet.Contains(g.Id))
                    .ToList();

                foreach (var gastoSaliente in gastosADesasociar)
                {
                    if (!PermiteLiberarGastoAPendiente(gastoSaliente.Estado))
                    {
                        throw new ReglaNegocioRendicionException(
                            $"No se puede quitar el gasto '{gastoSaliente.Descripcion}' de la rendición porque su estado es '{gastoSaliente.Estado}'.");
                    }
                }

                // 4. Validar todos los gastos solicitados y sus relaciones bilaterales
                var gastosValidados = new List<Gasto>(idsSolicitadosOrdenados.Count);
                string? monedaUnicaGastos = null;
                string? simboloUnicoGastos = null;

                foreach (var gastoId in idsSolicitadosOrdenados)
                {
                    var gasto = tran.Find<Gasto>(gastoId);
                    if (gasto is null || !string.Equals(gasto.UsuarioId, uid, StringComparison.Ordinal))
                    {
                        throw new ReglaNegocioRendicionException(
                            $"El gasto '{gastoId}' no existe o no pertenece al usuario autenticado.");
                    }

                    if (gasto.Monto <= 0)
                    {
                        throw new ReglaNegocioRendicionException(
                            $"El gasto '{gasto.Descripcion}' tiene un monto inválido ({gasto.Monto}).");
                    }

                    if (string.Equals(gasto.Estado, "Aprobado", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(gasto.Estado, "Rechazado", StringComparison.OrdinalIgnoreCase) ||
                        !PermiteLiberarGastoAPendiente(gasto.Estado))
                    {
                        throw new ReglaNegocioRendicionException(
                            $"El gasto '{gasto.Descripcion}' no puede incluirse porque su estado es '{gasto.Estado}'.");
                    }

                    var relsDeEsteGasto = tran.Table<RendicionGasto>()
                        .Where(rg => rg.GastoId == gasto.Id)
                        .ToList();

                    if (relsDeEsteGasto.Count > 1)
                    {
                        throw new ReglaNegocioRendicionException(
                            $"El gasto '{gasto.Descripcion}' tiene relaciones duplicadas en rendiciones_gastos.");
                    }

                    bool tieneRendicionEnGasto = !string.IsNullOrWhiteSpace(gasto.RendicionId);
                    bool tieneRendicionEnTabla = relsDeEsteGasto.Count == 1;

                    if (tieneRendicionEnGasto != tieneRendicionEnTabla ||
                        (tieneRendicionEnGasto && !string.Equals(gasto.RendicionId, relsDeEsteGasto[0].RendicionId, StringComparison.Ordinal)))
                    {
                        throw new ReglaNegocioRendicionException(
                            $"El gasto '{gasto.Descripcion}' presenta una relación unilateral o inconsistente entre Gasto.RendicionId y rendiciones_gastos.");
                    }

                    if (tieneRendicionEnGasto)
                    {
                        var rendicionRelacionada = tran.Find<Rendicion>(gasto.RendicionId!);
                        if (rendicionRelacionada is null)
                        {
                            throw new ReglaNegocioRendicionException(
                                $"El gasto '{gasto.Descripcion}' apunta a una rendición inexistente ('{gasto.RendicionId}').");
                        }

                        if (!string.Equals(rendicionRelacionada.UsuarioId, uid, StringComparison.Ordinal))
                        {
                            throw new ReglaNegocioRendicionException(
                                $"El gasto '{gasto.Descripcion}' está vinculado a una rendición de otro usuario.");
                        }

                        if (!string.Equals(rendicionRelacionada.Id, rendicion.Id, StringComparison.Ordinal))
                        {
                            throw new ReglaNegocioRendicionException(
                                $"El gasto '{gasto.Descripcion}' ya está asociado a otra rendición ('{rendicionRelacionada.Titulo}').");
                        }
                    }

                    if (!IntentarNormalizarMoneda(gasto.Moneda, out string monedaGastoNorm, out string simboloGastoNorm))
                    {
                        throw new ReglaNegocioRendicionException(
                            $"El gasto '{gasto.Descripcion}' tiene una moneda no admitida ('{gasto.Moneda}').");
                    }

                    if (!string.IsNullOrWhiteSpace(gasto.ComprobanteId))
                    {
                        var comp = tran.Find<Comprobante>(gasto.ComprobanteId);
                        if (comp is null)
                        {
                            throw new ReglaNegocioRendicionException(
                                $"El comprobante asociado al gasto '{gasto.Descripcion}' no existe.");
                        }

                        if (!IntentarNormalizarMoneda(comp.Moneda, out string monedaCompNorm, out _) ||
                            !string.Equals(monedaGastoNorm, monedaCompNorm, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new ReglaNegocioRendicionException(
                                $"El gasto '{gasto.Descripcion}' y su comprobante tienen monedas contradictorias.");
                        }
                    }

                    if (monedaUnicaGastos is null)
                    {
                        monedaUnicaGastos = monedaGastoNorm;
                        simboloUnicoGastos = simboloGastoNorm;
                    }
                    else if (!string.Equals(monedaUnicaGastos, monedaGastoNorm, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ReglaNegocioRendicionException(
                            "No se permite mezclar gastos en PEN y USD dentro de una misma rendición.");
                    }

                    gastosValidados.Add(gasto);
                }

                // 5. Determinar y validar la moneda de la rendición
                string monedaRendicionNorm;
                string simboloRendicionNorm;

                if (!string.IsNullOrWhiteSpace(rendicion.Moneda))
                {
                    if (!IntentarNormalizarMoneda(rendicion.Moneda, out monedaRendicionNorm, out simboloRendicionNorm))
                    {
                        throw new ReglaNegocioRendicionException(
                            $"La moneda de la rendición ('{rendicion.Moneda}') no es válida. Solo se permiten PEN y USD.");
                    }

                    if (monedaUnicaGastos is not null &&
                        !string.Equals(monedaRendicionNorm, monedaUnicaGastos, StringComparison.OrdinalIgnoreCase))
                    {
                        throw new ReglaNegocioRendicionException(
                            $"La moneda de la rendición ({monedaRendicionNorm}) no coincide con la moneda de los gastos seleccionados ({monedaUnicaGastos}).");
                    }
                }
                else if (monedaUnicaGastos is not null && simboloUnicoGastos is not null)
                {
                    monedaRendicionNorm = monedaUnicaGastos;
                    simboloRendicionNorm = simboloUnicoGastos;
                }
                else
                {
                    monedaRendicionNorm = "PEN";
                    simboloRendicionNorm = "S/";
                }

                // 6. Aplicar cambios de forma atómica dentro de la transacción
                // 6.1 Eliminar todas las filas previas de rendiciones_gastos de esta rendición
                foreach (var relPrevia in relacionesPreviasEnTabla)
                {
                    tran.Delete(relPrevia);
                }

                // 6.2 Liberar los gastos que salieron del Borrador
                foreach (var gastoSaliente in gastosADesasociar)
                {
                    gastoSaliente.RendicionId = null;
                    gastoSaliente.Estado = "Pendiente";
                    tran.Update(gastoSaliente);
                }

                // 6.3 Actualizar gastos incluidos e insertar relaciones únicas en rendiciones_gastos
                decimal sumaTotal = 0m;
                foreach (var gastoIncluido in gastosValidados)
                {
                    gastoIncluido.RendicionId = rendicion.Id;
                    gastoIncluido.Estado = "En Rendición";
                    gastoIncluido.Moneda = monedaRendicionNorm;
                    gastoIncluido.SimboloMoneda = simboloRendicionNorm;
                    tran.Update(gastoIncluido);

                    tran.Insert(new RendicionGasto
                    {
                        Id = $"{rendicion.Id}_{gastoIncluido.Id}",
                        RendicionId = rendicion.Id,
                        GastoId = gastoIncluido.Id,
                        Monto = gastoIncluido.Monto
                    });

                    sumaTotal += gastoIncluido.Monto;
                }

                // 6.4 Persistir la rendición con totales, cantidades y estados verificados
                rendicion.UsuarioId = uid;
                rendicion.Estado = estadoDestino;
                rendicion.Moneda = monedaRendicionNorm;
                rendicion.SimboloMoneda = simboloRendicionNorm;
                rendicion.Total = sumaTotal;
                rendicion.CantidadGastos = gastosValidados.Count;
                rendicion.GastosIds = gastosValidados.Select(g => g.Id).ToList();

                if (rendicionEnBd is not null)
                {
                    rendicion.FechaCreacion = rendicionEnBd.FechaCreacion;
                }
                else if (rendicion.FechaCreacion == default)
                {
                    rendicion.FechaCreacion = DateTime.Now;
                }

                if (estadoDestino == "Enviada")
                {
                    rendicion.FechaEnvio ??= DateTime.Now;
                }
                else
                {
                    rendicion.FechaEnvio = null;
                }

                if (rendicionEnBd is null)
                {
                    tran.Insert(rendicion);
                }
                else
                {
                    tran.Update(rendicion);
                }
            });

            return true;
        }
        catch (ReglaNegocioRendicionException ex)
        {
            _ultimoError = ex.Message;
            System.Diagnostics.Debug.WriteLine($"[SQLITE-RENDICIONES-VALIDACION] {_ultimoError}");
            return false;
        }
        catch (Exception ex)
        {
            _ultimoError = $"No se pudo guardar la rendición en SQLite: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[SQLITE-RENDICIONES] {_ultimoError}");
            return false;
        }
    }

    public Task<bool> EliminarRendicionAsync(string id)
    {
        return EliminarRendicionInternoAsync(id, generacionEsperada: null, uidEsperado: null);
    }

    public Task<bool> EliminarRendicionSiSesionVigenteAsync(string id, long generacionEsperada, string? uidEsperado)
    {
        return EliminarRendicionInternoAsync(id, generacionEsperada, uidEsperado);
    }

    private async Task<bool> EliminarRendicionInternoAsync(string id, long? generacionEsperada, string? uidEsperado)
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
                    _ultimoError = "La sesión cambió o expiró antes de eliminar la rendición.";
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
                _ultimoError = "No se puede eliminar la rendición sin una sesión de usuario válida.";
                return false;
            }

            await _sqlite.EjecutarEnTransaccionAsync(tran =>
            {
                if (generacionEsperada.HasValue && !EsSesionEsperadaVigente(generacionEsperada.Value, uid))
                {
                    throw new ReglaNegocioRendicionException(
                        "La sesión cambió o expiró antes de confirmar la eliminación de la rendición.");
                }

                var rendicion = tran.Find<Rendicion>(id);
                if (rendicion is null || !string.Equals(rendicion.UsuarioId, uid, StringComparison.Ordinal))
                {
                    throw new ReglaNegocioRendicionException(
                        "La rendición no existe o no pertenece al usuario actual.");
                }

                // Validar el estado real en SQLite: solo Borrador puede eliminarse (Enviada, Aprobada y Rechazada son inmutables - Opción 3.A)
                if (!string.Equals(rendicion.Estado, "Borrador", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ReglaNegocioRendicionException(
                        $"No se puede eliminar una rendición cuyo estado actual es '{rendicion.Estado}'.");
                }

                // Validar integridad bilateral antes de alterar cualquier registro
                ValidarIntegridadBilateralRendicionExistente(
                    tran,
                    id,
                    uid,
                    out var gastosAsociados,
                    out var relaciones);

                // Verificar que todos los gastos asociados permitan volver a Pendiente (abortar si alguno es Aprobado o Rechazado)
                foreach (var gasto in gastosAsociados)
                {
                    if (!PermiteLiberarGastoAPendiente(gasto.Estado))
                    {
                        throw new ReglaNegocioRendicionException(
                            $"No se puede eliminar la rendición porque el gasto asociado '{gasto.Descripcion}' se encuentra en estado '{gasto.Estado}'.");
                    }
                }

                // Liberar gastos a Pendiente y limpiar sus vínculos de forma atómica
                foreach (var gasto in gastosAsociados)
                {
                    gasto.RendicionId = null;
                    gasto.Estado = "Pendiente";
                    tran.Update(gasto);
                }

                foreach (var rel in relaciones)
                {
                    tran.Delete(rel);
                }

                tran.Delete<Rendicion>(id);
            });

            return true;
        }
        catch (ReglaNegocioRendicionException ex)
        {
            _ultimoError = ex.Message;
            System.Diagnostics.Debug.WriteLine($"[SQLITE-RENDICIONES-VALIDACION] {_ultimoError}");
            return false;
        }
        catch (Exception ex)
        {
            _ultimoError = $"No se pudo eliminar la rendición de SQLite: {ex.Message}";
            System.Diagnostics.Debug.WriteLine($"[SQLITE-RENDICIONES] {_ultimoError}");
            return false;
        }
    }

    private static void ValidarIntegridadBilateralRendicionExistente(
        SQLiteConnection tran,
        string rendicionId,
        string uid,
        out List<Gasto> gastosPorCampo,
        out List<RendicionGasto> relacionesEnTabla)
    {
        gastosPorCampo = tran.Table<Gasto>()
            .Where(g => g.RendicionId == rendicionId)
            .ToList();

        relacionesEnTabla = tran.Table<RendicionGasto>()
            .Where(rg => rg.RendicionId == rendicionId)
            .ToList();

        if (gastosPorCampo.Any(g => !string.Equals(g.UsuarioId, uid, StringComparison.Ordinal)))
        {
            throw new ReglaNegocioRendicionException(
                "Inconsistencia detectada: existen gastos vinculados a la rendición que pertenecen a otro usuario.");
        }

        var idsEnTablaSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rel in relacionesEnTabla)
        {
            if (string.IsNullOrWhiteSpace(rel.GastoId) || !idsEnTablaSet.Add(rel.GastoId))
            {
                throw new ReglaNegocioRendicionException(
                    "Inconsistencia detectada: existen relaciones duplicadas o vacías en rendiciones_gastos.");
            }

            var gastoRelacionado = tran.Find<Gasto>(rel.GastoId);
            if (gastoRelacionado is null)
            {
                throw new ReglaNegocioRendicionException(
                    $"Inconsistencia detectada: existe una relación huérfana en rendiciones_gastos hacia el gasto inexistente '{rel.GastoId}'.");
            }

            if (!string.Equals(gastoRelacionado.UsuarioId, uid, StringComparison.Ordinal))
            {
                throw new ReglaNegocioRendicionException(
                    "Inconsistencia detectada: rendiciones_gastos vincula un gasto perteneciente a otro usuario.");
            }

            if (!string.Equals(gastoRelacionado.RendicionId, rendicionId, StringComparison.Ordinal))
            {
                throw new ReglaNegocioRendicionException(
                    $"Inconsistencia bilateral detectada: el gasto '{gastoRelacionado.Id}' figura en rendiciones_gastos pero su RendicionId es '{gastoRelacionado.RendicionId}'.");
            }
        }

        var idsPorCampoSet = gastosPorCampo.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
        if (gastosPorCampo.Count != relacionesEnTabla.Count || !idsPorCampoSet.SetEquals(idsEnTablaSet))
        {
            throw new ReglaNegocioRendicionException(
                "Inconsistencia bilateral detectada: los gastos con Gasto.RendicionId no coinciden con las relaciones de rendiciones_gastos.");
        }

        foreach (var gasto in gastosPorCampo)
        {
            int totalRelsDelGasto = tran.Table<RendicionGasto>()
                .Count(rg => rg.GastoId == gasto.Id);

            if (totalRelsDelGasto != 1)
            {
                throw new ReglaNegocioRendicionException(
                    $"Inconsistencia detectada: el gasto '{gasto.Id}' tiene {totalRelsDelGasto} relaciones en rendiciones_gastos.");
            }
        }
    }
}
