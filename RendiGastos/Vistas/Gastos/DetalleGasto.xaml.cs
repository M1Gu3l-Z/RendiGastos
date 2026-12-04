using System.Threading;
using Microsoft.Maui.ApplicationModel;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Modelos.Rendiciones;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;
using RendiGastos.Servicios.Rendiciones;

namespace RendiGastos.Vistas.Gastos;

[QueryProperty(nameof(GastoId), "id")]
public partial class DetalleGasto : ContentPage
{
    private readonly IGastoServicio _gastoServicio;
    private AutenticacionServicio? _authSuscrito;
    private CancellationTokenSource? _ctsMiniatura;
    private Gasto? _gastoActual;
    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private long _gastoActualGeneracion;
    private string? _gastoActualUid;
    private bool _gastoActualEditable;
    private bool _gastoTieneImagenRegistrada;
    private long _solicitudCargaId;
    private long _operacionAccionId;
    private bool _ocupado;
    private bool _navegando;

    public string? GastoId { get; set; }

    public DetalleGasto(IGastoServicio gastoServicio)
    {
        InitializeComponent();
        _gastoServicio = gastoServicio ?? throw new ArgumentNullException(nameof(gastoServicio));

        Loaded += OnDetalleGastoLoaded;
        Unloaded += OnDetalleGastoUnloaded;
    }

    private void OnDetalleGastoLoaded(object? sender, EventArgs e)
    {
        SuscribirCambiosSesion();
    }

    private void OnDetalleGastoUnloaded(object? sender, EventArgs e)
    {
        DesuscribirCambiosSesion();
        CancelarCargaMiniatura();
        ImgMiniaturaComprobante.Source = null;
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        CancelarCargaMiniatura();
        ImgMiniaturaComprobante.Source = null;
    }

    private void CancelarCargaMiniatura()
    {
        var anterior = Interlocked.Exchange(ref _ctsMiniatura, null);
        if (anterior is not null)
        {
            try { anterior.Cancel(); } catch { }
            try { anterior.Dispose(); } catch { }
        }
    }

    private AlmacenamientoComprobantesServicio ObtenerAlmacenamientoComprobantes()
    {
        return Handler?.MauiContext?.Services.GetService<AlmacenamientoComprobantesServicio>()
               ?? IPlatformApplication.Current?.Services?.GetService<AlmacenamientoComprobantesServicio>()
               ?? new AlmacenamientoComprobantesServicio();
    }

    private IAutenticacionServicio? ObtenerServicioAutenticacion()
    {
        return Handler?.MauiContext?.Services.GetService<IAutenticacionServicio>()
               ?? IPlatformApplication.Current?.Services?.GetService<IAutenticacionServicio>()
               ?? AutenticacionServicio.InstanciaActiva;
    }

    private void SuscribirCambiosSesion()
    {
        var authConcreto = ObtenerServicioAutenticacion() as AutenticacionServicio
                           ?? AutenticacionServicio.InstanciaActiva;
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
        var auth = ObtenerServicioAutenticacion();
        if (auth is AutenticacionServicio authConcreto)
        {
            var (generacion, uid) = authConcreto.ObtenerInstantaneaSesion();
            return (generacion, EsUidAutenticadoValido(uid) ? uid : null);
        }

        var uidActual = auth?.ObtenerUidActual();
        return (0, EsUidAutenticadoValido(uidActual) ? uidActual : null);
    }

    private bool EsSesionVigente(long generacionEsperada, string? uidEsperado)
    {
        if (!EsUidAutenticadoValido(uidEsperado))
            return false;

        var auth = ObtenerServicioAutenticacion();
        if (auth is AutenticacionServicio authConcreto)
            return authConcreto.EsSesionVigente(generacionEsperada, uidEsperado);

        return string.Equals(auth?.ObtenerUidActual(), uidEsperado, StringComparison.Ordinal);
    }

    private bool EsCargaVigente(long generacionEsperada, string uidEsperado, long solicitudId)
    {
        return solicitudId == Volatile.Read(ref _solicitudCargaId) &&
               EsSesionVigente(generacionEsperada, uidEsperado);
    }

    private void OnSesionCambiada()
    {
        Interlocked.Increment(ref _solicitudCargaId);
        Interlocked.Increment(ref _operacionAccionId);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            var (generacion, uid) = ObtenerInstantaneaSesion();
            if (generacion != _generacionSesionActual ||
                !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal) ||
                !EsUidAutenticadoValido(uid))
            {
                _generacionSesionActual = generacion;
                _uidSesionActual = EsUidAutenticadoValido(uid) ? uid : null;
                LimpiarDetalleActual(mostrarNoEncontrado: false);
            }
        });
    }

    private void LimpiarDetalleActual(bool mostrarNoEncontrado, string? titulo = null, string? subtitulo = null)
    {
        CancelarCargaMiniatura();
        _gastoActual = null;
        _gastoActualGeneracion = 0;
        _gastoActualUid = null;
        _gastoActualEditable = false;
        _gastoTieneImagenRegistrada = false;
        _ocupado = false;
        _navegando = false;
        BtnEditar.IsVisible = false;
        BtnEliminar.IsVisible = false;
        CardPrincipal.IsVisible = false;
        CardComprobante.IsVisible = false;
        ImgMiniaturaComprobante.Source = null;
        ImgMiniaturaComprobante.IsVisible = false;
        LblAvisoMiniaturaComprobante.IsVisible = false;
        LblAvisoMiniaturaComprobante.Text = string.Empty;
        CardDetalles.IsVisible = false;
        SeccionProveedor.IsVisible = false;
        SeccionItemsResumen.IsVisible = false;
        LblProveedor.Text = string.Empty;
        LblItemsResumen.Text = string.Empty;
        LblRendicionAsociada.Text = string.Empty;
        LblSubtotal.Text = "No registrado";
        LblSubtotal.TextColor = Color.FromArgb("#15345B");
        LblIgv.Text = "No registrado";
        LblIgv.TextColor = Color.FromArgb("#15345B");
        LblNoEncontradoTitulo.Text = string.IsNullOrWhiteSpace(titulo) ? "Gasto no encontrado" : titulo;
        LblNoEncontradoSubtitulo.Text = string.IsNullOrWhiteSpace(subtitulo)
            ? "El comprobante solicitado no está disponible para tu sesión actual."
            : subtitulo;
        BorderNoEncontrado.IsVisible = mostrarNoEncontrado;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        Interlocked.Increment(ref _operacionAccionId);
        _ocupado = false;
        _navegando = false;
        SuscribirCambiosSesion();

        var solicitudId = Interlocked.Increment(ref _solicitudCargaId);
        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            _generacionSesionActual = generacion;
            _uidSesionActual = null;
            LimpiarDetalleActual(mostrarNoEncontrado: false);
            return;
        }

        _generacionSesionActual = generacion;
        _uidSesionActual = uid;

        // GastoId ya viene decodificado por MAUI Shell QueryProperty;
        // ExtraerIdDeUrl solo decodifica una vez la URL cruda de respaldo.
        var id = GastoId;
        if (string.IsNullOrWhiteSpace(id))
        {
            var url = Shell.Current?.CurrentState?.Location?.ToString() ?? string.Empty;
            id = ExtraerIdDeUrl(url);
        }

        if (string.IsNullOrWhiteSpace(id))
        {
            LimpiarDetalleActual(mostrarNoEncontrado: true);
            return;
        }

        await CargarDetalleAsync(id, generacion, uid!, solicitudId);
    }

    private static string? ExtraerIdDeUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var match = System.Text.RegularExpressions.Regex.Match(url, @"[?&]id=([^&?]+)");
        return match.Success ? Uri.UnescapeDataString(match.Groups[1].Value) : null;
    }

    private static (string Codigo, string Simbolo, string Etiqueta) ResolverMonedaDetalle(Gasto gasto)
    {
        var monedaCruda = gasto.Moneda?.Trim() ?? string.Empty;
        var monedaUpper = monedaCruda.ToUpperInvariant();
        var simboloCrudo = gasto.SimboloMoneda?.Trim() ?? string.Empty;
        var simboloUpper = simboloCrudo.ToUpperInvariant();

        if (monedaUpper is "USD" or "$" or "US$" or "DOLARES" or "DÓLARES")
            return ("USD", "$", "USD · Dólares ($)");

        if (monedaUpper is "PEN" or "S/" or "S/." or "SOLES" or "NUEVOS SOLES")
            return ("PEN", "S/", "PEN · Soles (S/)");

        if (string.IsNullOrEmpty(monedaUpper))
        {
            if (simboloUpper is "$" or "US$" or "USD")
                return ("USD", "$", "USD · Dólares ($)");

            if (string.IsNullOrEmpty(simboloUpper) || simboloUpper is "S/" or "S/." or "PEN")
                return ("PEN", "S/", "PEN · Soles (S/)");

            return (simboloUpper, simboloCrudo, simboloCrudo);
        }

        string simboloReal = !string.IsNullOrWhiteSpace(simboloCrudo) &&
                             !string.Equals(simboloCrudo, "S/", StringComparison.OrdinalIgnoreCase) &&
                             !string.Equals(simboloCrudo, "S/.", StringComparison.OrdinalIgnoreCase)
            ? simboloCrudo
            : monedaUpper;
        return (monedaUpper, simboloReal, $"{monedaUpper} ({simboloReal})");
    }

    private static string EtiquetaEstadoRendicion(string? estado)
    {
        if (string.Equals(estado, "Enviada", StringComparison.OrdinalIgnoreCase))
            return "Pendiente de envío";
        if (string.Equals(estado, "Aprobada", StringComparison.OrdinalIgnoreCase))
            return "Aprobada";
        if (string.Equals(estado, "Rechazada", StringComparison.OrdinalIgnoreCase))
            return "Rechazada";
        return "Borrador";
    }

    private async Task CargarDetalleAsync(string id, long generacion, string uid, long solicitudId)
    {
        try
        {
            var gasto = await _gastoServicio.ObtenerGastoPorIdAsync(id);
            var errorConsulta = _gastoServicio.UltimoError;

            if (!EsCargaVigente(generacion, uid, solicitudId))
                return;

            if (gasto is null)
            {
                if (!string.IsNullOrWhiteSpace(errorConsulta))
                {
                    LimpiarDetalleActual(
                        mostrarNoEncontrado: true,
                        titulo: "No se pudo cargar el gasto",
                        subtitulo: "Ocurrió un problema al consultar el registro. Intenta nuevamente.");
                }
                else
                {
                    LimpiarDetalleActual(mostrarNoEncontrado: true);
                }
                return;
            }

            if (!string.Equals(gasto.UsuarioId, uid, StringComparison.Ordinal))
            {
                LimpiarDetalleActual(mostrarNoEncontrado: true);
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
                    if (!EsCargaVigente(generacion, uid, solicitudId))
                        return;

                    if (rendicionCandidata is not null &&
                        string.Equals(rendicionCandidata.UsuarioId, uid, StringComparison.Ordinal))
                    {
                        rendicionAsociada = rendicionCandidata;
                    }
                }
            }

            _gastoActual = gasto;
            _gastoActualGeneracion = generacion;
            _gastoActualUid = uid;

            var (_, simbolo, etiquetaMoneda) = ResolverMonedaDetalle(gasto);
            LblSimboloMoneda.Text = simbolo;
            LblMonto.Text = gasto.Monto.ToString("N2");
            LblEstado.Text = gasto.Estado;
            ActualizarColorEstado(gasto.Estado);

            LblOrigen.Text = gasto.OrigenScanit ? "Scanit 2.0 ⚡" : "Registro Manual";
            LblDescripcion.Text = gasto.Descripcion;
            LblMoneda.Text = etiquetaMoneda;

            var proveedor = gasto.Comprobante?.RazonSocialEmisor?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(proveedor) &&
                !string.Equals(proveedor, gasto.Descripcion?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                LblProveedor.Text = proveedor;
                SeccionProveedor.IsVisible = true;
            }
            else
            {
                LblProveedor.Text = string.Empty;
                SeccionProveedor.IsVisible = false;
            }

            LblFecha.Text = gasto.Fecha.ToString("dd/MM/yyyy");
            LblCategoria.Text = gasto.Categoria?.Nombre ?? "Servicios y Otros";

            if (string.IsNullOrWhiteSpace(gasto.RendicionId))
            {
                LblRendicionAsociada.Text = "Sin rendición asignada";
            }
            else if (rendicionAsociada is not null)
            {
                string tituloRend = string.IsNullOrWhiteSpace(rendicionAsociada.Titulo)
                    ? "Rendición vinculada"
                    : rendicionAsociada.Titulo.Trim();
                LblRendicionAsociada.Text = $"{tituloRend} · {EtiquetaEstadoRendicion(rendicionAsociada.Estado)}";
            }
            else
            {
                LblRendicionAsociada.Text = "Rendición vinculada";
            }

            LblComprobante.Text = !string.IsNullOrWhiteSpace(gasto.Comprobante?.TipoComprobante)
                ? gasto.Comprobante.TipoComprobante
                : "No especificado";
            LblRuc.Text = !string.IsNullOrWhiteSpace(gasto.Comprobante?.RucEmisor)
                ? gasto.Comprobante.RucEmisor
                : "No especificado";
            LblSerieNumero.Text = !string.IsNullOrWhiteSpace(gasto.Comprobante?.SerieNumero)
                ? gasto.Comprobante.SerieNumero
                : "No especificado";

            // Regla GA-FIN-02 / DEF-GAS-05: nunca fabricar un IGV inexistente en pantalla
            // ni presentar componentes desconocidos como importes iguales a cero.
            var desgloseDetalle = PoliticaFinancieraGastos.FormatearDesgloseDetalle(gasto.Comprobante, simbolo);
            LblSubtotal.Text = desgloseDetalle.TextoSubtotal;
            LblSubtotal.TextColor = Color.FromArgb(desgloseDetalle.SubtotalRequiereRevision ? "#B45309" : "#15345B");
            LblIgv.Text = desgloseDetalle.TextoIgv;
            LblIgv.TextColor = Color.FromArgb(desgloseDetalle.IgvRequiereRevision ? "#B45309" : "#15345B");

            var itemsResumen = gasto.Comprobante?.ItemsResumen?.Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(itemsResumen))
            {
                LblItemsResumen.Text = itemsResumen;
                SeccionItemsResumen.IsVisible = true;
            }
            else
            {
                LblItemsResumen.Text = string.Empty;
                SeccionItemsResumen.IsVisible = false;
            }

            bool puedeEditarOEliminar = !string.Equals(gasto.Estado, "Aprobado", StringComparison.OrdinalIgnoreCase) &&
                                        !string.Equals(gasto.Estado, "Rechazado", StringComparison.OrdinalIgnoreCase);

            if (puedeEditarOEliminar && !string.IsNullOrWhiteSpace(gasto.RendicionId))
            {
                puedeEditarOEliminar = rendicionAsociada is not null &&
                                       string.Equals(rendicionAsociada.Estado, "Borrador", StringComparison.OrdinalIgnoreCase);
            }

            _gastoActualEditable = puedeEditarOEliminar;
            BtnEditar.IsVisible = puedeEditarOEliminar;
            BtnEliminar.IsVisible = puedeEditarOEliminar;
            CardPrincipal.IsVisible = true;
            CardDetalles.IsVisible = true;
            BorderNoEncontrado.IsVisible = false;

            await CargarVistaPreviaComprobanteAsync(gasto, generacion, uid, solicitudId);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al cargar detalle: {ex.Message}");
            if (EsCargaVigente(generacion, uid, solicitudId))
            {
                LimpiarDetalleActual(
                    mostrarNoEncontrado: true,
                    titulo: "No se pudo cargar el gasto",
                    subtitulo: "Ocurrió un problema al consultar el registro. Intenta nuevamente.");
            }
        }
    }

    private void ActualizarColorEstado(string estado)
    {
        if (string.Equals(estado, "Aprobado", StringComparison.OrdinalIgnoreCase))
        {
            BorderEstado.BackgroundColor = Color.FromArgb("#E8F8F0");
            BorderEstado.Stroke = Color.FromArgb("#2DBD73");
            LblEstado.TextColor = Color.FromArgb("#1E8E53");
        }
        else if (string.Equals(estado, "Rechazado", StringComparison.OrdinalIgnoreCase))
        {
            BorderEstado.BackgroundColor = Color.FromArgb("#FEE2E2");
            BorderEstado.Stroke = Color.FromArgb("#EF4444");
            LblEstado.TextColor = Color.FromArgb("#991B1B");
        }
        else if (string.Equals(estado, "En Rendición", StringComparison.OrdinalIgnoreCase))
        {
            BorderEstado.BackgroundColor = Color.FromArgb("#EAF5FB");
            BorderEstado.Stroke = Color.FromArgb("#1686A3");
            LblEstado.TextColor = Color.FromArgb("#124B63");
        }
        else
        {
            BorderEstado.BackgroundColor = Color.FromArgb("#FEF3C7");
            BorderEstado.Stroke = Color.FromArgb("#F59E0B");
            LblEstado.TextColor = Color.FromArgb("#B45309");
        }
    }

    private async Task CargarVistaPreviaComprobanteAsync(Gasto gasto, long generacion, string uid, long solicitudId)
    {
        CancelarCargaMiniatura();
        ImgMiniaturaComprobante.Source = null;
        ImgMiniaturaComprobante.IsVisible = false;
        LblAvisoMiniaturaComprobante.IsVisible = false;
        LblAvisoMiniaturaComprobante.Text = string.Empty;
        _gastoTieneImagenRegistrada = false;

        if (gasto.Comprobante is null || string.IsNullOrWhiteSpace(gasto.Comprobante.ImagenRuta))
        {
            CardComprobante.IsVisible = false;
            return;
        }

        var almacenamiento = ObtenerAlmacenamientoComprobantes();
        var acceso = VisorComprobanteSeguridad.EvaluarAccesoComprobante(
            gasto,
            uid,
            gasto.Comprobante.Id,
            almacenamiento);

        if (!EsCargaVigente(generacion, uid, solicitudId))
            return;

        if (acceso.Estado == EstadoAccesoComprobante.SinImagen ||
            acceso.Estado == EstadoAccesoComprobante.AccesoRechazado ||
            acceso.Estado == EstadoAccesoComprobante.SesionInvalida ||
            acceso.Estado == EstadoAccesoComprobante.GastoNoDisponible)
        {
            CardComprobante.IsVisible = false;
            return;
        }

        _gastoTieneImagenRegistrada = true;
        CardComprobante.IsVisible = true;

        if (acceso.Estado == EstadoAccesoComprobante.ArchivoInexistente ||
            acceso.Estado == EstadoAccesoComprobante.ArchivoDanado ||
            string.IsNullOrWhiteSpace(acceso.RutaCanonizada))
        {
            BorderEstadoImagenComprobante.BackgroundColor = Color.FromArgb("#FEF3C7");
            BorderEstadoImagenComprobante.Stroke = Color.FromArgb("#F59E0B");
            LblEstadoImagenComprobante.TextColor = Color.FromArgb("#B45309");
            LblEstadoImagenComprobante.Text = acceso.Estado == EstadoAccesoComprobante.ArchivoDanado
                ? "Archivo dañado"
                : "No disponible";

            LblAvisoMiniaturaComprobante.Text = acceso.Estado == EstadoAccesoComprobante.ArchivoDanado
                ? "No se pudo previsualizar el comprobante."
                : "La imagen histórica no está disponible en el dispositivo.";
            LblAvisoMiniaturaComprobante.IsVisible = true;
            return;
        }

        BorderEstadoImagenComprobante.BackgroundColor = Color.FromArgb("#EAF5FB");
        BorderEstadoImagenComprobante.Stroke = Color.FromArgb("#1686A3");
        LblEstadoImagenComprobante.TextColor = Color.FromArgb("#124B63");
        LblEstadoImagenComprobante.Text = "Disponible";

        var cts = new CancellationTokenSource();
        var anterior = Interlocked.Exchange(ref _ctsMiniatura, cts);
        if (anterior is not null)
        {
            try { anterior.Cancel(); } catch { }
            try { anterior.Dispose(); } catch { }
        }

        try
        {
            var miniatura = await VisorComprobanteSeguridad.CargarYDecodificarImagenSeguraAsync(
                acceso.RutaCanonizada,
                VisorComprobanteSeguridad.BordeMaximoMiniaturaPx,
                cts.Token);

            if (!EsCargaVigente(generacion, uid, solicitudId) || cts.IsCancellationRequested)
                return;

            if (miniatura is null || miniatura.Bytes.Length == 0)
            {
                BorderEstadoImagenComprobante.BackgroundColor = Color.FromArgb("#FEF3C7");
                BorderEstadoImagenComprobante.Stroke = Color.FromArgb("#F59E0B");
                LblEstadoImagenComprobante.TextColor = Color.FromArgb("#B45309");
                LblEstadoImagenComprobante.Text = "Archivo dañado";
                LblAvisoMiniaturaComprobante.Text = "No se pudo previsualizar el comprobante.";
                LblAvisoMiniaturaComprobante.IsVisible = true;
                return;
            }

            var bytes = miniatura.Bytes;
            ImgMiniaturaComprobante.Source = ImageSource.FromStream(() => new MemoryStream(bytes, writable: false));
            ImgMiniaturaComprobante.IsVisible = true;
        }
        catch (OperationCanceledException)
        {
            // Cancelación controlada al cambiar de pantalla o sesión.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DETALLEGASTO] Error controlado cargando miniatura ({ex.GetType().Name}).");
            if (EsCargaVigente(generacion, uid, solicitudId))
            {
                LblAvisoMiniaturaComprobante.Text = "No se pudo previsualizar el comprobante.";
                LblAvisoMiniaturaComprobante.IsVisible = true;
            }
        }
    }

    private async void OnVerComprobanteClicked(object? sender, EventArgs e)
    {
        if (_ocupado || _navegando || !_gastoTieneImagenRegistrada || Shell.Current is null)
            return;

        var gasto = _gastoActual;
        var generacion = _gastoActualGeneracion;
        var uid = _gastoActualUid;
        if (gasto is null ||
            string.IsNullOrWhiteSpace(gasto.Id) ||
            gasto.Comprobante is null ||
            string.IsNullOrWhiteSpace(gasto.Comprobante.ImagenRuta) ||
            !EsSesionVigente(generacion, uid) ||
            !string.Equals(gasto.UsuarioId, uid, StringComparison.Ordinal))
        {
            return;
        }

        string compId = !string.IsNullOrWhiteSpace(gasto.Comprobante.Id)
            ? gasto.Comprobante.Id
            : (gasto.ComprobanteId ?? string.Empty);

        long accionId = Interlocked.Increment(ref _operacionAccionId);
        _navegando = true;
        try
        {
            string destino = string.IsNullOrWhiteSpace(compId)
                ? $"{VisorComprobante.RutaNavegacion}?gastoId={Uri.EscapeDataString(gasto.Id)}"
                : $"{VisorComprobante.RutaNavegacion}?gastoId={Uri.EscapeDataString(gasto.Id)}&comprobanteId={Uri.EscapeDataString(compId)}";

            await Shell.Current.GoToAsync(destino, animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DETALLEGASTO] Error al abrir visor ({ex.GetType().Name}).");
            if (accionId == Volatile.Read(ref _operacionAccionId) && EsSesionVigente(generacion, uid))
            {
                await DisplayAlertAsync("Comprobante", "No se pudo abrir el visor de comprobantes. Intenta nuevamente.", "Aceptar");
            }
        }
        finally
        {
            if (accionId == Volatile.Read(ref _operacionAccionId))
            {
                _navegando = false;
            }
        }
    }

    private async void OnEditarClicked(object? sender, EventArgs e)
    {
        if (_ocupado || _navegando || !_gastoActualEditable || Shell.Current is null)
            return;

        var gasto = _gastoActual;
        var generacion = _gastoActualGeneracion;
        var uid = _gastoActualUid;
        if (gasto is null ||
            string.IsNullOrWhiteSpace(gasto.Id) ||
            !EsSesionVigente(generacion, uid) ||
            !string.Equals(gasto.UsuarioId, uid, StringComparison.Ordinal))
        {
            return;
        }

        long accionId = Interlocked.Increment(ref _operacionAccionId);
        _navegando = true;
        try
        {
            await Shell.Current.GoToAsync($"{Rutas.CrearGasto}?editId={Uri.EscapeDataString(gasto.Id)}", animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DETALLEGASTO] Error al abrir edición: {ex.Message}");
            if (accionId == Volatile.Read(ref _operacionAccionId) && EsSesionVigente(generacion, uid))
            {
                await DisplayAlertAsync("Edición", "No se pudo abrir la pantalla de edición. Intenta nuevamente.", "Aceptar");
            }
        }
        finally
        {
            if (accionId == Volatile.Read(ref _operacionAccionId))
            {
                _navegando = false;
            }
        }
    }

    private async void OnEliminarClicked(object? sender, EventArgs e)
    {
        if (_ocupado || _navegando)
            return;

        var gasto = _gastoActual;
        var generacion = _gastoActualGeneracion;
        var uid = _gastoActualUid;
        if (gasto is null ||
            string.IsNullOrWhiteSpace(gasto.Id) ||
            !EsSesionVigente(generacion, uid) ||
            !string.Equals(gasto.UsuarioId, uid, StringComparison.Ordinal))
        {
            return;
        }

        long accionId = Interlocked.Increment(ref _operacionAccionId);
        _ocupado = true;
        try
        {
            bool confirmar = await DisplayAlertAsync(
                "Eliminar gasto",
                $"¿Deseas eliminar el gasto \"{gasto.Descripcion}\"?",
                "Sí, eliminar",
                "Cancelar");

            if (!confirmar)
                return;

            if (accionId != Volatile.Read(ref _operacionAccionId) ||
                !EsSesionVigente(generacion, uid) ||
                !ReferenceEquals(_gastoActual, gasto) ||
                !string.Equals(gasto.UsuarioId, uid, StringComparison.Ordinal))
            {
                return;
            }

            bool eliminado = _gastoServicio is GastoServicio gastoServicioConcreto
                ? await gastoServicioConcreto.EliminarGastoSiSesionVigenteAsync(gasto.Id, generacion, uid)
                : await _gastoServicio.EliminarGastoAsync(gasto.Id);
            var mensajeErrorServicio = _gastoServicio.UltimoError;

            if (!EsSesionVigente(generacion, uid))
                return;

            if (eliminado)
            {
                LimpiarDetalleActual(mostrarNoEncontrado: false);
                if (Shell.Current is not null)
                {
                    await Shell.Current.GoToAsync("..", animate: false);
                }
            }
            else
            {
                string mensajeError = !string.IsNullOrWhiteSpace(mensajeErrorServicio)
                    ? mensajeErrorServicio
                    : "No se pudo eliminar el gasto.";
                await DisplayAlertAsync("Error", mensajeError, "Aceptar");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DETALLEGASTO] Error eliminando gasto: {ex.Message}");
            if (accionId == Volatile.Read(ref _operacionAccionId) && EsSesionVigente(generacion, uid))
            {
                await DisplayAlertAsync("Error", "No se pudo eliminar el gasto. Intenta nuevamente.", "Aceptar");
            }
        }
        finally
        {
            if (accionId == Volatile.Read(ref _operacionAccionId))
            {
                _ocupado = false;
            }
        }
    }

    private async void OnVolverClicked(object? sender, EventArgs e)
    {
        if (_ocupado || _navegando || Shell.Current is null)
            return;

        long accionId = Interlocked.Increment(ref _operacionAccionId);
        _navegando = true;
        try
        {
            await Shell.Current.GoToAsync("..", animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DETALLEGASTO] Error al regresar: {ex.Message}");
        }
        finally
        {
            if (accionId == Volatile.Read(ref _operacionAccionId))
            {
                _navegando = false;
            }
        }
    }
}
