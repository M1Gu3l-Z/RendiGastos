using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Maui.ApplicationModel;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Modelos.Rendiciones;
using RendiGastos.Navegacion;
using RendiGastos.Scanit.Modelos;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;
using RendiGastos.Servicios.Rendiciones;

namespace RendiGastos.Vistas.Gastos;

public partial class CrearGasto : ContentPage, IQueryAttributable
{
    private readonly IGastoServicio _gastoServicio;
    private readonly IAutenticacionServicio _autenticacion;
    private AutenticacionServicio? _authSuscrito;
    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private long _borradorGeneracionSesion;
    private string? _borradorUidSesion;
    private long _solicitudCargaId;
    private long _operacionNavegacionId;
    private bool _navegando;
    private bool _actualizandoPickerMoneda;
    private List<CategoriaGasto> _categorias = new();
    private Gasto? _borradorCargado;
    private ContextoRevisionOcrScanit? _contextoRevisionPendiente;
    private ContextoRevisionOcrScanit? _contextoRevisionOcr;
    private EstadoContextoRevisionOcr _estadoContextoRevisionOcr = EstadoContextoRevisionOcr.RegistroManual;
    private bool _contextoRecibidoInvalido;
    private bool _contextoRecibidoOtraSesion;
    private readonly HashSet<string> _clavesContextoConsumidas = new(StringComparer.Ordinal);
    private decimal? _montoOriginalOcr;
    private string? _monedaOriginalOcr;
    private decimal _subtotalOriginalOcr;
    private decimal _igvOriginalOcr;
    private bool _tieneDesgloseTributarioOcr;
    private bool _igvExplicitoCeroOcr;
    private bool _subtotalExplicitoCeroOcr;

    // Estado de modo edición (GASTOS-B)
    private string? _editGastoIdPendiente;
    private bool _esModoEdicion;
    private Gasto? _gastoEnEdicion;
    private Rendicion? _rendicionEnEdicion;
    private long _edicionGeneracionSesion;
    private string? _edicionUidSesion;
    private bool _monedaBloqueadaPorRendicion;
    private string? _tipoComprobanteOriginalSinLista;
    private InstantaneaFormularioCrearGasto? _instantaneaInicialEdicion;
    private InstantaneaConcurrenciaGasto? _instantaneaConcurrenciaEdicion;
    private bool _permitirSalidaDirectaEdicion;

    private static readonly List<string> OpcionesMoneda = new()
    {
        "PEN — Soles (S/)",
        "USD — Dólares ($)"
    };

    private static readonly List<string> TiposComprobante = new()
    {
        "Factura Electrónica",
        "Boleta de Venta",
        "Recibo por Honorarios",
        "Nota de Crédito",
        "Ticket / Recibo"
    };

    private static string SimboloDeMoneda(string moneda) =>
        string.Equals(moneda, "USD", StringComparison.OrdinalIgnoreCase) ? "$" : "S/";

    public CrearGasto(IGastoServicio gastoServicio, IAutenticacionServicio autenticacion)
    {
        InitializeComponent();
        _gastoServicio = gastoServicio ?? throw new ArgumentNullException(nameof(gastoServicio));
        _autenticacion = autenticacion ?? throw new ArgumentNullException(nameof(autenticacion));

        PkMoneda.ItemsSource = OpcionesMoneda;
        PkMoneda.SelectedIndexChanged += OnMonedaSelectedIndexChanged;

        Loaded += OnCrearGastoLoaded;
        Unloaded += OnCrearGastoUnloaded;
    }

    public void ApplyQueryAttributes(IDictionary<string, object> query)
    {
        if (query is null)
            return;

        if (query.TryGetValue("editId", out var rawEditId))
        {
            query.Remove("editId");
            string? idCrudo = rawEditId?.ToString()?.Trim();
            if (!string.IsNullOrWhiteSpace(idCrudo))
            {
                _editGastoIdPendiente = Uri.UnescapeDataString(idCrudo);
                // Nunca mezclar contexto de revisión Scanit con una solicitud de edición.
                _contextoRevisionPendiente = null;
                _contextoRecibidoInvalido = false;
                _contextoRecibidoOtraSesion = false;
            }
            return;
        }

        if (!query.TryGetValue(ContextoRevisionOcrScanit.ClaveNavegacion, out var rawObj))
        {
            return;
        }

        query.Remove(ContextoRevisionOcrScanit.ClaveNavegacion);

        if (rawObj is not ContextoRevisionOcrScanit contexto)
        {
            _contextoRevisionPendiente = null;
            _contextoRecibidoInvalido = true;
            _contextoRecibidoOtraSesion = false;
            return;
        }

        if (!PoliticaFinancieraGastos.EsContextoEstructuralmenteValido(contexto))
        {
            _contextoRevisionPendiente = null;
            _contextoRecibidoInvalido = true;
            _contextoRecibidoOtraSesion = false;
            return;
        }

        // H-008: descartar inmediatamente cualquier contexto de revisión cuya sesión ya cambió o expiró.
        if (!EsSesionVigente(contexto.GeneracionSesion, contexto.Uid))
        {
            _contextoRevisionPendiente = null;
            _contextoRecibidoInvalido = false;
            _contextoRecibidoOtraSesion = true;
            return;
        }

        string claveContexto = PoliticaFinancieraGastos.ConstruirClaveConsumoContexto(contexto);
        if (_clavesContextoConsumidas.Contains(claveContexto))
        {
            // PRE-B08: rechazar reactivación de un contexto ya consumido previamente por Shell.
            _contextoRevisionPendiente = null;
            _contextoRecibidoInvalido = true;
            _contextoRecibidoOtraSesion = false;
            return;
        }

        _contextoRecibidoInvalido = false;
        _contextoRecibidoOtraSesion = false;
        _contextoRevisionPendiente = contexto;
    }

    private void OnCrearGastoLoaded(object? sender, EventArgs e)
    {
        SuscribirCambiosSesion();
    }

    private void OnCrearGastoUnloaded(object? sender, EventArgs e)
    {
        DesuscribirCambiosSesion();
    }

    private void SuscribirCambiosSesion()
    {
        var authConcreto = _autenticacion as AutenticacionServicio ?? AutenticacionServicio.InstanciaActiva;
        if (authConcreto is null || ReferenceEquals(_authSuscrito, authConcreto))
            return;

        DesuscribirCambiosSesion();
        _authSuscrito = authConcreto;
        _authSuscrito.SesionCambiada += OnSesionCambiada;
    }

    private void DesuscribirCambiosSesion()
    {
        if (_authSuscrito is not null)
        {
            _authSuscrito.SesionCambiada -= OnSesionCambiada;
            _authSuscrito = null;
        }
    }

    private static bool EsUidAutenticadoValido(string? uid)
    {
        return !string.IsNullOrWhiteSpace(uid) &&
               !string.Equals(uid, "usuario_local", StringComparison.OrdinalIgnoreCase);
    }

    private (long Generacion, string? Uid) ObtenerInstantaneaSesion()
    {
        if (_autenticacion is AutenticacionServicio authConcreto)
        {
            var (generacion, uid) = authConcreto.ObtenerInstantaneaSesion();
            return (generacion, EsUidAutenticadoValido(uid) ? uid : null);
        }

        var uidActual = _autenticacion.ObtenerUidActual();
        return (0, EsUidAutenticadoValido(uidActual) ? uidActual : null);
    }

    private bool EsSesionVigente(long generacionEsperada, string? uidEsperado)
    {
        if (!EsUidAutenticadoValido(uidEsperado))
            return false;

        if (_autenticacion is AutenticacionServicio authConcreto)
            return authConcreto.EsSesionVigente(generacionEsperada, uidEsperado);

        return string.Equals(_autenticacion.ObtenerUidActual(), uidEsperado, StringComparison.Ordinal);
    }

    private bool EsCargaVigente(long generacionEsperada, string uidEsperado, long cargaId)
    {
        return cargaId == Volatile.Read(ref _solicitudCargaId) &&
               EsSesionVigente(generacionEsperada, uidEsperado);
    }

    private void OnSesionCambiada()
    {
        Interlocked.Increment(ref _solicitudCargaId);
        Interlocked.Increment(ref _operacionNavegacionId);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            var (generacion, uid) = ObtenerInstantaneaSesion();
            if (generacion != _generacionSesionActual ||
                !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal) ||
                !EsUidAutenticadoValido(uid))
            {
                _generacionSesionActual = generacion;
                _uidSesionActual = EsUidAutenticadoValido(uid) ? uid : null;
                LimpiarFormularioYBorrador();
            }
        });
    }

    private string? ObtenerMonedaSeleccionada()
    {
        return PkMoneda.SelectedIndex switch
        {
            0 => "PEN",
            1 => "USD",
            _ => null
        };
    }

    private void EstablecerSeleccionMoneda(string? codigoMoneda)
    {
        _actualizandoPickerMoneda = true;
        try
        {
            if (string.Equals(codigoMoneda, "PEN", StringComparison.OrdinalIgnoreCase))
            {
                PkMoneda.SelectedIndex = 0;
            }
            else if (string.Equals(codigoMoneda, "USD", StringComparison.OrdinalIgnoreCase))
            {
                PkMoneda.SelectedIndex = 1;
            }
            else
            {
                PkMoneda.SelectedIndex = -1;
            }
        }
        finally
        {
            _actualizandoPickerMoneda = false;
        }

        ActualizarPresentacionMoneda();
    }

    private void OnMonedaSelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_actualizandoPickerMoneda)
            return;

        ActualizarPresentacionMoneda();
    }

    private void ActualizarPresentacionMoneda()
    {
        var moneda = ObtenerMonedaSeleccionada();
        if (moneda is null)
        {
            LblMontoMoneda.Text = "Importe Total *";
        }
        else
        {
            LblMontoMoneda.Text = $"Importe Total ({SimboloDeMoneda(moneda)}) *";
        }

        var tieneAdvertenciasOcr = _contextoRevisionOcr is not null && _contextoRevisionOcr.Advertencias.Count > 0;
        var contextoRevisionFaltanteOInvalido = _borradorCargado is not null &&
                                                _borradorCargado.OrigenScanit &&
                                                _estadoContextoRevisionOcr != EstadoContextoRevisionOcr.ContextoValido;
        var mostrarDesglose = !contextoRevisionFaltanteOInvalido &&
                              (_tieneDesgloseTributarioOcr || _igvExplicitoCeroOcr || _subtotalExplicitoCeroOcr);

        if (mostrarDesglose || tieneAdvertenciasOcr || contextoRevisionFaltanteOInvalido)
        {
            var partesResumen = new List<string>();
            if (contextoRevisionFaltanteOInvalido)
            {
                partesResumen.Add($"⚠ {PoliticaFinancieraGastos.MensajeContextoRevisionNoDisponible}");
                partesResumen.Add("Por seguridad, al guardar solo se registrará el importe total confirmado (Subtotal e IGV quedarán sin registrar).");
            }
            else if (mostrarDesglose)
            {
                string monedaReferencia = _monedaOriginalOcr ?? moneda ?? string.Empty;
                string simbolo = !string.IsNullOrEmpty(monedaReferencia) ? SimboloDeMoneda(monedaReferencia) : string.Empty;
                string prefijo = string.IsNullOrEmpty(simbolo) ? string.Empty : $"{simbolo} ";

                string textoSubtotal = _subtotalOriginalOcr > 0m
                    ? $"{prefijo}{_subtotalOriginalOcr:N2}"
                    : (_subtotalOriginalOcr < 0m
                        ? "Dato inválido (revisar)"
                        : (_subtotalExplicitoCeroOcr ? $"{prefijo}0.00" : "No registrado"));

                string textoIgv = _igvOriginalOcr > 0m
                    ? $"{prefijo}{_igvOriginalOcr:N2}"
                    : (_igvOriginalOcr < 0m
                        ? "Dato inválido (revisar)"
                        : (_igvExplicitoCeroOcr ? $"{prefijo}0.00" : "No registrado"));

                bool monedaDiferenteOcr = _monedaOriginalOcr is not null &&
                                          moneda is not null &&
                                          !string.Equals(_monedaOriginalOcr, moneda, StringComparison.OrdinalIgnoreCase);

                partesResumen.Add(monedaDiferenteOcr
                    ? $"Subtotal OCR ({_monedaOriginalOcr}): {textoSubtotal} · IGV OCR ({_monedaOriginalOcr}): {textoIgv} · Moneda modificada (requiere revisión)"
                    : $"Subtotal: {textoSubtotal} · IGV: {textoIgv}");
            }

            if (tieneAdvertenciasOcr)
            {
                foreach (var adv in _contextoRevisionOcr!.Advertencias)
                {
                    partesResumen.Add($"⚠ {adv}");
                }
            }

            LblResumenDesgloseOcr.Text = string.Join("\n", partesResumen);
            PanelDesgloseOcr.IsVisible = true;
        }
        else
        {
            PanelDesgloseOcr.IsVisible = false;
            LblResumenDesgloseOcr.Text = string.Empty;
        }
    }

    private static bool TryNormalizarMonedaSoportada(string? monedaCruda, out string codigoNormalizado)
    {
        return PoliticaFinancieraGastos.TryNormalizarMonedaSoportada(monedaCruda, out codigoNormalizado, out _);
    }

    private void LimpiarEstadoRevisionBorrador()
    {
        _borradorCargado = null;
        _contextoRevisionPendiente = null;
        _contextoRevisionOcr = null;
        _estadoContextoRevisionOcr = EstadoContextoRevisionOcr.RegistroManual;
        _contextoRecibidoInvalido = false;
        _contextoRecibidoOtraSesion = false;
        _borradorGeneracionSesion = 0;
        _borradorUidSesion = null;
        _montoOriginalOcr = null;
        _monedaOriginalOcr = null;
        _subtotalOriginalOcr = 0m;
        _igvOriginalOcr = 0m;
        _tieneDesgloseTributarioOcr = false;
        _igvExplicitoCeroOcr = false;
        _subtotalExplicitoCeroOcr = false;
    }

    private void LimpiarEstadoEdicion()
    {
        _editGastoIdPendiente = null;
        _esModoEdicion = false;
        _gastoEnEdicion = null;
        _rendicionEnEdicion = null;
        _edicionGeneracionSesion = 0;
        _edicionUidSesion = null;
        _monedaBloqueadaPorRendicion = false;
        _tipoComprobanteOriginalSinLista = null;
        _instantaneaInicialEdicion = null;
        _instantaneaConcurrenciaEdicion = null;
        _permitirSalidaDirectaEdicion = false;
    }

    private void RestaurarModoCreacionVisual()
    {
        Title = "Nuevo Gasto";
        LblTituloCabecera.Text = "NUEVO GASTO";
        LblTituloFormulario.Text = "Registrar Gasto";
        LblSubtituloFormulario.Text = "Ingresa o verifica los datos del comprobante";
        BtnScanit.IsVisible = true;
        BtnGuardar.Text = "Guardar Gasto";
        BtnGuardar.IsEnabled = true;
        BtnCancelarEdicion.IsVisible = false;
        BannerEdicion.IsVisible = false;
        LblAvisoMonedaBloqueada.IsVisible = false;
        PkMoneda.IsEnabled = true;
        LblTituloDesgloseOcr.Text = "Desglose tributario detectado por OCR";
    }

    private void LimpiarFormularioYBorrador()
    {
        LimpiarEstadoEdicion();
        LimpiarEstadoRevisionBorrador();
        _clavesContextoConsumidas.Clear();
        _navegando = false;
        RestaurarModoCreacionVisual();
        BannerScanit.IsVisible = false;
        PanelDesgloseOcr.IsVisible = false;
        LblResumenDesgloseOcr.Text = string.Empty;
        ErrorBorder.IsVisible = false;
        LblError.Text = string.Empty;
        TxtDescripcion.Text = string.Empty;
        TxtMonto.Text = string.Empty;
        TxtRuc.Text = string.Empty;
        TxtSerieNumero.Text = string.Empty;
        DpFecha.Date = DateTime.Today;
        EstablecerSeleccionMoneda("PEN");
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        Interlocked.Increment(ref _operacionNavegacionId);
        SuscribirCambiosSesion();
        _navegando = false;
        ErrorBorder.IsVisible = false;

        var cargaId = Interlocked.Increment(ref _solicitudCargaId);
        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            _generacionSesionActual = generacion;
            _uidSesionActual = null;
            LimpiarFormularioYBorrador();
            return;
        }

        _generacionSesionActual = generacion;
        _uidSesionActual = uid;

        if (PkTipoComprobante.ItemsSource is null)
        {
            PkTipoComprobante.ItemsSource = TiposComprobante;
        }

        await CargarCategoriasAsync(generacion, uid!, cargaId);
        if (!EsCargaVigente(generacion, uid!, cargaId))
        {
            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarFormularioYBorrador();
            }
            return;
        }

        // GASTOS-B: Modo edición explícito vía ?editId=... (JAMÁS consumir BorradorScanit).
        if (!string.IsNullOrWhiteSpace(_editGastoIdPendiente))
        {
            var editId = _editGastoIdPendiente;
            _editGastoIdPendiente = null;
            await CargarGastoParaEdicionAsync(editId, generacion, uid!, cargaId);
            return;
        }

        if (_esModoEdicion &&
            _gastoEnEdicion is not null &&
            _edicionGeneracionSesion == generacion &&
            string.Equals(_edicionUidSesion, uid, StringComparison.Ordinal))
        {
            return;
        }

        LimpiarEstadoEdicion();
        RestaurarModoCreacionVisual();
        PkTipoComprobante.SelectedIndex = 0;

        // Consumir borrador Scanit de forma atómica y vinculada a la sesión vigente.
        Gasto? borrador = null;
        if (_gastoServicio is GastoServicio gastoServicioConcreto)
        {
            gastoServicioConcreto.TryConsumirBorradorScanit(generacion, uid, out borrador);
        }
        else
        {
            borrador = _gastoServicio.BorradorScanit;
            if (borrador is not null)
            {
                _gastoServicio.BorradorScanit = null;
            }
        }

        if (borrador is not null)
        {
            _borradorCargado = borrador;
            _borradorGeneracionSesion = generacion;
            _borradorUidSesion = uid;

            // D1 / DEF-PREVAL-01: evaluar estrictamente el estado del contexto de revisión (A-F)
            // aplicando política fail-closed si falta contexto o pertenece a otro comprobante/sesión.
            var ctxPendiente = _contextoRevisionPendiente;
            bool ctxInvalido = _contextoRecibidoInvalido;
            bool ctxOtraSesion = _contextoRecibidoOtraSesion;
            _contextoRevisionPendiente = null;
            _contextoRecibidoInvalido = false;
            _contextoRecibidoOtraSesion = false;

            _estadoContextoRevisionOcr = PoliticaFinancieraGastos.EvaluarEstadoContextoRevision(
                borrador,
                ctxPendiente,
                generacion,
                uid,
                ctxInvalido,
                ctxOtraSesion);

            if (_estadoContextoRevisionOcr == EstadoContextoRevisionOcr.ContextoValido && ctxPendiente is not null)
            {
                _contextoRevisionOcr = ctxPendiente;
                _clavesContextoConsumidas.Add(PoliticaFinancieraGastos.ConstruirClaveConsumoContexto(ctxPendiente));
            }
            else
            {
                // Nunca aplicar advertencias ni metadatos de un contexto inválido o ajeno.
                _contextoRevisionOcr = null;
            }

            bool contextoFailClosed = borrador.OrigenScanit &&
                                      _estadoContextoRevisionOcr != EstadoContextoRevisionOcr.ContextoValido;

            if (contextoFailClosed)
            {
                // Conservar datos legítimos disponibles (imagen, descripción, total, RUC, serie, fecha, tipo),
                // pero no confiar en moneda ni desglose OCR sin contexto de revisión verificado.
                _monedaOriginalOcr = null;
                _montoOriginalOcr = _borradorCargado.Monto > 0m &&
                                    PoliticaFinancieraGastos.TryValidarImporteTotalDecimal(_borradorCargado.Monto, out _)
                    ? _borradorCargado.Monto
                    : null;
                _subtotalOriginalOcr = 0m;
                _igvOriginalOcr = 0m;
                _tieneDesgloseTributarioOcr = false;
                _igvExplicitoCeroOcr = false;
                _subtotalExplicitoCeroOcr = false;

                // Exigir selección explícita de moneda PEN o USD en el formulario (PRE-B20).
                EstablecerSeleccionMoneda(null);
                MostrarError(PoliticaFinancieraGastos.MensajeContextoRevisionNoDisponible);
            }
            else
            {
                // Distinguir estrictamente moneda reconocida por OCR vs moneda seleccionada manualmente vs desconocida (D2 / REG-OCR-05).
                string? monedaOcrReconocida = _contextoRevisionOcr is not null
                    ? _contextoRevisionOcr.MonedaReconocidaPorOcr
                    : (!string.IsNullOrWhiteSpace(_borradorCargado.Moneda)
                        ? _borradorCargado.Moneda
                        : _borradorCargado.Comprobante?.Moneda);

                bool monedaOcrValida = TryNormalizarMonedaSoportada(monedaOcrReconocida, out var codigoMonedaOcr);
                if (!monedaOcrValida && _contextoRevisionOcr is null)
                {
                    monedaOcrValida = TryNormalizarMonedaSoportada(_borradorCargado.SimboloMoneda, out codigoMonedaOcr);
                }

                string codigoMonedaManual = string.Empty;
                bool monedaManualValida = _contextoRevisionOcr is not null &&
                                          TryNormalizarMonedaSoportada(_contextoRevisionOcr.MonedaSeleccionadaManualmente, out codigoMonedaManual);

                _monedaOriginalOcr = monedaOcrValida ? codigoMonedaOcr : null;

                decimal? montoRefOcr = _contextoRevisionOcr is not null
                    ? _contextoRevisionOcr.MontoOriginalOcr
                    : (_borradorCargado.Monto > 0m ? _borradorCargado.Monto : null);

                _montoOriginalOcr = montoRefOcr.HasValue &&
                                    PoliticaFinancieraGastos.TryValidarImporteTotalDecimal(montoRefOcr.Value, out _)
                    ? montoRefOcr.Value
                    : null;
                _subtotalOriginalOcr = _borradorCargado.Comprobante?.Subtotal ?? 0m;
                _igvOriginalOcr = _borradorCargado.Comprobante?.Igv ?? 0m;
                _tieneDesgloseTributarioOcr = _subtotalOriginalOcr != 0m || _igvOriginalOcr != 0m;
                _igvExplicitoCeroOcr = _contextoRevisionOcr?.IgvExplicitoCero ?? false;
                _subtotalExplicitoCeroOcr = _contextoRevisionOcr?.SubtotalExplicitoCero ?? false;

                string? monedaInicialPicker = monedaManualValida
                    ? codigoMonedaManual
                    : (monedaOcrValida ? codigoMonedaOcr : null);

                EstablecerSeleccionMoneda(monedaInicialPicker);
                if (monedaInicialPicker is null)
                {
                    MostrarError("La moneda no fue reconocida por OCR. Selecciona PEN o USD antes de guardar.");
                }

                var conflictosOcr = PoliticaFinancieraGastos.EvaluarConflictosOcrQr(
                    _contextoRevisionOcr?.Advertencias,
                    _contextoRevisionOcr?.CamposDudosos);
                if (conflictosOcr.TieneConflictosCriticos)
                {
                    MostrarError("Existen advertencias o contradicciones OCR/QR pendientes de revisión antes de guardar.");
                }
            }

            BannerScanit.IsVisible = true;
            TxtDescripcion.Text = _borradorCargado.Descripcion;
            TxtMonto.Text = _borradorCargado.Monto > 0m
                ? (PoliticaFinancieraGastos.TryValidarImporteTotalDecimal(_borradorCargado.Monto, out _)
                    ? _borradorCargado.Monto.ToString("0.00", CultureInfo.InvariantCulture)
                    : _borradorCargado.Monto.ToString(CultureInfo.InvariantCulture))
                : string.Empty;
            DpFecha.Date = _borradorCargado.Fecha;
            TxtRuc.Text = _borradorCargado.Comprobante?.RucEmisor ?? string.Empty;
            TxtSerieNumero.Text = _borradorCargado.Comprobante?.SerieNumero ?? string.Empty;

            // REG-OCR-06: conservar "Recibo por Honorarios" y NO reclasificar silenciosamente "Comprobante de Pago" (Unknown) a "Factura Electrónica".
            string? tipoBorrador = _borradorCargado.Comprobante?.TipoComprobante;
            if (!string.IsNullOrWhiteSpace(tipoBorrador))
            {
                int idxTipo = TiposComprobante.FindIndex(t =>
                    string.Equals(t, tipoBorrador, StringComparison.OrdinalIgnoreCase));
                PkTipoComprobante.SelectedIndex = idxTipo >= 0 ? idxTipo : -1;
            }
            else
            {
                PkTipoComprobante.SelectedIndex = -1;
            }

            if (!string.IsNullOrWhiteSpace(_borradorCargado.CategoriaGastoId) && _categorias.Count > 0)
            {
                int idxCat = _categorias.FindIndex(c =>
                    string.Equals(c.Id, _borradorCargado.CategoriaGastoId, StringComparison.OrdinalIgnoreCase));
                if (idxCat >= 0)
                {
                    PkCategoria.SelectedIndex = idxCat;
                }
            }
        }
        else
        {
            LimpiarFormularioYBorrador();
            AplicarCategoriaPreferidaUsuario(uid!);
        }
    }

    private async Task CargarGastoParaEdicionAsync(string editId, long generacion, string uid, long cargaId)
    {
        LimpiarEstadoEdicion();
        LimpiarEstadoRevisionBorrador();
        BannerScanit.IsVisible = false;
        ErrorBorder.IsVisible = false;
        LblError.Text = string.Empty;

        try
        {
            var gasto = await _gastoServicio.ObtenerGastoPorIdAsync(editId);
            if (!EsCargaVigente(generacion, uid, cargaId))
                return;

            if (gasto is null || !string.Equals(gasto.UsuarioId, uid, StringComparison.Ordinal))
            {
                await DisplayAlertAsync("Edición", "El gasto solicitado no está disponible para tu sesión actual.", "Aceptar");
                if (EsCargaVigente(generacion, uid, cargaId) && Shell.Current is not null)
                {
                    await Shell.Current.GoToAsync("..", animate: false);
                }
                return;
            }

            if (string.Equals(gasto.Estado, "Aprobado", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(gasto.Estado, "Rechazado", StringComparison.OrdinalIgnoreCase))
            {
                await DisplayAlertAsync("Edición no permitida", $"No se puede editar un gasto en estado '{gasto.Estado}'.", "Aceptar");
                if (EsCargaVigente(generacion, uid, cargaId) && Shell.Current is not null)
                {
                    await Shell.Current.GoToAsync("..", animate: false);
                }
                return;
            }

            Rendicion? rendicionAsociada = null;
            if (!string.IsNullOrWhiteSpace(gasto.RendicionId))
            {
                var rendicionServicio = Handler?.MauiContext?.Services.GetService<IRendicionServicio>()
                                        ?? IPlatformApplication.Current?.Services?.GetService<IRendicionServicio>();
                if (rendicionServicio is not null)
                {
                    var rendicionCandidata = await rendicionServicio.ObtenerRendicionPorIdAsync(gasto.RendicionId);
                    if (!EsCargaVigente(generacion, uid, cargaId))
                        return;

                    if (rendicionCandidata is not null &&
                        string.Equals(rendicionCandidata.UsuarioId, uid, StringComparison.Ordinal))
                    {
                        rendicionAsociada = rendicionCandidata;
                    }
                }

                if (rendicionAsociada is null ||
                    !string.Equals(rendicionAsociada.Estado, "Borrador", StringComparison.OrdinalIgnoreCase))
                {
                    string estadoTexto = rendicionAsociada is null
                        ? "no editable"
                        : (string.Equals(rendicionAsociada.Estado, "Enviada", StringComparison.OrdinalIgnoreCase)
                            ? "Pendiente de envío"
                            : rendicionAsociada.Estado);

                    await DisplayAlertAsync(
                        "Edición no permitida",
                        $"No se puede editar un gasto asociado a una rendición en estado '{estadoTexto}'.",
                        "Aceptar");
                    if (EsCargaVigente(generacion, uid, cargaId) && Shell.Current is not null)
                    {
                        await Shell.Current.GoToAsync("..", animate: false);
                    }
                    return;
                }
            }

            _esModoEdicion = true;
            _gastoEnEdicion = gasto;
            _rendicionEnEdicion = rendicionAsociada;
            _edicionGeneracionSesion = generacion;
            _edicionUidSesion = uid;
            _permitirSalidaDirectaEdicion = false;

            Title = "Editar Gasto";
            LblTituloCabecera.Text = "EDITAR GASTO";
            LblTituloFormulario.Text = "Editar Gasto";
            LblSubtituloFormulario.Text = "Modifica los datos autorizados del gasto registrado";
            BtnScanit.IsVisible = false;
            BtnGuardar.Text = "Guardar Cambios";
            BtnGuardar.IsEnabled = true;
            BtnCancelarEdicion.IsVisible = true;
            LblTituloDesgloseOcr.Text = "Desglose tributario registrado";

            bool tieneMonedaNorm = TryNormalizarMonedaSoportada(gasto.Moneda, out string monedaNorm);
            if (!tieneMonedaNorm)
            {
                tieneMonedaNorm = TryNormalizarMonedaSoportada(gasto.SimboloMoneda, out monedaNorm);
            }

            _monedaOriginalOcr = tieneMonedaNorm ? monedaNorm : null;
            _montoOriginalOcr = gasto.Monto > 0m && PoliticaFinancieraGastos.TryValidarImporteTotalDecimal(gasto.Monto, out _)
                ? gasto.Monto
                : null;
            _subtotalOriginalOcr = gasto.Comprobante?.Subtotal ?? 0m;
            _igvOriginalOcr = gasto.Comprobante?.Igv ?? 0m;
            _tieneDesgloseTributarioOcr = _subtotalOriginalOcr != 0m || _igvOriginalOcr != 0m;
            _igvExplicitoCeroOcr = false;
            _subtotalExplicitoCeroOcr = false;

            EstablecerSeleccionMoneda(tieneMonedaNorm ? monedaNorm : null);

            _monedaBloqueadaPorRendicion = !string.IsNullOrWhiteSpace(gasto.RendicionId);
            PkMoneda.IsEnabled = !_monedaBloqueadaPorRendicion;
            LblAvisoMonedaBloqueada.IsVisible = _monedaBloqueadaPorRendicion;

            TxtDescripcion.Text = gasto.Descripcion ?? string.Empty;
            TxtMonto.Text = gasto.Monto > 0m
                ? (PoliticaFinancieraGastos.TryValidarImporteTotalDecimal(gasto.Monto, out _)
                    ? gasto.Monto.ToString("0.00", CultureInfo.InvariantCulture)
                    : gasto.Monto.ToString(CultureInfo.InvariantCulture))
                : string.Empty;
            DpFecha.Date = gasto.Fecha;
            TxtRuc.Text = gasto.Comprobante?.RucEmisor ?? string.Empty;
            TxtSerieNumero.Text = gasto.Comprobante?.SerieNumero ?? string.Empty;

            string? tipoActual = gasto.Comprobante?.TipoComprobante?.Trim();
            _tipoComprobanteOriginalSinLista = null;
            if (!string.IsNullOrWhiteSpace(tipoActual))
            {
                int idxTipo = TiposComprobante.FindIndex(t =>
                    string.Equals(t, tipoActual, StringComparison.OrdinalIgnoreCase));
                if (idxTipo >= 0)
                {
                    PkTipoComprobante.SelectedIndex = idxTipo;
                }
                else
                {
                    PkTipoComprobante.SelectedIndex = -1;
                    _tipoComprobanteOriginalSinLista = tipoActual;
                }
            }
            else
            {
                PkTipoComprobante.SelectedIndex = -1;
            }

            if (!string.IsNullOrWhiteSpace(gasto.CategoriaGastoId) && _categorias.Count > 0)
            {
                int idxCat = _categorias.FindIndex(c =>
                    string.Equals(c.Id, gasto.CategoriaGastoId, StringComparison.OrdinalIgnoreCase));
                if (idxCat >= 0)
                {
                    PkCategoria.SelectedIndex = idxCat;
                }
            }

            bool conservaComprobanteOcr = gasto.OrigenScanit || !string.IsNullOrWhiteSpace(gasto.Comprobante?.ImagenRuta);
            if (_monedaBloqueadaPorRendicion)
            {
                LblBannerEdicion.Text = conservaComprobanteOcr
                    ? "Gasto en rendición borrador · Se recalculará el total y se conserva el comprobante original."
                    : "Gasto en rendición borrador · Al guardar se recalculará el total automáticamente.";
            }
            else
            {
                LblBannerEdicion.Text = conservaComprobanteOcr
                    ? "Editando gasto registrado · Se conserva el comprobante original y sus datos OCR."
                    : "Editando gasto registrado · Los cambios se guardarán sobre este mismo registro.";
            }
            BannerEdicion.IsVisible = true;

            _instantaneaConcurrenciaEdicion = InstantaneaConcurrenciaGasto.DesdeGasto(gasto, rendicionAsociada?.Estado);
            _instantaneaInicialEdicion = CapturarInstantaneaActual(gasto.CategoriaGastoId ?? string.Empty);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CREARGASTO] Error cargando gasto para edición: {ex.Message}");
            if (EsCargaVigente(generacion, uid, cargaId))
            {
                await DisplayAlertAsync("Edición", "No se pudo cargar el gasto para edición. Intenta nuevamente.", "Aceptar");
                if (Shell.Current is not null)
                {
                    await Shell.Current.GoToAsync("..", animate: false);
                }
            }
        }
    }

    private void AplicarCategoriaPreferidaUsuario(string uid)
    {
        if (!EsUidAutenticadoValido(uid))
            return;

        // Para gastos manuales nuevos, PEN es siempre la selección inicial propuesta y modificable en PkMoneda.
        var categoriaGuardada = Preferences.Get($"pref_categoria_{uid}", string.Empty);
        if (!string.IsNullOrWhiteSpace(categoriaGuardada) && _categorias.Count > 0)
        {
            int idxCat = _categorias.FindIndex(c =>
                string.Equals(c.Id, categoriaGuardada, StringComparison.OrdinalIgnoreCase));
            if (idxCat >= 0)
            {
                PkCategoria.SelectedIndex = idxCat;
            }
        }
    }

    private async Task CargarCategoriasAsync(long generacion, string uid, long cargaId)
    {
        try
        {
            var categorias = (await _gastoServicio.ObtenerCategoriasAsync()).ToList();
            if (!EsCargaVigente(generacion, uid, cargaId))
                return;

            _categorias = categorias;

            if (_categorias.Count > 0)
            {
                PkCategoria.ItemsSource = _categorias.Select(c => c.Nombre).ToList();
                if (PkCategoria.SelectedIndex < 0)
                {
                    PkCategoria.SelectedIndex = 0;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al cargar categorías: {ex.Message}");
        }
    }

    private static bool TryParsearImporteMonetario(string? entrada, out decimal monto, out string mensajeError)
    {
        return PoliticaFinancieraGastos.TryParsearImporteMonetario(entrada, out monto, out mensajeError);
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

    private async void OnGuardarClicked(object? sender, EventArgs e)
    {
        if (_navegando)
            return;

        ErrorBorder.IsVisible = false;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            LimpiarFormularioYBorrador();
            MostrarError("Tu sesión expiró, inicia sesión de nuevo.");
            return;
        }

        if (_esModoEdicion)
        {
            await GuardarEdicionAsync(generacion, uid!);
            return;
        }

        if (_borradorCargado is not null &&
            (_borradorGeneracionSesion != generacion ||
             !string.Equals(_borradorUidSesion, uid, StringComparison.Ordinal)))
        {
            LimpiarFormularioYBorrador();
            MostrarError("Tu sesión cambió; vuelve a ingresar los datos del gasto.");
            return;
        }

        string descripcion = TxtDescripcion.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(descripcion))
        {
            MostrarError("Por favor ingresa una descripción o proveedor para el gasto.");
            return;
        }

        string? monedaSeleccionada = ObtenerMonedaSeleccionada();
        if (string.IsNullOrWhiteSpace(monedaSeleccionada))
        {
            MostrarError("Por favor selecciona la moneda del gasto (PEN o USD).");
            return;
        }

        if (!TryParsearImporteMonetario(TxtMonto.Text, out decimal monto, out string errorMonto))
        {
            MostrarError(errorMonto);
            return;
        }

        string ruc = TxtRuc.Text?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(ruc) && !EsRucEstructuralmenteValido(ruc))
        {
            MostrarError("El RUC emisor debe contener exactamente 11 dígitos numéricos.");
            return;
        }

        var categoriaSeleccionada = (_categorias.Count > 0 && PkCategoria.SelectedIndex >= 0 && PkCategoria.SelectedIndex < _categorias.Count)
            ? _categorias[PkCategoria.SelectedIndex]
            : new CategoriaGasto { Id = "cat_servicios", Nombre = "Servicios y Otros" };

        string? tipoComprobanteSeleccionado = PkTipoComprobante.SelectedItem?.ToString();
        if (string.IsNullOrWhiteSpace(tipoComprobanteSeleccionado))
        {
            MostrarError("Por favor selecciona el tipo de comprobante antes de guardar.");
            return;
        }

        string tipoComprobante = tipoComprobanteSeleccionado;
        string serieNumero = TxtSerieNumero.Text?.Trim() ?? string.Empty;
        DateTime fechaSeleccionada = DpFecha.Date ?? DateTime.Today;
        var instantaneaConfirmacion = new InstantaneaFormularioCrearGasto(
            Descripcion: descripcion,
            TextoMonto: TxtMonto.Text?.Trim() ?? string.Empty,
            Moneda: monedaSeleccionada,
            TipoComprobante: tipoComprobante,
            Ruc: ruc,
            SerieNumero: serieNumero,
            Fecha: fechaSeleccionada.Date,
            CategoriaId: categoriaSeleccionada.Id,
            ComprobanteId: _borradorCargado?.Comprobante?.Id ?? string.Empty);

        long operacionId = Interlocked.Increment(ref _operacionNavegacionId);
        _navegando = true;
        BtnGuardar.IsEnabled = false;
        try
        {
            // Regla D1 / DEF-PREVAL-01 / GA-FIN-01 / D4 / REG-OCR-07:
            // Evaluar primero el estado del contexto OCR (fail-closed ante ausencia/invalidez),
            // luego contradicciones OCR/QR (incluyendo identidad documental no resuelta) y coherencia financiera.
            decimal subtotalAGuardar = 0m;
            decimal igvAGuardar = 0m;
            bool desgloseDescartadoPorConflicto = false;

            bool esReciboHonorarios = PoliticaFinancieraGastos.EsReciboPorHonorarios(tipoComprobante);
            var evaluacionBorrador = PoliticaFinancieraGastos.EvaluarGuardadoBorradorCrearGasto(
                borrador: _borradorCargado,
                estadoContexto: _estadoContextoRevisionOcr,
                contexto: _contextoRevisionOcr,
                total: monto,
                monedaSeleccionada: monedaSeleccionada,
                tipoComprobante: tipoComprobante,
                ruc: ruc,
                serieNumero: serieNumero,
                fecha: fechaSeleccionada,
                subtotalOcr: _subtotalOriginalOcr,
                igvOcr: _igvOriginalOcr,
                tieneDesgloseTributarioOcr: _tieneDesgloseTributarioOcr,
                montoOriginalOcr: _montoOriginalOcr,
                monedaOriginalOcr: _monedaOriginalOcr);

            if (evaluacionBorrador.Bloqueado)
            {
                MostrarError(evaluacionBorrador.MensajeBloqueo ?? PoliticaFinancieraGastos.MensajeContextoRevisionNoDisponible);
                return;
            }

            if (evaluacionBorrador.RequiereConfirmacionContextoNoDisponible)
            {
                string mensajeSinContexto =
                    $"{PoliticaFinancieraGastos.MensajeContextoRevisionNoDisponible}\n\n" +
                    $"Datos actuales: {tipoComprobante} · {monedaSeleccionada} {monto:N2} · Fecha {fechaSeleccionada:dd/MM/yyyy}" +
                    (!string.IsNullOrEmpty(ruc) ? $" · RUC {ruc}" : string.Empty) +
                    (!string.IsNullOrEmpty(serieNumero) ? $" · {serieNumero}" : string.Empty) +
                    ".\n\nPara evitar guardar un desglose tributario no verificado o contradictorio, solo se registrará el importe total confirmado (Subtotal e IGV quedarán sin registrar).";

                bool confirmarSoloTotal = await DisplayAlertAsync(
                    PoliticaFinancieraGastos.TituloContextoRevisionNoDisponible,
                    mensajeSinContexto,
                    PoliticaFinancieraGastos.AccionGuardarSoloTotal,
                    PoliticaFinancieraGastos.AccionVolverARevisar);

                if (operacionId != Volatile.Read(ref _operacionNavegacionId) ||
                    !EsSesionVigente(generacion, uid) ||
                    _borradorCargado is null ||
                    _borradorGeneracionSesion != generacion ||
                    !string.Equals(_borradorUidSesion, uid, StringComparison.Ordinal) ||
                    !instantaneaConfirmacion.CoincideCon(CapturarInstantaneaActual(categoriaSeleccionada.Id)))
                {
                    if (!EsSesionVigente(generacion, uid))
                    {
                        LimpiarFormularioYBorrador();
                    }
                    return;
                }

                if (!confirmarSoloTotal)
                    return;

                desgloseDescartadoPorConflicto = true;
                subtotalAGuardar = 0m;
                igvAGuardar = 0m;
            }
            else if (evaluacionBorrador.RequiereConfirmacionConflictoOcrQr && evaluacionBorrador.ConflictosOcrQr.TieneConflictosCriticos)
            {
                var conflictos = evaluacionBorrador.ConflictosOcrQr;
                string resumenConflictos = string.Join("\n• ", conflictos.AdvertenciasCriticas.Take(4));
                bool afectaDesgloseOFuentes = conflictos.TieneConflictoIdentidad || conflictos.TieneConflictoImportes;

                string tituloConflicto = conflictos.TieneConflictoIdentidad
                    ? "Conflicto de identidad documental OCR / QR"
                    : (afectaDesgloseOFuentes
                        ? "Conflicto OCR / QR detectado"
                        : "Confirmar datos revisados OCR / QR");

                string detalleIdentidad = conflictos.TieneConflictoIdentidad
                    ? $" · RUC {ruc} · {serieNumero}"
                    : string.Empty;

                string mensajeConflicto = afectaDesgloseOFuentes
                    ? $"Se detectaron contradicciones o ambigüedades entre el texto OCR y el código QR:\n\n• {resumenConflictos}\n\n" +
                      $"Datos actuales del formulario: {tipoComprobante} · {monedaSeleccionada} {monto:N2}{detalleIdentidad}.\n" +
                      "Este formulario no permite editar manualmente Subtotal/IGV. Para guardar de forma segura sin conservar un desglose contradictorio, se registrará únicamente el importe total confirmado."
                    : $"Se detectaron contradicciones OCR/QR en los datos del comprobante:\n\n• {resumenConflictos}\n\n" +
                      $"¿Confirmas los datos actualmente ingresados ({tipoComprobante} · {monedaSeleccionada} {monto:N2} · Fecha {fechaSeleccionada:dd/MM/yyyy})?";

                string accionConfirmar = afectaDesgloseOFuentes
                    ? PoliticaFinancieraGastos.AccionGuardarSoloTotal
                    : "Confirmar datos revisados";

                bool confirmado = await DisplayAlertAsync(
                    tituloConflicto,
                    mensajeConflicto,
                    accionConfirmar,
                    "Cancelar");

                if (operacionId != Volatile.Read(ref _operacionNavegacionId) ||
                    !EsSesionVigente(generacion, uid) ||
                    _borradorCargado is null ||
                    _borradorGeneracionSesion != generacion ||
                    !string.Equals(_borradorUidSesion, uid, StringComparison.Ordinal) ||
                    !instantaneaConfirmacion.CoincideCon(CapturarInstantaneaActual(categoriaSeleccionada.Id)))
                {
                    if (!EsSesionVigente(generacion, uid))
                    {
                        LimpiarFormularioYBorrador();
                    }
                    return;
                }

                if (!confirmado)
                    return;

                if (afectaDesgloseOFuentes)
                {
                    desgloseDescartadoPorConflicto = true;
                    subtotalAGuardar = 0m;
                    igvAGuardar = 0m;
                }
            }

            if (_borradorCargado is not null &&
                _estadoContextoRevisionOcr == EstadoContextoRevisionOcr.ContextoValido &&
                _tieneDesgloseTributarioOcr &&
                !desgloseDescartadoPorConflicto)
            {
                // D2 / REG-OCR-05: si OCR no reconoció la moneda (_monedaOriginalOcr == null), la selección explícita
                // de PEN/USD por el usuario resuelve la moneda desconocida y no constituye un cambio contra una moneda OCR previa.
                bool monedaCambiadaDesdeOcr = _monedaOriginalOcr is not null &&
                                              !string.Equals(monedaSeleccionada, _monedaOriginalOcr, StringComparison.OrdinalIgnoreCase);

                bool tieneConceptosNoRepresentables = PoliticaFinancieraGastos.ContieneConceptosAdicionalesNoRepresentables(
                    _contextoRevisionOcr?.RawOcrText ?? _borradorCargado.Comprobante?.ItemsResumen,
                    _contextoRevisionOcr?.Advertencias);

                var clasificacion = PoliticaFinancieraGastos.ClasificarDesgloseFinanciero(
                    total: monto,
                    subtotalOcr: _subtotalOriginalOcr,
                    igvOcr: _igvOriginalOcr,
                    esReciboHonorarios: esReciboHonorarios,
                    montoOriginalOcr: _montoOriginalOcr,
                    monedaCambiadaDesdeOcr: monedaCambiadaDesdeOcr,
                    tieneConceptosNoRepresentables: tieneConceptosNoRepresentables);

                if (clasificacion.RequiereRevision)
                {
                    bool guardarSoloTotal = await DisplayAlertAsync(
                        PoliticaFinancieraGastos.TituloConfirmacionDesglose,
                        PoliticaFinancieraGastos.MensajeConfirmacionDesglose,
                        PoliticaFinancieraGastos.AccionGuardarSoloTotal,
                        PoliticaFinancieraGastos.AccionVolverARevisar);

                    if (operacionId != Volatile.Read(ref _operacionNavegacionId) ||
                        !EsSesionVigente(generacion, uid) ||
                        _borradorCargado is null ||
                        _borradorGeneracionSesion != generacion ||
                        !string.Equals(_borradorUidSesion, uid, StringComparison.Ordinal) ||
                        !instantaneaConfirmacion.CoincideCon(CapturarInstantaneaActual(categoriaSeleccionada.Id)))
                    {
                        if (!EsSesionVigente(generacion, uid))
                        {
                            LimpiarFormularioYBorrador();
                        }
                        return;
                    }

                    if (!guardarSoloTotal)
                        return;

                    subtotalAGuardar = 0m;
                    igvAGuardar = 0m;
                }
                else
                {
                    subtotalAGuardar = clasificacion.SubtotalConservable;
                    igvAGuardar = clasificacion.IgvConservable;
                }
            }

            // Revalidar H-008 e integridad de datos confirmados antes de construir y persistir el gasto definitivo.
            if (operacionId != Volatile.Read(ref _operacionNavegacionId) ||
                !EsSesionVigente(generacion, uid) ||
                !instantaneaConfirmacion.CoincideCon(CapturarInstantaneaActual(categoriaSeleccionada.Id)))
            {
                if (!EsSesionVigente(generacion, uid))
                {
                    LimpiarFormularioYBorrador();
                }
                return;
            }

            string simboloMoneda = SimboloDeMoneda(monedaSeleccionada);
            var comprobante = _borradorCargado?.Comprobante is not null
                ? new Comprobante
                {
                    Id = string.IsNullOrWhiteSpace(_borradorCargado.Comprobante.Id)
                        ? Guid.NewGuid().ToString("N")
                        : _borradorCargado.Comprobante.Id,
                    TipoComprobante = tipoComprobante,
                    RucEmisor = ruc,
                    SerieNumero = serieNumero,
                    RazonSocialEmisor = !string.IsNullOrWhiteSpace(_borradorCargado.Comprobante.RazonSocialEmisor)
                        ? _borradorCargado.Comprobante.RazonSocialEmisor
                        : descripcion,
                    FechaEmision = fechaSeleccionada,
                    Moneda = monedaSeleccionada,
                    SimboloMoneda = simboloMoneda,
                    Subtotal = subtotalAGuardar,
                    Igv = igvAGuardar,
                    Total = monto,
                    ConfianzaOcr = _borradorCargado.Comprobante.ConfianzaOcr,
                    ImagenRuta = _borradorCargado.Comprobante.ImagenRuta,
                    ItemsResumen = _borradorCargado.Comprobante.ItemsResumen
                }
                : new Comprobante
                {
                    Id = Guid.NewGuid().ToString("N"),
                    TipoComprobante = tipoComprobante,
                    RucEmisor = ruc,
                    SerieNumero = serieNumero,
                    RazonSocialEmisor = descripcion,
                    FechaEmision = fechaSeleccionada,
                    Moneda = monedaSeleccionada,
                    SimboloMoneda = simboloMoneda,
                    Subtotal = subtotalAGuardar,
                    Igv = igvAGuardar,
                    Total = monto
                };

            var nuevoGasto = new Gasto
            {
                Descripcion = descripcion,
                Monto = monto,
                Moneda = monedaSeleccionada,
                SimboloMoneda = simboloMoneda,
                Fecha = fechaSeleccionada,
                Estado = "Pendiente",
                CategoriaGastoId = categoriaSeleccionada.Id,
                Categoria = categoriaSeleccionada,
                ComprobanteId = comprobante.Id,
                Comprobante = comprobante,
                OrigenScanit = _borradorCargado?.OrigenScanit ?? false
            };

            bool guardado = _gastoServicio is GastoServicio gastoServicioConcreto
                ? await gastoServicioConcreto.GuardarGastoSiSesionVigenteAsync(nuevoGasto, generacion, uid)
                : await _gastoServicio.GuardarGastoAsync(nuevoGasto);
            var errorGuardado = _gastoServicio.UltimoError;

            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarFormularioYBorrador();
                return;
            }

            if (guardado)
            {
                LimpiarEstadoRevisionBorrador();

                await DisplayAlertAsync("Éxito", "Gasto registrado correctamente en RendiGastos.", "Aceptar");
                if (!EsSesionVigente(generacion, uid))
                {
                    LimpiarFormularioYBorrador();
                    return;
                }

                await Task.Delay(80);
                if (EsSesionVigente(generacion, uid) && Shell.Current is not null)
                {
                    await Shell.Current.GoToAsync("..", animate: false);
                }
            }
            else
            {
                var mensajeError = errorGuardado ?? "No se pudo registrar el gasto. Intenta nuevamente.";
                if (mensajeError.Contains("401", StringComparison.OrdinalIgnoreCase) ||
                    mensajeError.Contains("sesión", StringComparison.OrdinalIgnoreCase))
                {
                    mensajeError = "Tu sesión expiró, inicia sesión de nuevo.";
                }
                MostrarError(mensajeError);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CREARGASTO] Error guardando gasto: {ex.Message}");
            if (EsSesionVigente(generacion, uid))
            {
                MostrarError("No se pudo registrar el gasto. Intenta nuevamente.");
            }
        }
        finally
        {
            if (operacionId == Volatile.Read(ref _operacionNavegacionId))
            {
                _navegando = false;
                BtnGuardar.IsEnabled = true;
            }
        }
    }

    private async Task GuardarEdicionAsync(long generacion, string uid)
    {
        var gastoOriginal = _gastoEnEdicion;
        if (gastoOriginal is null ||
            string.IsNullOrWhiteSpace(gastoOriginal.Id) ||
            _edicionGeneracionSesion != generacion ||
            !string.Equals(_edicionUidSesion, uid, StringComparison.Ordinal) ||
            !string.Equals(gastoOriginal.UsuarioId, uid, StringComparison.Ordinal))
        {
            LimpiarFormularioYBorrador();
            MostrarError("Tu sesión cambió; vuelve a abrir el gasto desde el listado.");
            return;
        }

        string descripcion = TxtDescripcion.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(descripcion))
        {
            MostrarError("Por favor ingresa una descripción o proveedor para el gasto.");
            return;
        }

        string? monedaSeleccionada = ObtenerMonedaSeleccionada();
        if (string.IsNullOrWhiteSpace(monedaSeleccionada))
        {
            MostrarError("Por favor selecciona la moneda del gasto (PEN o USD).");
            return;
        }

        if (_monedaBloqueadaPorRendicion &&
            !string.IsNullOrWhiteSpace(_monedaOriginalOcr) &&
            !string.Equals(monedaSeleccionada, _monedaOriginalOcr, StringComparison.OrdinalIgnoreCase))
        {
            MostrarError("No se puede cambiar la moneda de un gasto vinculado a una rendición.");
            return;
        }

        if (!TryParsearImporteMonetario(TxtMonto.Text, out decimal monto, out string errorMonto))
        {
            MostrarError(errorMonto);
            return;
        }

        string ruc = TxtRuc.Text?.Trim() ?? string.Empty;
        if (!string.IsNullOrEmpty(ruc) && !EsRucEstructuralmenteValido(ruc))
        {
            MostrarError("El RUC emisor debe contener exactamente 11 dígitos numéricos.");
            return;
        }

        var categoriaSeleccionada = (_categorias.Count > 0 && PkCategoria.SelectedIndex >= 0 && PkCategoria.SelectedIndex < _categorias.Count)
            ? _categorias[PkCategoria.SelectedIndex]
            : new CategoriaGasto { Id = "cat_servicios", Nombre = "Servicios y Otros" };

        string? tipoComprobanteSeleccionado = PkTipoComprobante.SelectedItem?.ToString();
        if (string.IsNullOrWhiteSpace(tipoComprobanteSeleccionado))
        {
            tipoComprobanteSeleccionado = _tipoComprobanteOriginalSinLista;
        }
        if (string.IsNullOrWhiteSpace(tipoComprobanteSeleccionado))
        {
            MostrarError("Por favor selecciona el tipo de comprobante antes de guardar.");
            return;
        }

        string tipoComprobante = tipoComprobanteSeleccionado;
        string serieNumero = TxtSerieNumero.Text?.Trim() ?? string.Empty;
        DateTime fechaSeleccionada = DpFecha.Date ?? DateTime.Today;

        var instantaneaConfirmacion = new InstantaneaFormularioCrearGasto(
            Descripcion: descripcion,
            TextoMonto: TxtMonto.Text?.Trim() ?? string.Empty,
            Moneda: monedaSeleccionada,
            TipoComprobante: tipoComprobante,
            Ruc: ruc,
            SerieNumero: serieNumero,
            Fecha: fechaSeleccionada.Date,
            CategoriaId: categoriaSeleccionada.Id,
            ComprobanteId: gastoOriginal.ComprobanteId ?? string.Empty);

        long operacionId = Interlocked.Increment(ref _operacionNavegacionId);
        _navegando = true;
        BtnGuardar.IsEnabled = false;
        try
        {
            bool descartarDesgloseTributario = false;
            if (_tieneDesgloseTributarioOcr)
            {
                bool esReciboHonorarios = PoliticaFinancieraGastos.EsReciboPorHonorarios(tipoComprobante);
                bool monedaCambiada = _monedaOriginalOcr is not null &&
                                      !string.Equals(monedaSeleccionada, _monedaOriginalOcr, StringComparison.OrdinalIgnoreCase);
                bool totalCambiado = _montoOriginalOcr.HasValue && monto != _montoOriginalOcr.Value;
                bool afectaCoherenciaTributaria =
                    totalCambiado ||
                    monedaCambiada ||
                    (esReciboHonorarios && (_igvOriginalOcr > 0m || (_subtotalOriginalOcr > 0m && _subtotalOriginalOcr != monto)));

                if (afectaCoherenciaTributaria)
                {
                    bool tieneConceptosNoRepresentables = PoliticaFinancieraGastos.ContieneConceptosAdicionalesNoRepresentables(
                        gastoOriginal.Comprobante?.ItemsResumen);

                    var clasificacion = PoliticaFinancieraGastos.ClasificarDesgloseFinanciero(
                        total: monto,
                        subtotalOcr: _subtotalOriginalOcr,
                        igvOcr: _igvOriginalOcr,
                        esReciboHonorarios: esReciboHonorarios,
                        montoOriginalOcr: _montoOriginalOcr,
                        monedaCambiadaDesdeOcr: monedaCambiada,
                        tieneConceptosNoRepresentables: tieneConceptosNoRepresentables);

                    if (clasificacion.RequiereRevision)
                    {
                        bool guardarSoloTotal = await DisplayAlertAsync(
                            PoliticaFinancieraGastos.TituloConfirmacionDesglose,
                            PoliticaFinancieraGastos.MensajeConfirmacionDesglose,
                            PoliticaFinancieraGastos.AccionGuardarSoloTotal,
                            PoliticaFinancieraGastos.AccionVolverARevisar);

                        if (operacionId != Volatile.Read(ref _operacionNavegacionId) ||
                            !EsSesionVigente(generacion, uid) ||
                            !_esModoEdicion ||
                            !ReferenceEquals(_gastoEnEdicion, gastoOriginal) ||
                            _edicionGeneracionSesion != generacion ||
                            !string.Equals(_edicionUidSesion, uid, StringComparison.Ordinal) ||
                            !instantaneaConfirmacion.CoincideCon(CapturarInstantaneaActual(categoriaSeleccionada.Id)))
                        {
                            if (!EsSesionVigente(generacion, uid))
                            {
                                LimpiarFormularioYBorrador();
                            }
                            return;
                        }

                        if (!guardarSoloTotal)
                            return;

                        descartarDesgloseTributario = true;
                    }
                }
            }

            if (operacionId != Volatile.Read(ref _operacionNavegacionId) ||
                !EsSesionVigente(generacion, uid) ||
                !_esModoEdicion ||
                !ReferenceEquals(_gastoEnEdicion, gastoOriginal) ||
                !instantaneaConfirmacion.CoincideCon(CapturarInstantaneaActual(categoriaSeleccionada.Id)))
            {
                if (!EsSesionVigente(generacion, uid))
                {
                    LimpiarFormularioYBorrador();
                }
                return;
            }

            if (_gastoServicio is not GastoServicio gastoServicioConcreto)
            {
                MostrarError("No se encontró el servicio de actualización segura de gastos.");
                return;
            }

            var solicitud = new SolicitudActualizacionGasto(
                GastoId: gastoOriginal.Id,
                Descripcion: descripcion,
                Monto: monto,
                Moneda: monedaSeleccionada,
                Fecha: fechaSeleccionada,
                CategoriaGastoId: categoriaSeleccionada.Id,
                TipoComprobante: tipoComprobante,
                RucEmisor: ruc,
                SerieNumero: serieNumero,
                DescartarDesgloseTributario: descartarDesgloseTributario,
                InstantaneaEsperada: _instantaneaConcurrenciaEdicion);

            bool actualizado = await gastoServicioConcreto.ActualizarGastoSiSesionVigenteAsync(solicitud, generacion, uid);
            var errorGuardado = _gastoServicio.UltimoError;

            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarFormularioYBorrador();
                return;
            }

            if (actualizado)
            {
                _permitirSalidaDirectaEdicion = true;
                LimpiarEstadoEdicion();

                await DisplayAlertAsync("Éxito", "Gasto actualizado correctamente.", "Aceptar");
                if (!EsSesionVigente(generacion, uid))
                {
                    LimpiarFormularioYBorrador();
                    return;
                }

                await Task.Delay(80);
                if (EsSesionVigente(generacion, uid) && Shell.Current is not null)
                {
                    await Shell.Current.GoToAsync("..", animate: false);
                }
            }
            else
            {
                var mensajeError = errorGuardado ?? "No se pudo actualizar el gasto. Intenta nuevamente.";
                if (mensajeError.Contains("401", StringComparison.OrdinalIgnoreCase) ||
                    mensajeError.Contains("sesión", StringComparison.OrdinalIgnoreCase))
                {
                    mensajeError = "Tu sesión expiró, inicia sesión de nuevo.";
                }
                MostrarError(mensajeError);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CREARGASTO] Error actualizando gasto: {ex.Message}");
            if (EsSesionVigente(generacion, uid))
            {
                MostrarError("No se pudo actualizar el gasto. Intenta nuevamente.");
            }
        }
        finally
        {
            if (operacionId == Volatile.Read(ref _operacionNavegacionId))
            {
                _navegando = false;
                BtnGuardar.IsEnabled = true;
            }
        }
    }

    private InstantaneaFormularioCrearGasto CapturarInstantaneaActual(string categoriaIdRespaldo)
    {
        string categoriaActualId = (_categorias.Count > 0 && PkCategoria.SelectedIndex >= 0 && PkCategoria.SelectedIndex < _categorias.Count)
            ? _categorias[PkCategoria.SelectedIndex].Id
            : categoriaIdRespaldo;

        string tipoActual = PkTipoComprobante.SelectedItem?.ToString()
                            ?? (_esModoEdicion ? (_tipoComprobanteOriginalSinLista ?? string.Empty) : string.Empty);

        string comprobanteIdActual = _esModoEdicion
            ? (_gastoEnEdicion?.ComprobanteId ?? string.Empty)
            : (_borradorCargado?.Comprobante?.Id ?? string.Empty);

        return new InstantaneaFormularioCrearGasto(
            Descripcion: TxtDescripcion.Text?.Trim() ?? string.Empty,
            TextoMonto: TxtMonto.Text?.Trim() ?? string.Empty,
            Moneda: ObtenerMonedaSeleccionada() ?? string.Empty,
            TipoComprobante: tipoActual,
            Ruc: TxtRuc.Text?.Trim() ?? string.Empty,
            SerieNumero: TxtSerieNumero.Text?.Trim() ?? string.Empty,
            Fecha: (DpFecha.Date ?? DateTime.Today).Date,
            CategoriaId: categoriaActualId,
            ComprobanteId: comprobanteIdActual);
    }

    private bool TieneCambiosSinGuardarEdicion()
    {
        if (!_esModoEdicion || !_instantaneaInicialEdicion.HasValue || _gastoEnEdicion is null)
            return false;

        var actual = CapturarInstantaneaActual(_gastoEnEdicion.CategoriaGastoId ?? string.Empty);
        return !_instantaneaInicialEdicion.Value.CoincideCon(actual);
    }

    private async Task ConfirmarYSalirEdicionAsync()
    {
        if (_navegando)
            return;

        if (!_esModoEdicion || _permitirSalidaDirectaEdicion || !TieneCambiosSinGuardarEdicion())
        {
            if (_esModoEdicion)
            {
                _permitirSalidaDirectaEdicion = true;
                LimpiarEstadoEdicion();
            }
            await NavegarSeguroAsync("..", conRetrasoBreve: true);
            return;
        }

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            LimpiarFormularioYBorrador();
            return;
        }

        long operacionId = Interlocked.Increment(ref _operacionNavegacionId);
        _navegando = true;
        try
        {
            bool descartar = await DisplayAlertAsync(
                "Descartar cambios",
                "Tienes cambios sin guardar. ¿Deseas salir sin guardar?",
                "Descartar",
                "Seguir editando");

            if (operacionId != Volatile.Read(ref _operacionNavegacionId) ||
                !EsSesionVigente(generacion, uid))
            {
                if (!EsSesionVigente(generacion, uid))
                {
                    LimpiarFormularioYBorrador();
                }
                return;
            }

            if (!descartar)
                return;

            _permitirSalidaDirectaEdicion = true;
            LimpiarEstadoEdicion();

            await Task.Delay(50);
            if (EsSesionVigente(generacion, uid) && Shell.Current is not null)
            {
                await Shell.Current.GoToAsync("..", animate: false);
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CREARGASTO] Error al confirmar cancelación de edición: {ex.Message}");
        }
        finally
        {
            if (operacionId == Volatile.Read(ref _operacionNavegacionId))
            {
                _navegando = false;
            }
        }
    }

    protected override bool OnBackButtonPressed()
    {
        if (_esModoEdicion && !_permitirSalidaDirectaEdicion && TieneCambiosSinGuardarEdicion())
        {
            MainThread.BeginInvokeOnMainThread(async () => await ConfirmarYSalirEdicionAsync());
            return true;
        }

        return base.OnBackButtonPressed();
    }

    private void MostrarError(string mensaje)
    {
        LblError.Text = mensaje;
        ErrorBorder.IsVisible = true;
    }

    private async Task NavegarSeguroAsync(string ruta, bool conRetrasoBreve = false)
    {
        if (_navegando || string.IsNullOrWhiteSpace(ruta))
            return;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            LimpiarFormularioYBorrador();
            return;
        }

        if (Shell.Current is null)
            return;

        long operacionId = Interlocked.Increment(ref _operacionNavegacionId);
        _navegando = true;
        try
        {
            if (conRetrasoBreve)
            {
                await Task.Delay(50);
                if (!EsSesionVigente(generacion, uid) || Shell.Current is null)
                    return;
            }

            await Shell.Current.GoToAsync(ruta, animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CREARGASTO] Error de navegación: {ex.Message}");
            if (EsSesionVigente(generacion, uid))
            {
                await DisplayAlertAsync(
                    "Navegación",
                    "No se pudo completar la navegación. Intenta nuevamente.",
                    "Aceptar");
            }
        }
        finally
        {
            if (operacionId == Volatile.Read(ref _operacionNavegacionId))
            {
                _navegando = false;
            }
        }
    }

    private async void OnIrAScanitClicked(object? sender, EventArgs e)
    {
        if (_esModoEdicion)
            return;

        await NavegarSeguroAsync(Rutas.RutaScanit);
    }

    private async void OnVolverClicked(object? sender, EventArgs e)
    {
        if (_esModoEdicion)
        {
            await ConfirmarYSalirEdicionAsync();
            return;
        }

        await NavegarSeguroAsync("..", conRetrasoBreve: true);
    }
}

internal sealed record ContextoRevisionOcrScanit(
    long GeneracionSesion,
    string Uid,
    string ComprobanteId,
    IReadOnlyList<string> Advertencias,
    IReadOnlyList<string> CamposDudosos,
    string RawOcrText,
    string? MonedaReconocidaPorOcr,
    string? MonedaSeleccionadaManualmente,
    decimal? MontoOriginalOcr,
    string TipoDocumentoOcr,
    bool TipoDocumentoReconocido,
    bool IgvExplicitoCero,
    bool SubtotalExplicitoCero,
    long OperacionOrigenId = 0)
{
    internal const string ClaveNavegacion = "ContextoRevisionOcrScanit";
}

internal enum EstadoContextoRevisionOcr
{
    RegistroManual = 0,
    ContextoValido = 1,
    SinContexto = 2,
    ContextoInvalido = 3,
    ContextoOtroComprobante = 4,
    ContextoOtraSesion = 5
}

internal readonly record struct InstantaneaFormularioCrearGasto(
    string Descripcion,
    string TextoMonto,
    string Moneda,
    string TipoComprobante,
    string Ruc,
    string SerieNumero,
    DateTime Fecha,
    string CategoriaId,
    string ComprobanteId)
{
    internal bool CoincideCon(InstantaneaFormularioCrearGasto otra)
    {
        return string.Equals(Descripcion, otra.Descripcion, StringComparison.Ordinal) &&
               string.Equals(TextoMonto, otra.TextoMonto, StringComparison.Ordinal) &&
               string.Equals(Moneda, otra.Moneda, StringComparison.OrdinalIgnoreCase) &&
               string.Equals(TipoComprobante, otra.TipoComprobante, StringComparison.Ordinal) &&
               string.Equals(Ruc, otra.Ruc, StringComparison.Ordinal) &&
               string.Equals(SerieNumero, otra.SerieNumero, StringComparison.Ordinal) &&
               Fecha.Date == otra.Fecha.Date &&
               string.Equals(CategoriaId, otra.CategoriaId, StringComparison.Ordinal) &&
               string.Equals(ComprobanteId, otra.ComprobanteId, StringComparison.Ordinal);
    }
}

internal readonly record struct ResultadoEvaluacionGuardadoCrearGasto(
    EstadoContextoRevisionOcr EstadoContexto,
    bool Bloqueado,
    string? MensajeBloqueo,
    bool RequiereConfirmacionContextoNoDisponible,
    bool RequiereConfirmacionConflictoOcrQr,
    ResultadoConflictosOcrQr ConflictosOcrQr,
    bool PermiteGuardarSoloTotal);

internal readonly record struct ResultadoConflictosOcrQr(
    bool TieneConflictosCriticos,
    bool TieneConflictoIdentidad,
    bool TieneConflictoImportes,
    bool TieneConflictoMoneda,
    bool TieneConflictoTipoDocumento,
    bool TieneConflictoFecha,
    IReadOnlyList<string> AdvertenciasCriticas);

internal readonly record struct PresentacionVistaPreviaTributaria(
    string TextoSubtotal,
    double ConfianzaSubtotal,
    bool SubtotalDudoso,
    string TextoIgv,
    double ConfianzaIgv,
    bool IgvDudoso);

internal enum EstadoDesgloseFinanciero
{
    CompletoCoherente,
    ParcialCoherente,
    Desconocido,
    Inconsistente,
    ConceptosAdicionalesNoRepresentables
}

internal readonly record struct ResultadoClasificacionDesglose(
    EstadoDesgloseFinanciero Estado,
    decimal SubtotalConservable,
    decimal IgvConservable,
    bool RequiereRevision,
    string Motivo);

internal readonly record struct PresentacionDesgloseDetalle(
    string TextoSubtotal,
    string TextoIgv,
    bool SubtotalRequiereRevision,
    bool IgvRequiereRevision);

internal static class PoliticaFinancieraGastos
{
    internal const decimal ImporteMaximo = 999999999.99m;
    internal const decimal ToleranciaRedondeoCentimo = 0.01m;

    internal const string TituloConfirmacionDesglose = "Revisar desglose del comprobante";

    internal const string MensajeConfirmacionDesglose =
        "El subtotal o IGV reconocido no coincide con el importe total, o contiene información que RendiGastos no puede representar correctamente.\n\n" +
        "Puedes volver a revisar el comprobante o guardar únicamente el importe total, sin registrar el desglose tributario.";

    internal const string AccionGuardarSoloTotal = "Guardar solo total";
    internal const string AccionVolverARevisar = "Volver a revisar";

    internal const string TituloContextoRevisionNoDisponible = "Revisión requerida del comprobante";

    internal const string MensajeContextoRevisionNoDisponible =
        "No se pudo recuperar la información de revisión del comprobante. Verifica los datos antes de guardar.";

    internal static bool EsContextoEstructuralmenteValido(ContextoRevisionOcrScanit? contexto)
    {
        if (contexto is null)
            return false;

        if (string.IsNullOrWhiteSpace(contexto.Uid) ||
            string.Equals(contexto.Uid, "usuario_local", StringComparison.OrdinalIgnoreCase))
            return false;

        if (contexto.GeneracionSesion < 0 || contexto.OperacionOrigenId < 0)
            return false;

        if (string.IsNullOrWhiteSpace(contexto.ComprobanteId))
            return false;

        if (contexto.Advertencias is null || contexto.CamposDudosos is null)
            return false;

        return true;
    }

    internal static string ConstruirClaveConsumoContexto(ContextoRevisionOcrScanit contexto)
    {
        return $"{contexto.GeneracionSesion}|{contexto.Uid}|{contexto.ComprobanteId}|{contexto.OperacionOrigenId}";
    }

    internal static EstadoContextoRevisionOcr EvaluarEstadoContextoRevision(
        Gasto? borrador,
        ContextoRevisionOcrScanit? contextoRecibido,
        long generacionActual,
        string? uidActual,
        bool contextoRecibidoInvalido = false,
        bool contextoRecibidoOtraSesion = false)
    {
        if (borrador is null || !borrador.OrigenScanit)
            return EstadoContextoRevisionOcr.RegistroManual;

        if (contextoRecibidoOtraSesion)
            return EstadoContextoRevisionOcr.ContextoOtraSesion;

        if (contextoRecibidoInvalido)
            return EstadoContextoRevisionOcr.ContextoInvalido;

        if (contextoRecibido is null)
            return EstadoContextoRevisionOcr.SinContexto;

        if (!EsContextoEstructuralmenteValido(contextoRecibido))
            return EstadoContextoRevisionOcr.ContextoInvalido;

        if (string.IsNullOrWhiteSpace(uidActual) ||
            string.Equals(uidActual, "usuario_local", StringComparison.OrdinalIgnoreCase) ||
            contextoRecibido.GeneracionSesion != generacionActual ||
            !string.Equals(contextoRecibido.Uid, uidActual, StringComparison.Ordinal))
        {
            return EstadoContextoRevisionOcr.ContextoOtraSesion;
        }

        string? comprobanteIdBorrador = borrador.Comprobante?.Id;
        if (string.IsNullOrWhiteSpace(comprobanteIdBorrador) ||
            !string.Equals(contextoRecibido.ComprobanteId, comprobanteIdBorrador, StringComparison.Ordinal))
        {
            return EstadoContextoRevisionOcr.ContextoOtroComprobante;
        }

        return EstadoContextoRevisionOcr.ContextoValido;
    }

    internal static ResultadoEvaluacionGuardadoCrearGasto EvaluarGuardadoBorradorCrearGasto(
        Gasto? borrador,
        EstadoContextoRevisionOcr estadoContexto,
        ContextoRevisionOcrScanit? contexto,
        decimal total,
        string? monedaSeleccionada,
        string? tipoComprobante,
        string? ruc,
        string? serieNumero,
        DateTime fecha,
        decimal subtotalOcr,
        decimal igvOcr,
        bool tieneDesgloseTributarioOcr,
        decimal? montoOriginalOcr,
        string? monedaOriginalOcr)
    {
        var sinConflictos = new ResultadoConflictosOcrQr(false, false, false, false, false, false, Array.Empty<string>());

        if (borrador is null || !borrador.OrigenScanit)
        {
            return new ResultadoEvaluacionGuardadoCrearGasto(
                EstadoContextoRevisionOcr.RegistroManual,
                Bloqueado: false,
                MensajeBloqueo: null,
                RequiereConfirmacionContextoNoDisponible: false,
                RequiereConfirmacionConflictoOcrQr: false,
                ConflictosOcrQr: sinConflictos,
                PermiteGuardarSoloTotal: true);
        }

        if (!TryValidarImporteTotalDecimal(total, out string errorTotal))
        {
            return new ResultadoEvaluacionGuardadoCrearGasto(
                estadoContexto,
                Bloqueado: true,
                MensajeBloqueo: errorTotal,
                RequiereConfirmacionContextoNoDisponible: false,
                RequiereConfirmacionConflictoOcrQr: false,
                ConflictosOcrQr: sinConflictos,
                PermiteGuardarSoloTotal: false);
        }

        if (!TryNormalizarMonedaSoportada(monedaSeleccionada, out _, out _))
        {
            return new ResultadoEvaluacionGuardadoCrearGasto(
                estadoContexto,
                Bloqueado: true,
                MensajeBloqueo: "Por favor selecciona la moneda del gasto (PEN o USD) antes de guardar.",
                RequiereConfirmacionContextoNoDisponible: false,
                RequiereConfirmacionConflictoOcrQr: false,
                ConflictosOcrQr: sinConflictos,
                PermiteGuardarSoloTotal: false);
        }

        if (string.IsNullOrWhiteSpace(tipoComprobante))
        {
            return new ResultadoEvaluacionGuardadoCrearGasto(
                estadoContexto,
                Bloqueado: true,
                MensajeBloqueo: "Por favor selecciona el tipo de comprobante antes de guardar.",
                RequiereConfirmacionContextoNoDisponible: false,
                RequiereConfirmacionConflictoOcrQr: false,
                ConflictosOcrQr: sinConflictos,
                PermiteGuardarSoloTotal: false);
        }

        // D1 / Política fail-closed obligatoria: cualquier borrador Scanit sin contexto válido
        // jamás puede guardarse silenciosamente; exige confirmación expresa de "Guardar solo total" (0/0).
        if (estadoContexto != EstadoContextoRevisionOcr.ContextoValido || contexto is null)
        {
            return new ResultadoEvaluacionGuardadoCrearGasto(
                estadoContexto,
                Bloqueado: false,
                MensajeBloqueo: null,
                RequiereConfirmacionContextoNoDisponible: true,
                RequiereConfirmacionConflictoOcrQr: false,
                ConflictosOcrQr: sinConflictos,
                PermiteGuardarSoloTotal: true);
        }

        var conflictos = EvaluarConflictosOcrQr(contexto.Advertencias, contexto.CamposDudosos);

        // Sección 16.7 / PRE-B22: Si existe contradicción de identidad documental OCR/QR y los controles
        // de identidad del formulario (RUC 11 dígitos y Serie-Número) están vacíos o inválidos,
        // bloquear incluso "Guardar solo total" hasta que el usuario verifique e ingrese la identidad real.
        if (conflictos.TieneConflictoIdentidad)
        {
            string rucLimpio = ruc?.Trim() ?? string.Empty;
            bool rucValido = rucLimpio.Length == 11 && rucLimpio.All(char.IsAsciiDigit);
            bool serieValida = !string.IsNullOrWhiteSpace(serieNumero);

            if (!rucValido || !serieValida)
            {
                return new ResultadoEvaluacionGuardadoCrearGasto(
                    estadoContexto,
                    Bloqueado: true,
                    MensajeBloqueo: "Existe una contradicción de identidad documental OCR/QR (RUC o Serie-Número). Verifica e ingresa el RUC (11 dígitos) y la Serie-Número reales del comprobante antes de guardar.",
                    RequiereConfirmacionContextoNoDisponible: false,
                    RequiereConfirmacionConflictoOcrQr: true,
                    ConflictosOcrQr: conflictos,
                    PermiteGuardarSoloTotal: false);
            }
        }

        return new ResultadoEvaluacionGuardadoCrearGasto(
            estadoContexto,
            Bloqueado: false,
            MensajeBloqueo: null,
            RequiereConfirmacionContextoNoDisponible: false,
            RequiereConfirmacionConflictoOcrQr: conflictos.TieneConflictosCriticos,
            ConflictosOcrQr: conflictos,
            PermiteGuardarSoloTotal: true);
    }

    private static readonly string[] MarcadoresConceptosNoRepresentables =
    {
        "DESCUENTO",
        "DSCTO",
        "DCTO",
        "ICBPER",
        "OTROS TRIBUTOS",
        "OTROS CARGOS",
        "RECARGO AL CONSUMO",
        "PROPINA",
        "PERCEPCION",
        "PERCEPCIÓN",
        "RETENCION",
        "RETENCIÓN",
        "DETRACCION",
        "DETRACCIÓN",
        "OP. EXONERAD",
        "OP EXONERAD",
        "OPERACION EXONERAD",
        "OPERACIÓN EXONERAD",
        "EXONERADA",
        "EXONERADO",
        "OP. INAFECT",
        "OP INAFECT",
        "OPERACION INAFECT",
        "OPERACIÓN INAFECT",
        "INAFECTA",
        "INAFECTO",
        "OP. GRATUIT",
        "OPERACION GRATUIT",
        "OPERACIÓN GRATUIT",
        "NO GRAVAD"
    };

    internal static bool TryNormalizarMonedaSoportada(
        string? monedaCruda,
        out string codigoNormalizado,
        out string simboloNormalizado)
    {
        var limpio = monedaCruda?.Trim().ToUpperInvariant() ?? string.Empty;
        if (limpio is "PEN" or "S/" or "S/." or "SOLES" or "NUEVOS SOLES")
        {
            codigoNormalizado = "PEN";
            simboloNormalizado = "S/";
            return true;
        }

        if (limpio is "USD" or "$" or "US$" or "DOLARES" or "DÓLARES")
        {
            codigoNormalizado = "USD";
            simboloNormalizado = "$";
            return true;
        }

        codigoNormalizado = string.Empty;
        simboloNormalizado = string.Empty;
        return false;
    }

    internal static bool TieneMaximoDosDecimales(decimal valor)
    {
        return decimal.Round(valor, 2, MidpointRounding.AwayFromZero) == valor;
    }

    internal static bool TryValidarImporteTotalDecimal(decimal valor, out string mensajeError)
    {
        mensajeError = string.Empty;

        if (valor <= 0m)
        {
            mensajeError = "Por favor ingresa un importe válido mayor a cero.";
            return false;
        }

        if (valor > ImporteMaximo)
        {
            mensajeError = "El importe excede el límite máximo autorizado de 999,999,999.99.";
            return false;
        }

        if (!TieneMaximoDosDecimales(valor))
        {
            mensajeError = "Ingresa como máximo dos decimales en el importe (ej. 1250.50).";
            return false;
        }

        return true;
    }

    internal static bool TryParsearImporteMonetario(string? entrada, out decimal monto, out string mensajeError)
    {
        monto = 0m;
        mensajeError = string.Empty;

        if (string.IsNullOrWhiteSpace(entrada))
        {
            mensajeError = "Por favor ingresa un importe válido mayor a cero.";
            return false;
        }

        string limpio = entrada.Trim();
        if (limpio.StartsWith("-", StringComparison.Ordinal))
        {
            mensajeError = "El importe debe ser mayor a cero.";
            return false;
        }

        if (limpio.StartsWith("+", StringComparison.Ordinal))
        {
            mensajeError = "Ingresa solo números y separadores válidos (ej. 1250.50).";
            return false;
        }

        foreach (char c in limpio)
        {
            if (!char.IsAsciiDigit(c) && c != '.' && c != ',')
            {
                mensajeError = "Ingresa un importe numérico válido sin símbolos ni letras (ej. 1250.50).";
                return false;
            }
        }

        int cantPuntos = limpio.Count(c => c == '.');
        int cantComas = limpio.Count(c => c == ',');
        string normalizado;

        if (cantPuntos == 0 && cantComas == 0)
        {
            normalizado = limpio;
        }
        else if (cantPuntos > 0 && cantComas > 0)
        {
            int ultimoPunto = limpio.LastIndexOf('.');
            int ultimaComa = limpio.LastIndexOf(',');

            if (ultimoPunto > ultimaComa)
            {
                if (cantPuntos != 1)
                {
                    mensajeError = "El formato del importe no es válido. Ejemplo: 1,250.50 o 1250.50.";
                    return false;
                }

                string parteEntera = limpio[..ultimoPunto];
                string parteDecimal = limpio[(ultimoPunto + 1)..];
                if (!Regex.IsMatch(parteEntera, @"^\d{1,3}(,\d{3})+$") || !Regex.IsMatch(parteDecimal, @"^\d{1,2}$"))
                {
                    mensajeError = "El formato del importe no es válido. Ejemplo: 1,250.50 o 1250.50.";
                    return false;
                }

                normalizado = parteEntera.Replace(",", string.Empty) + "." + parteDecimal;
            }
            else
            {
                if (cantComas != 1)
                {
                    mensajeError = "El formato del importe no es válido. Ejemplo: 1.250,50 o 1250,50.";
                    return false;
                }

                string parteEntera = limpio[..ultimaComa];
                string parteDecimal = limpio[(ultimaComa + 1)..];
                if (!Regex.IsMatch(parteEntera, @"^\d{1,3}(\.\d{3})+$") || !Regex.IsMatch(parteDecimal, @"^\d{1,2}$"))
                {
                    mensajeError = "El formato del importe no es válido. Ejemplo: 1.250,50 o 1250,50.";
                    return false;
                }

                normalizado = parteEntera.Replace(".", string.Empty) + "." + parteDecimal;
            }
        }
        else if (cantPuntos > 0)
        {
            if (cantPuntos == 1)
            {
                int pos = limpio.IndexOf('.');
                string parteEntera = limpio[..pos];
                string parteDecimal = limpio[(pos + 1)..];
                if (parteEntera.Length == 0 || parteDecimal.Length == 0)
                {
                    mensajeError = "El formato del importe no es válido. Ejemplo: 1250.50.";
                    return false;
                }

                if (parteDecimal.Length is 1 or 2)
                {
                    normalizado = parteEntera + "." + parteDecimal;
                }
                else if (parteDecimal.Length == 3 && parteEntera.Length <= 3)
                {
                    mensajeError = "El importe con un único punto y tres dígitos es ambiguo (ej. 1.250). Ingresa sin separador de miles o con decimales (ej. 1250 o 1250.00).";
                    return false;
                }
                else
                {
                    mensajeError = "Ingresa como máximo dos decimales en el importe (ej. 1250.50).";
                    return false;
                }
            }
            else
            {
                if (!Regex.IsMatch(limpio, @"^\d{1,3}(\.\d{3})+$"))
                {
                    mensajeError = "Los separadores de miles del importe no tienen una posición válida.";
                    return false;
                }

                normalizado = limpio.Replace(".", string.Empty);
            }
        }
        else
        {
            if (cantComas == 1)
            {
                int pos = limpio.IndexOf(',');
                string parteEntera = limpio[..pos];
                string parteDecimal = limpio[(pos + 1)..];
                if (parteEntera.Length == 0 || parteDecimal.Length == 0)
                {
                    mensajeError = "El formato del importe no es válido. Ejemplo: 1250,50.";
                    return false;
                }

                if (parteDecimal.Length is 1 or 2)
                {
                    normalizado = parteEntera + "." + parteDecimal;
                }
                else if (parteDecimal.Length == 3 && parteEntera.Length <= 3)
                {
                    mensajeError = "El importe con una única coma y tres dígitos es ambiguo (ej. 1,250). Ingresa sin separador de miles o con decimales (ej. 1250 o 1250.00).";
                    return false;
                }
                else
                {
                    mensajeError = "Ingresa como máximo dos decimales en el importe (ej. 1250,50).";
                    return false;
                }
            }
            else
            {
                if (!Regex.IsMatch(limpio, @"^\d{1,3}(,\d{3})+$"))
                {
                    mensajeError = "Los separadores de miles del importe no tienen una posición válida.";
                    return false;
                }

                normalizado = limpio.Replace(",", string.Empty);
            }
        }

        if (!decimal.TryParse(normalizado, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out monto))
        {
            mensajeError = "El importe excede el límite máximo autorizado de 999,999,999.99.";
            return false;
        }

        if (!TryValidarImporteTotalDecimal(monto, out mensajeError))
        {
            monto = 0m;
            return false;
        }

        return true;
    }

    internal static bool TryParsearImporteOcr(
        string? entrada,
        string? monedaEsperada,
        out decimal monto,
        out string mensajeError)
    {
        monto = 0m;
        mensajeError = string.Empty;

        if (string.IsNullOrWhiteSpace(entrada))
        {
            mensajeError = "Por favor ingresa un importe válido mayor a cero.";
            return false;
        }

        string limpio = entrada.Trim();
        string? monedaPrefijo = null;
        string candidatoNumerico = limpio;

        var matchPen = Regex.Match(limpio, @"^(?:S/\.|S/|PEN)(?:\s+|(?=\d))(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (matchPen.Success)
        {
            monedaPrefijo = "PEN";
            candidatoNumerico = matchPen.Groups[1].Value.Trim();
        }
        else
        {
            var matchUsd = Regex.Match(limpio, @"^(?:US\$|USD|\$)(?:\s+|(?=\d))(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (matchUsd.Success)
            {
                monedaPrefijo = "USD";
                candidatoNumerico = matchUsd.Groups[1].Value.Trim();
            }
        }

        if (monedaPrefijo is not null &&
            !string.IsNullOrWhiteSpace(monedaEsperada) &&
            !string.Equals(monedaPrefijo, monedaEsperada, StringComparison.OrdinalIgnoreCase))
        {
            mensajeError = $"El símbolo de moneda en el importe ({monedaPrefijo}) no coincide con la moneda del comprobante ({monedaEsperada}).";
            return false;
        }

        return TryParsearImporteMonetario(candidatoNumerico, out monto, out mensajeError);
    }

    internal static bool EsReciboPorHonorarios(string? tipoComprobante, string? textoOcr = null)
    {
        if (!string.IsNullOrWhiteSpace(tipoComprobante) &&
            (string.Equals(tipoComprobante.Trim(), "Recibo por Honorarios", StringComparison.OrdinalIgnoreCase) ||
             tipoComprobante.Contains("Honorarios", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(textoOcr) &&
            (textoOcr.Contains("RECIBO POR HONORARIOS", StringComparison.OrdinalIgnoreCase) ||
             textoOcr.Contains("RECIBO DE HONORARIOS", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    internal static string FormatearTipoDocumento(ReceiptDocumentType docType) => docType switch
    {
        ReceiptDocumentType.Factura => "Factura Electrónica",
        ReceiptDocumentType.Boleta => "Boleta de Venta",
        ReceiptDocumentType.ReciboPorHonorarios => "Recibo por Honorarios",
        ReceiptDocumentType.NotaDeCredito => "Nota de Crédito",
        ReceiptDocumentType.Ticket => "Ticket / Recibo",
        _ => "Comprobante de Pago"
    };

    internal static string ResolverTipoComprobanteParaGasto(ReceiptData receipt)
    {
        if (receipt is null)
            return "Comprobante de Pago";

        if (receipt.DocumentType == ReceiptDocumentType.ReciboPorHonorarios)
            return "Recibo por Honorarios";

        if (receipt.DocumentType != ReceiptDocumentType.Unknown)
            return FormatearTipoDocumento(receipt.DocumentType);

        string tipoBase = FormatearTipoDocumento(receipt.DocumentType);
        return EsReciboPorHonorarios(tipoBase, receipt.RawOcrText)
            ? "Recibo por Honorarios"
            : tipoBase;
    }

    internal static PresentacionVistaPreviaTributaria ResolverPresentacionVistaPreviaTributaria(
        ReceiptData receipt,
        string simboloMonedaMostrada)
    {
        string prefijo = string.IsNullOrWhiteSpace(simboloMonedaMostrada)
            ? string.Empty
            : $"{simboloMonedaMostrada.Trim()} ";

        string tipoResuelto = ResolverTipoComprobanteParaGasto(receipt);
        bool esReciboHonorarios = EsReciboPorHonorarios(tipoResuelto);
        bool esReciboHonorariosInequivoco = esReciboHonorarios &&
                                            receipt.DocumentType == ReceiptDocumentType.ReciboPorHonorarios &&
                                            !receipt.IsFieldDoubtful(ReceiptFieldNames.DocumentType);

        string textoSubtotal;
        double confSubtotal;
        bool subtotalDudoso;
        if (receipt.Subtotal.HasValue && receipt.Subtotal.Value > 0m)
        {
            textoSubtotal = $"{prefijo}{receipt.Subtotal.Value:N2}";
            confSubtotal = receipt.GetFieldConfidence(ReceiptFieldNames.Subtotal);
            subtotalDudoso = receipt.IsFieldDoubtful(ReceiptFieldNames.Subtotal);
        }
        else if (receipt.Subtotal.HasValue && receipt.Subtotal.Value == 0m)
        {
            textoSubtotal = $"{prefijo}0.00";
            confSubtotal = receipt.GetFieldConfidence(ReceiptFieldNames.Subtotal);
            subtotalDudoso = receipt.IsFieldDoubtful(ReceiptFieldNames.Subtotal);
        }
        else if (receipt.Subtotal.HasValue && receipt.Subtotal.Value < 0m)
        {
            textoSubtotal = $"{prefijo}{receipt.Subtotal.Value:N2}";
            confSubtotal = receipt.GetFieldConfidence(ReceiptFieldNames.Subtotal);
            subtotalDudoso = true;
        }
        else
        {
            textoSubtotal = "No registrado";
            confSubtotal = 0.0;
            subtotalDudoso = false;
        }

        string textoIgv;
        double confIgv;
        bool igvDudoso;
        if (receipt.TaxAmount.HasValue && receipt.TaxAmount.Value > 0m)
        {
            textoIgv = $"{prefijo}{receipt.TaxAmount.Value:N2}";
            confIgv = receipt.GetFieldConfidence(ReceiptFieldNames.TaxAmount);
            igvDudoso = esReciboHonorarios || receipt.IsFieldDoubtful(ReceiptFieldNames.TaxAmount);
        }
        else if (receipt.TaxAmount.HasValue && receipt.TaxAmount.Value == 0m)
        {
            if (esReciboHonorariosInequivoco)
            {
                textoIgv = "No aplica";
                confIgv = receipt.GetFieldConfidence(ReceiptFieldNames.TaxAmount);
                igvDudoso = false;
            }
            else
            {
                textoIgv = $"{prefijo}0.00";
                confIgv = receipt.GetFieldConfidence(ReceiptFieldNames.TaxAmount);
                igvDudoso = receipt.IsFieldDoubtful(ReceiptFieldNames.TaxAmount);
            }
        }
        else if (receipt.TaxAmount.HasValue && receipt.TaxAmount.Value < 0m)
        {
            textoIgv = $"{prefijo}{receipt.TaxAmount.Value:N2}";
            confIgv = receipt.GetFieldConfidence(ReceiptFieldNames.TaxAmount);
            igvDudoso = true;
        }
        else
        {
            textoIgv = esReciboHonorariosInequivoco ? "No aplica" : "No registrado";
            confIgv = 0.0;
            igvDudoso = false;
        }

        return new PresentacionVistaPreviaTributaria(
            textoSubtotal,
            confSubtotal,
            subtotalDudoso,
            textoIgv,
            confIgv,
            igvDudoso);
    }

    internal static ResultadoConflictosOcrQr EvaluarConflictosOcrQr(
        IEnumerable<string>? advertencias,
        IEnumerable<string>? camposDudosos = null)
    {
        var criticas = new List<string>();
        bool conflictoIdentidad = false;
        bool conflictoImportes = false;
        bool conflictoMoneda = false;
        bool conflictoTipo = false;
        bool conflictoFecha = false;

        if (advertencias is not null)
        {
            foreach (var raw in advertencias)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                string adv = raw.Trim();
                bool esCritica = false;

                if (adv.Contains("Conflicto de identidad", StringComparison.OrdinalIgnoreCase) ||
                    adv.Contains("Identidad insuficiente", StringComparison.OrdinalIgnoreCase))
                {
                    conflictoIdentidad = true;
                    esCritica = true;
                }

                if (adv.Contains("Contradicción en Importe Total", StringComparison.OrdinalIgnoreCase) ||
                    adv.Contains("Contradicción en IGV", StringComparison.OrdinalIgnoreCase) ||
                    adv.Contains("Contradicción en IVA", StringComparison.OrdinalIgnoreCase) ||
                    adv.Contains("impidió adoptar", StringComparison.OrdinalIgnoreCase) ||
                    adv.Contains("múltiples candidatos incompatibles", StringComparison.OrdinalIgnoreCase) ||
                    adv.Contains("Discrepancia entre el Total numérico", StringComparison.OrdinalIgnoreCase) ||
                    adv.Contains("Bloque vertical de resumen tributario ambiguo", StringComparison.OrdinalIgnoreCase) ||
                    adv.Contains("ambiguo sin separador decimal", StringComparison.OrdinalIgnoreCase) ||
                    adv.Contains("sin separador decimal", StringComparison.OrdinalIgnoreCase) ||
                    adv.Contains("Posible confusión entre tasa tributaria", StringComparison.OrdinalIgnoreCase) ||
                    adv.Contains("en el código QR SUNAT fue rechazado", StringComparison.OrdinalIgnoreCase))
                {
                    conflictoImportes = true;
                    esCritica = true;
                }

                if (adv.Contains("Contradicción de moneda", StringComparison.OrdinalIgnoreCase))
                {
                    conflictoMoneda = true;
                    esCritica = true;
                }

                if (adv.Contains("Contradicción de tipo documental", StringComparison.OrdinalIgnoreCase))
                {
                    conflictoTipo = true;
                    esCritica = true;
                }

                if (adv.Contains("Contradicción en fecha de emisión", StringComparison.OrdinalIgnoreCase))
                {
                    conflictoFecha = true;
                    esCritica = true;
                }

                if (esCritica && !criticas.Contains(adv, StringComparer.OrdinalIgnoreCase))
                {
                    criticas.Add(adv);
                }
            }
        }

        bool tieneCriticos = criticas.Count > 0 ||
                             conflictoIdentidad ||
                             conflictoImportes ||
                             conflictoMoneda ||
                             conflictoTipo ||
                             conflictoFecha;

        return new ResultadoConflictosOcrQr(
            tieneCriticos,
            conflictoIdentidad,
            conflictoImportes,
            conflictoMoneda,
            conflictoTipo,
            conflictoFecha,
            criticas);
    }

    internal static bool ContieneConceptosAdicionalesNoRepresentables(
        string? texto,
        IEnumerable<string>? advertencias = null)
    {
        if (ContieneMarcadorConceptoNoRepresentable(texto))
            return true;

        if (advertencias is not null)
        {
            foreach (var adv in advertencias)
            {
                if (ContieneMarcadorConceptoNoRepresentable(adv))
                    return true;
            }
        }

        return false;
    }

    private static readonly Regex RegexIscMarcador = new(
        @"\bI\.?S\.?C\.?\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex RegexSiguienteEtiquetaResumen = new(
        @"(?<![A-Za-z0-9])(?:SUB\s*[-]?\s*TOTAL|OP(?:ERACIONES?)?[.\-\s]*GRAV|BASE\s+IMPONIBLE|I\.?\s*G\.?\s*V\.?|IMPUESTO\s+GENERAL\s+A\s+LAS\s+VENTAS|IMP(?:ORTE|\.)?\s+T[O0]TAL|T[O0]TAL\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex RegexTokenNumericoLinea = new(
        @"(?<![A-Za-z0-9.,])([+-]?\d[\d.,]*)(?![0-9])",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex RegexPrefijoMonedaPegado = new(
        @"(S/(?!N\b)\.?|US\$|\$|€|£|R\$|\b(?:PEN|USD|EUR))(?=[+-]?\d)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static bool ContieneMarcadorConceptoNoRepresentable(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto))
            return false;

        // REG-FIN-01: Evaluar línea por línea para distinguir conceptos con importe explícito 0.00
        // (ej. "OP. EXONERADA: S/ 0.00", "ICBPER: 0.00", "DESCUENTO: 0.00") frente a conceptos positivos,
        // negativos o sin importe reconocible (que SÍ deben activar la revisión).
        var lineas = texto.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var linea in lineas)
        {
            if (!TryEncontrarMarcadorConceptoEnLinea(linea, out int finMarcador))
                continue;

            var cola = linea[finMarcador..];
            var siguiente = RegexSiguienteEtiquetaResumen.Match(cola);
            if (siguiente.Success)
            {
                cola = cola[..siguiente.Index];
            }

            if (!EsSegmentoConceptoExplicitamenteCero(cola))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryEncontrarMarcadorConceptoEnLinea(string linea, out int finMarcador)
    {
        finMarcador = -1;
        foreach (string marcador in MarcadoresConceptosNoRepresentables)
        {
            int idx = linea.IndexOf(marcador, StringComparison.OrdinalIgnoreCase);
            if (idx >= 0)
            {
                int fin = idx + marcador.Length;
                // Consumir letras restantes de la palabra (ej. "EXONERAD" -> "EXONERADAS")
                while (fin < linea.Length && char.IsLetter(linea[fin]))
                {
                    fin++;
                }

                finMarcador = fin;
                return true;
            }
        }

        var matchIsc = RegexIscMarcador.Match(linea);
        if (matchIsc.Success)
        {
            finMarcador = matchIsc.Index + matchIsc.Length;
            return true;
        }

        return false;
    }

    private static bool EsSegmentoConceptoExplicitamenteCero(string segmento)
    {
        if (string.IsNullOrWhiteSpace(segmento))
            return false;

        var preparado = RegexPrefijoMonedaPegado.Replace(segmento, "$1 ");
        var matches = RegexTokenNumericoLinea.Matches(preparado);
        if (matches.Count == 0)
            return false;

        bool encontroCeroExplicito = false;
        foreach (Match match in matches)
        {
            var token = match.Groups[1].Value;
            int endIdx = match.Index + match.Length;

            // Ignorar porcentajes explícitos (ej. "RETENCION 8% S/ 0.00" -> evaluar 0.00, no 8%)
            if (endIdx < preparado.Length && preparado[endIdx] == '%')
                continue;

            // Cualquier importe negativo (ej. "-10.00") cuenta como concepto no representable real (FIN-R13).
            if (token.StartsWith('-'))
                return false;

            if (!TryParsearImporteCeroOPositivoConcepto(token, out decimal valor))
                return false;

            if (valor != 0m)
                return false;

            encontroCeroExplicito = true;
        }

        return encontroCeroExplicito;
    }

    private static bool TryParsearImporteCeroOPositivoConcepto(string token, out decimal valor)
    {
        valor = 0m;
        if (string.IsNullOrWhiteSpace(token))
            return false;

        var limpio = token.Trim();
        if (limpio.StartsWith('+') || limpio.StartsWith('-'))
            return false;

        var normalizado = limpio.Replace(',', '.');
        if (normalizado.Count(c => c == '.') > 1)
            return false;

        return decimal.TryParse(normalizado, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out valor);
    }

    internal static bool TieneEvidenciaRedondeoUnCentimo(decimal subtotal, decimal igv, decimal total)
    {
        if (subtotal <= 0m || igv <= 0m || total <= 0m)
            return false;

        if (Math.Abs((subtotal + igv) - total) != ToleranciaRedondeoCentimo)
            return false;

        return CoincideTasaConFraccionSubcentimo(subtotal, igv, 0.18m) ||
               CoincideTasaConFraccionSubcentimo(subtotal, igv, 0.10m);
    }

    private static bool CoincideTasaConFraccionSubcentimo(decimal subtotal, decimal igv, decimal tasa)
    {
        decimal igvExacto = subtotal * tasa;
        if (TieneMaximoDosDecimales(igvExacto))
            return false;

        decimal igvRedondeado = decimal.Round(igvExacto, 2, MidpointRounding.AwayFromZero);
        return Math.Abs(igvRedondeado - igv) <= ToleranciaRedondeoCentimo;
    }

    internal static ResultadoClasificacionDesglose ClasificarDesgloseFinanciero(
        decimal total,
        decimal? subtotalOcr,
        decimal? igvOcr,
        bool esReciboHonorarios,
        decimal? montoOriginalOcr = null,
        bool monedaCambiadaDesdeOcr = false,
        bool tieneConceptosNoRepresentables = false)
    {
        if (!TryValidarImporteTotalDecimal(total, out string errorTotal))
        {
            return new ResultadoClasificacionDesglose(
                EstadoDesgloseFinanciero.Inconsistente,
                0m,
                0m,
                true,
                errorTotal);
        }

        bool tieneSubtotal = subtotalOcr.HasValue && subtotalOcr.Value != 0m;
        bool tieneIgv = igvOcr.HasValue && igvOcr.Value != 0m;

        if (!tieneSubtotal && !tieneIgv)
        {
            return new ResultadoClasificacionDesglose(
                EstadoDesgloseFinanciero.Desconocido,
                0m,
                0m,
                false,
                "Sin desglose tributario reconocido.");
        }

        if (subtotalOcr is < 0m)
        {
            return new ResultadoClasificacionDesglose(
                EstadoDesgloseFinanciero.Inconsistente,
                0m,
                0m,
                true,
                "El subtotal reconocido es negativo.");
        }

        if (igvOcr is < 0m)
        {
            return new ResultadoClasificacionDesglose(
                EstadoDesgloseFinanciero.Inconsistente,
                0m,
                0m,
                true,
                "El IGV reconocido es negativo.");
        }

        if (subtotalOcr is > ImporteMaximo || igvOcr is > ImporteMaximo)
        {
            return new ResultadoClasificacionDesglose(
                EstadoDesgloseFinanciero.Inconsistente,
                0m,
                0m,
                true,
                "Uno de los componentes tributarios excede el límite máximo autorizado.");
        }

        if ((subtotalOcr.HasValue && !TieneMaximoDosDecimales(subtotalOcr.Value)) ||
            (igvOcr.HasValue && !TieneMaximoDosDecimales(igvOcr.Value)))
        {
            return new ResultadoClasificacionDesglose(
                EstadoDesgloseFinanciero.Inconsistente,
                0m,
                0m,
                true,
                "Uno de los componentes tributarios excede dos decimales.");
        }

        if (monedaCambiadaDesdeOcr)
        {
            return new ResultadoClasificacionDesglose(
                EstadoDesgloseFinanciero.Inconsistente,
                0m,
                0m,
                true,
                "La moneda fue modificada respecto al comprobante OCR.");
        }

        decimal sub = subtotalOcr ?? 0m;
        decimal igv = igvOcr ?? 0m;

        if (esReciboHonorarios && igv > 0m)
        {
            return new ResultadoClasificacionDesglose(
                EstadoDesgloseFinanciero.Inconsistente,
                0m,
                0m,
                true,
                "Un Recibo por Honorarios no corresponde a un IGV positivo.");
        }

        if (sub > total)
        {
            return new ResultadoClasificacionDesglose(
                tieneConceptosNoRepresentables
                    ? EstadoDesgloseFinanciero.ConceptosAdicionalesNoRepresentables
                    : EstadoDesgloseFinanciero.Inconsistente,
                0m,
                0m,
                true,
                tieneConceptosNoRepresentables
                    ? "El comprobante contiene descuentos o retenciones que no pueden representarse completamente."
                    : "El subtotal reconocido supera el importe total.");
        }

        if (igv > 0m && igv >= total)
        {
            return new ResultadoClasificacionDesglose(
                EstadoDesgloseFinanciero.Inconsistente,
                0m,
                0m,
                true,
                "El IGV reconocido es igual o superior al importe total.");
        }

        bool totalEditadoDesdeOcr = montoOriginalOcr.HasValue && total != montoOriginalOcr.Value;

        if (sub > 0m && igv > 0m)
        {
            decimal suma = sub + igv;
            decimal diferencia = Math.Abs(suma - total);

            if (diferencia == 0m)
            {
                return new ResultadoClasificacionDesglose(
                    EstadoDesgloseFinanciero.CompletoCoherente,
                    sub,
                    igv,
                    false,
                    "Desglose completo y aritméticamente coherente.");
            }

            if (!totalEditadoDesdeOcr &&
                !tieneConceptosNoRepresentables &&
                diferencia == ToleranciaRedondeoCentimo &&
                TieneEvidenciaRedondeoUnCentimo(sub, igv, total))
            {
                return new ResultadoClasificacionDesglose(
                    EstadoDesgloseFinanciero.CompletoCoherente,
                    sub,
                    igv,
                    false,
                    "Desglose completo coherente dentro de la tolerancia de redondeo de un céntimo.");
            }

            if (tieneConceptosNoRepresentables && !totalEditadoDesdeOcr)
            {
                return new ResultadoClasificacionDesglose(
                    EstadoDesgloseFinanciero.ConceptosAdicionalesNoRepresentables,
                    0m,
                    0m,
                    true,
                    "El desglose contiene conceptos adicionales no representables en el modelo actual.");
            }

            return new ResultadoClasificacionDesglose(
                EstadoDesgloseFinanciero.Inconsistente,
                0m,
                0m,
                true,
                "La suma de subtotal e IGV no coincide con el importe total.");
        }

        // Desglose parcial: solo uno de los dos componentes es mayor que cero.
        if (totalEditadoDesdeOcr)
        {
            return new ResultadoClasificacionDesglose(
                EstadoDesgloseFinanciero.Inconsistente,
                0m,
                0m,
                true,
                "El importe total fue modificado respecto al total OCR original.");
        }

        if (esReciboHonorarios && sub > 0m && sub != total)
        {
            return new ResultadoClasificacionDesglose(
                tieneConceptosNoRepresentables
                    ? EstadoDesgloseFinanciero.ConceptosAdicionalesNoRepresentables
                    : EstadoDesgloseFinanciero.Inconsistente,
                0m,
                0m,
                true,
                "El subtotal del Recibo por Honorarios no coincide con el importe total.");
        }

        if (sub > 0m)
        {
            return new ResultadoClasificacionDesglose(
                EstadoDesgloseFinanciero.ParcialCoherente,
                sub,
                0m,
                false,
                "Desglose parcial válido (solo subtotal reconocido; IGV no registrado).");
        }

        return new ResultadoClasificacionDesglose(
            EstadoDesgloseFinanciero.ParcialCoherente,
            0m,
            igv,
            false,
            "Desglose parcial válido (solo IGV reconocido; subtotal no registrado).");
    }

    internal static PresentacionDesgloseDetalle FormatearDesgloseDetalle(
        Comprobante? comprobante,
        string simboloMoneda)
    {
        if (comprobante is null)
        {
            return new PresentacionDesgloseDetalle("No registrado", "No registrado", false, false);
        }

        bool esReciboHonorarios = EsReciboPorHonorarios(comprobante.TipoComprobante);
        decimal subtotal = comprobante.Subtotal;
        decimal igv = comprobante.Igv;

        string textoSubtotal;
        bool subtotalRevisar = false;
        if (subtotal > 0m)
        {
            textoSubtotal = $"{simboloMoneda} {subtotal:N2}";
        }
        else if (subtotal < 0m)
        {
            textoSubtotal = $"{simboloMoneda} {subtotal:N2} (revisar)";
            subtotalRevisar = true;
        }
        else
        {
            textoSubtotal = "No registrado";
        }

        string textoIgv;
        bool igvRevisar = false;
        if (igv > 0m)
        {
            if (esReciboHonorarios)
            {
                textoIgv = $"{simboloMoneda} {igv:N2} (revisar)";
                igvRevisar = true;
            }
            else
            {
                textoIgv = $"{simboloMoneda} {igv:N2}";
            }
        }
        else if (igv < 0m)
        {
            textoIgv = $"{simboloMoneda} {igv:N2} (revisar)";
            igvRevisar = true;
        }
        else
        {
            textoIgv = esReciboHonorarios ? "No aplica" : "No registrado";
        }

        return new PresentacionDesgloseDetalle(textoSubtotal, textoIgv, subtotalRevisar, igvRevisar);
    }
}
