using System.Threading;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls.Shapes;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;
using RendiGastos.Servicios.Rendiciones;
using RendiGastos.Vistas.Gastos;

namespace RendiGastos.Vistas.Rendiciones;

[QueryProperty(nameof(RendicionId), "id")]
public partial class DetalleRendicion : ContentPage
{
    private const string MensajeErrorComprobante = "No se pudo abrir el comprobante solicitado.";

    private readonly IRendicionServicio _rendicionServicio;
    private AutenticacionServicio? _authSuscrito;
    private CancellationTokenSource? _ctsPdf;
    private RendicionDetalleInfo? _detalleActual;
    private ResultadoGeneracionPdf? _ultimoPdfGenerado;
    private string? _ultimoPdfRendicionId;
    private long _ultimoPdfGeneracion;
    private string? _ultimoPdfUid;
    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private long _detalleGeneracion;
    private string? _detalleUid;
    private long _solicitudCargaId;
    private long _operacionPdfId;
    private bool _ocupado;
    private bool _navegando;
    private bool _generandoPdf;
    private bool _accionPdfEnCurso;
    private bool _seccionPdfExpandida;
    private bool _incluirDetalleProductos;
    private bool _suprimirEventoSwitchProductos;

    public string? RendicionId { get; set; }

    public DetalleRendicion(IRendicionServicio rendicionServicio)
    {
        InitializeComponent();
        _rendicionServicio = rendicionServicio ?? throw new ArgumentNullException(nameof(rendicionServicio));

        Loaded += OnDetalleRendicionLoaded;
        Unloaded += OnDetalleRendicionUnloaded;
    }

    private void OnDetalleRendicionLoaded(object? sender, EventArgs e)
    {
        SuscribirCambiosSesion();
    }

    private void OnDetalleRendicionUnloaded(object? sender, EventArgs e)
    {
        DesuscribirCambiosSesion();
        CancelarOperacionPdf();
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        CancelarOperacionPdf();
    }

    private void CancelarOperacionPdf()
    {
        Interlocked.Increment(ref _operacionPdfId);
        var anterior = Interlocked.Exchange(ref _ctsPdf, null);
        if (anterior is not null)
        {
            try { anterior.Cancel(); } catch { }
            try { anterior.Dispose(); } catch { }
        }
    }

    private void LimpiarEstadoPdf(bool contraerSeccion = true)
    {
        CancelarOperacionPdf();
        _generandoPdf = false;
        _accionPdfEnCurso = false;
        _ultimoPdfGenerado = null;
        _ultimoPdfRendicionId = null;
        _ultimoPdfGeneracion = 0;
        _ultimoPdfUid = null;

        if (contraerSeccion)
        {
            _seccionPdfExpandida = false;
            PanelContenidoPdf.IsVisible = false;
            BtnAlternarSeccionPdf.Text = "Expandir ▾";

            _suprimirEventoSwitchProductos = true;
            try
            {
                _incluirDetalleProductos = false;
                SwitchIncluirProductos.IsToggled = false;
            }
            finally
            {
                _suprimirEventoSwitchProductos = false;
            }
        }

        SwitchIncluirProductos.IsEnabled = true;
        BannerCambioConfigPdf.IsVisible = false;
        BtnGenerarPdf.IsVisible = true;
        BtnGenerarPdf.IsEnabled = true;
        BtnGenerarPdf.Opacity = 1.0;
        BtnVolverAGenerarPdf.IsEnabled = true;
        BtnVolverAGenerarPdf.Opacity = 1.0;
        PanelProcesandoPdf.IsVisible = false;
        PanelAccionesPdfGenerado.IsVisible = false;
        BannerPdfIncompleto.IsVisible = false;
        LblNombreArchivoPdf.Text = string.Empty;
        LblResumenPdfGenerado.Text = string.Empty;
        ActualizarEncabezadoSeccionPdf();
    }

    private void ActualizarEncabezadoSeccionPdf()
    {
        BtnAlternarSeccionPdf.Text = _seccionPdfExpandida ? "Contraer ▴" : "Expandir ▾";

        if (_generandoPdf)
        {
            LblSubtituloSeccionPdf.Text = "Generando informe PDF preliminar...";
            return;
        }

        if (TryObtenerPdfActualVigente(out var pdfVigente))
        {
            string tamTexto = FormatearTamanoArchivo(pdfVigente.TamanoBytes);
            string pagTexto = pdfVigente.CantidadPaginas > 0 ? $" · {pdfVigente.CantidadPaginas} pág." : string.Empty;
            string modoTexto = pdfVigente.IncluyeDetalleProductos ? "Con productos" : "Sin productos";
            LblSubtituloSeccionPdf.Text = $"PDF listo ({modoTexto}){pagTexto} · {tamTexto}";
            return;
        }

        LblSubtituloSeccionPdf.Text = "Informe administrativo de INTAI S.A.C. Disponible sin conexión.";
    }

    private static string FormatearTamanoArchivo(long tamanoBytes)
    {
        double tamKb = tamanoBytes / 1024.0;
        return tamKb >= 1024.0 ? $"{tamKb / 1024.0:N2} MB" : $"{Math.Max(1, Math.Round(tamKb)):N0} KB";
    }

    private void OnAlternarSeccionPdfClicked(object? sender, EventArgs e)
    {
        _seccionPdfExpandida = !_seccionPdfExpandida;
        PanelContenidoPdf.IsVisible = _seccionPdfExpandida;
        ActualizarEncabezadoSeccionPdf();
    }

    private void OnIncluirProductosToggled(object? sender, ToggledEventArgs e)
    {
        if (_suprimirEventoSwitchProductos)
            return;

        _incluirDetalleProductos = e.Value;

        if (_ultimoPdfGenerado is not null &&
            !RendicionPdfServicio.EsPdfVigenteParaConfiguracion(
                _ultimoPdfGenerado,
                _detalleActual?.Rendicion.Id,
                _ultimoPdfRendicionId,
                _incluirDetalleProductos))
        {
            // Invalidar de forma segura las acciones del documento anterior para evitar confusión
            // con la nueva configuración (sin eliminar archivos guardados previamente por el trabajador).
            _ultimoPdfGenerado = null;
            _ultimoPdfRendicionId = null;
            _ultimoPdfGeneracion = 0;
            _ultimoPdfUid = null;

            PanelAccionesPdfGenerado.IsVisible = false;
            BannerPdfIncompleto.IsVisible = false;
            LblNombreArchivoPdf.Text = string.Empty;
            LblResumenPdfGenerado.Text = string.Empty;
            BannerCambioConfigPdf.IsVisible = true;
            BtnGenerarPdf.IsVisible = !_generandoPdf;
            BtnGenerarPdf.IsEnabled = !_generandoPdf;
            BtnGenerarPdf.Opacity = _generandoPdf ? 0.55 : 1.0;
            ActualizarEncabezadoSeccionPdf();
        }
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

    private (long Generacion, string? Uid) ObtenerInstantaneaSesion()
    {
        var auth = ObtenerServicioAutenticacion();
        if (auth is AutenticacionServicio authConcreto)
            return authConcreto.ObtenerInstantaneaSesion();

        return (0, auth?.ObtenerUidActual());
    }

    private bool EsSesionVigente(long generacionEsperada, string? uidEsperado)
    {
        if (string.IsNullOrWhiteSpace(uidEsperado) ||
            string.Equals(uidEsperado, "usuario_local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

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
        MainThread.BeginInvokeOnMainThread(() =>
        {
            var (generacion, uid) = ObtenerInstantaneaSesion();
            if (generacion != _generacionSesionActual ||
                !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(uid))
            {
                _generacionSesionActual = generacion;
                _uidSesionActual = uid;
                LimpiarDetalleActual(mostrarNoEncontrado: false);
            }
        });
    }

    private void LimpiarDetalleActual(bool mostrarNoEncontrado, string? titulo = null, string? mensaje = null)
    {
        LimpiarEstadoPdf();
        _detalleActual = null;
        _detalleGeneracion = 0;
        _detalleUid = null;
        _ocupado = false;
        _navegando = false;

        PanelCargando.IsVisible = false;
        PanelContenido.IsVisible = false;
        CardAccionesBorrador.IsVisible = false;
        BannerHistoricoMultimoneda.IsVisible = false;
        BannerRechazadaHistorial.IsVisible = false;
        ContenedorGastosAsociados.Children.Clear();

        if (!string.IsNullOrWhiteSpace(titulo))
            LblTituloNoEncontrado.Text = titulo;
        else
            LblTituloNoEncontrado.Text = "Rendición no encontrada";

        if (!string.IsNullOrWhiteSpace(mensaje))
            LblMensajeNoEncontrado.Text = mensaje;
        else
            LblMensajeNoEncontrado.Text = "El informe solicitado no está disponible para tu sesión actual.";

        BorderNoEncontrado.IsVisible = mostrarNoEncontrado;
    }

    private static string? ExtraerIdDeUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var match = System.Text.RegularExpressions.Regex.Match(url, @"[?&]id=([^&?]+)");
        return match.Success ? Uri.UnescapeDataString(match.Groups[1].Value) : null;
    }

    private static string NormalizarMoneda(string? moneda)
    {
        var limpio = moneda?.Trim().ToUpperInvariant() ?? string.Empty;
        if (limpio == "USD" || limpio == "$" || limpio == "US$" || limpio == "DOLARES" || limpio == "DÓLARES")
            return "USD";

        return "PEN";
    }

    private static string SimboloMoneda(string moneda) =>
        string.Equals(moneda, "USD", StringComparison.OrdinalIgnoreCase) ? "$" : "S/";

    private static string EtiquetaEstadoVisible(string? estado)
    {
        if (string.Equals(estado, "Enviada", StringComparison.OrdinalIgnoreCase))
            return "Pendiente de envío";
        if (string.Equals(estado, "Aprobada", StringComparison.OrdinalIgnoreCase))
            return "Aprobada";
        if (string.Equals(estado, "Rechazada", StringComparison.OrdinalIgnoreCase))
            return "Rechazada";
        return "Borrador";
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        SuscribirCambiosSesion();
        _navegando = false;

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

        var id = RendicionId;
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

    private async Task CargarDetalleAsync(string id, long generacion, string uid, long solicitudId)
    {
        PanelCargando.IsVisible = true;
        PanelContenido.IsVisible = false;
        BorderNoEncontrado.IsVisible = false;

        try
        {
            var detalle = await _rendicionServicio.ObtenerDetalleRendicionAsync(id);
            if (!EsCargaVigente(generacion, uid, solicitudId))
                return;

            if (detalle is null || !string.Equals(detalle.Rendicion.UsuarioId, uid, StringComparison.Ordinal))
            {
                LimpiarDetalleActual(mostrarNoEncontrado: true);
                return;
            }

            _detalleActual = detalle;
            _detalleGeneracion = generacion;
            _detalleUid = uid;

            RenderizarDetalle(detalle);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DETALLERENDICION] Error cargando detalle: {ex.Message}");
            if (EsCargaVigente(generacion, uid, solicitudId))
            {
                LimpiarDetalleActual(
                    mostrarNoEncontrado: true,
                    titulo: "No se pudo cargar la rendición",
                    mensaje: "Ocurrió un problema al consultar el informe. Vuelve a intentarlo.");
            }
        }
    }

    private void RenderizarDetalle(RendicionDetalleInfo detalle)
    {
        var rendicion = detalle.Rendicion;
        var estado = rendicion.Estado ?? "Borrador";
        string codigoCorto = rendicion.Id.Length > 8
            ? rendicion.Id[..8].ToUpperInvariant()
            : rendicion.Id.ToUpperInvariant();

        LblCodigoRendicion.Text = $"Código: RND-{codigoCorto}";
        LblTitulo.Text = rendicion.Titulo;
        LblDescripcion.Text = string.IsNullOrWhiteSpace(rendicion.Descripcion)
            ? "Sin descripción adicional"
            : rendicion.Descripcion;

        LblFechaCreacion.Text = rendicion.FechaCreacion.ToString("dd/MM/yyyy HH:mm");
        if (rendicion.FechaEnvio.HasValue)
        {
            LblTituloFechaEnvio.IsVisible = true;
            LblFechaEnvio.IsVisible = true;
            LblFechaEnvio.Text = rendicion.FechaEnvio.Value.ToString("dd/MM/yyyy HH:mm");
        }
        else
        {
            LblTituloFechaEnvio.IsVisible = false;
            LblFechaEnvio.IsVisible = false;
        }

        // Estado visual de solo lectura
        LblEstado.Text = EtiquetaEstadoVisible(estado);
        AplicarEstiloEstado(estado);

        // Visualización dinámica de moneda (nunca mostrar segunda moneda en 0.00;
        // solo separar PEN y USD si el registro histórico ya mezcla ambas monedas)
        if (detalle.EsMultimonedaHistorico)
        {
            LblEtiquetaTotal.Text = "SUBTOTALES HISTÓRICOS POR MONEDA";
            LblTotalPrincipal.Text = $"PEN: S/ {detalle.TotalPen:N2}";
            LblTotalSecundarioHistorico.Text = $"USD: $ {detalle.TotalUsd:N2}";
            LblTotalSecundarioHistorico.IsVisible = true;
            LblMoneda.Text = "PEN / USD (histórico)";
            BannerHistoricoMultimoneda.IsVisible = true;
        }
        else
        {
            string monedaReal = detalle.TieneGastosUsd
                ? "USD"
                : (detalle.TieneGastosPen ? "PEN" : NormalizarMoneda(rendicion.Moneda));
            string simbolo = SimboloMoneda(monedaReal);
            decimal totalMostrar = monedaReal == "USD"
                ? (detalle.TieneGastosUsd ? detalle.TotalUsd : rendicion.Total)
                : (detalle.TieneGastosPen ? detalle.TotalPen : rendicion.Total);

            LblEtiquetaTotal.Text = monedaReal == "USD" ? "TOTAL EN DÓLARES (USD)" : "TOTAL EN SOLES (PEN)";
            LblTotalPrincipal.Text = $"{simbolo} {totalMostrar:N2}";
            LblTotalSecundarioHistorico.IsVisible = false;
            LblMoneda.Text = monedaReal == "USD" ? "USD · Dólares" : "PEN · Soles";
            BannerHistoricoMultimoneda.IsVisible = false;
        }

        int cantidad = detalle.Gastos.Count > 0 ? detalle.Gastos.Count : rendicion.CantidadGastos;
        LblCantidadGastos.Text = $"{cantidad} comprobante{(cantidad == 1 ? string.Empty : "s")}";
        LblContadorGastosLista.Text = $"{detalle.Gastos.Count}";

        // Información de revisión administrativa (honesta, sin simular recepción web)
        bool esBorrador = string.Equals(estado, "Borrador", StringComparison.OrdinalIgnoreCase);
        bool esEnviada = string.Equals(estado, "Enviada", StringComparison.OrdinalIgnoreCase);
        bool esAprobada = string.Equals(estado, "Aprobada", StringComparison.OrdinalIgnoreCase);
        bool esRechazada = string.Equals(estado, "Rechazada", StringComparison.OrdinalIgnoreCase);

        if (esBorrador)
        {
            LblDetalleEstadoRevision.Text = "Informe en borrador local. Puedes editar su contenido, ajustar comprobantes o prepararlo para envío.";
        }
        else if (esEnviada)
        {
            LblDetalleEstadoRevision.Text = "Pendiente de envío. La rendición fue cerrada localmente y aún no ha sido transmitida ni recibida por administración. La comunicación estará disponible cuando se implemente la plataforma administrativa.";
        }
        else if (esAprobada)
        {
            LblDetalleEstadoRevision.Text = "Estado local registrado: Aprobada (solo lectura). El documento definitivo requiere validación administrativa verificable.";
        }
        else if (esRechazada)
        {
            LblDetalleEstadoRevision.Text = "Rendición rechazada en registro histórico. Modo de solo lectura.";
        }
        else
        {
            LblDetalleEstadoRevision.Text = $"Estado actual: {estado}.";
        }

        BannerRechazadaHistorial.IsVisible = esRechazada;
        CardAccionesBorrador.IsVisible = esBorrador;

        if (!string.Equals(_ultimoPdfRendicionId, rendicion.Id, StringComparison.Ordinal) ||
            _ultimoPdfGeneracion != _detalleGeneracion ||
            !string.Equals(_ultimoPdfUid, _detalleUid, StringComparison.Ordinal))
        {
            LimpiarEstadoPdf();
        }

        RenderizarGastosAsociados(detalle.Gastos);

        PanelCargando.IsVisible = false;
        BorderNoEncontrado.IsVisible = false;
        PanelContenido.IsVisible = true;
    }

    private void AplicarEstiloEstado(string estado)
    {
        if (string.Equals(estado, "Aprobada", StringComparison.OrdinalIgnoreCase))
        {
            BorderEstado.BackgroundColor = Color.FromArgb("#E8F8F0");
            BorderEstado.Stroke = Color.FromArgb("#2DBD73");
            LblEstado.TextColor = Color.FromArgb("#1E8E53");
        }
        else if (string.Equals(estado, "Rechazada", StringComparison.OrdinalIgnoreCase))
        {
            BorderEstado.BackgroundColor = Color.FromArgb("#FEE2E2");
            BorderEstado.Stroke = Color.FromArgb("#EF4444");
            LblEstado.TextColor = Color.FromArgb("#991B1B");
        }
        else if (string.Equals(estado, "Enviada", StringComparison.OrdinalIgnoreCase))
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

    private void RenderizarGastosAsociados(List<Gasto> gastos)
    {
        ContenedorGastosAsociados.Children.Clear();

        if (gastos.Count == 0)
        {
            ContenedorGastosAsociados.Children.Add(new Label
            {
                Text = "Esta rendición aún no tiene gastos asociados.",
                FontSize = 12.5,
                TextColor = Color.FromArgb("#5C768D"),
                HorizontalTextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, 8)
            });
            return;
        }

        var almacenamiento = ObtenerAlmacenamientoComprobantes();

        foreach (var gasto in gastos)
        {
            string monedaGasto = NormalizarMoneda(gasto.Moneda);
            string simbolo = SimboloMoneda(monedaGasto);
            string categoria = gasto.Categoria?.Nombre ?? "Servicios y Otros";

            string infoComp = !string.IsNullOrWhiteSpace(gasto.Comprobante?.TipoComprobante)
                ? gasto.Comprobante.TipoComprobante
                : "Sin tipo registrado";
            if (!string.IsNullOrWhiteSpace(gasto.Comprobante?.SerieNumero))
            {
                infoComp = $"{infoComp} · {gasto.Comprobante.SerieNumero}";
            }

            var evaluacionImagen = VisorComprobanteSeguridad.EvaluarAccesoComprobante(
                gasto,
                _detalleUid,
                gasto.Comprobante?.Id,
                almacenamiento);

            bool mostrarBotonComprobante =
                evaluacionImagen.Estado == EstadoAccesoComprobante.Autorizado ||
                evaluacionImagen.Estado == EstadoAccesoComprobante.ArchivoInexistente ||
                evaluacionImagen.Estado == EstadoAccesoComprobante.ArchivoDanado;

            string etiquetaImagen = evaluacionImagen.Estado switch
            {
                EstadoAccesoComprobante.Autorizado => $"{infoComp} · Imagen disponible",
                EstadoAccesoComprobante.ArchivoInexistente => $"{infoComp} · Imagen no disponible",
                EstadoAccesoComprobante.ArchivoDanado => $"{infoComp} · Imagen dañada",
                _ => $"{infoComp} · Sin imagen"
            };

            string colorEtiquetaImagen = evaluacionImagen.Estado == EstadoAccesoComprobante.Autorizado
                ? "#124B63"
                : "#7E93A1";

            var card = new Border
            {
                BackgroundColor = Color.FromArgb("#F8FBFD"),
                Stroke = Color.FromArgb("#D7E7EE"),
                StrokeThickness = 1,
                StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(14) },
                Padding = new Thickness(12, 10)
            };

            var stack = new VerticalStackLayout { Spacing = 6 };

            var filaSuperior = new Grid
            {
                ColumnDefinitions = new ColumnDefinitionCollection
                {
                    new ColumnDefinition { Width = GridLength.Star },
                    new ColumnDefinition { Width = GridLength.Auto }
                },
                ColumnSpacing = 8
            };

            var lblConcepto = new Label
            {
                Text = gasto.Descripcion,
                FontSize = 14,
                FontAttributes = FontAttributes.Bold,
                TextColor = Color.FromArgb("#124B63"),
                LineBreakMode = LineBreakMode.TailTruncation
            };
            Grid.SetColumn(lblConcepto, 0);

            var lblImporte = new Label
            {
                Text = $"{simbolo} {gasto.Monto:N2}",
                FontSize = 14.5,
                FontAttributes = FontAttributes.Bold,
                TextColor = Color.FromArgb("#1686A3"),
                VerticalOptions = LayoutOptions.Center
            };
            Grid.SetColumn(lblImporte, 1);

            filaSuperior.Children.Add(lblConcepto);
            filaSuperior.Children.Add(lblImporte);
            stack.Children.Add(filaSuperior);

            stack.Children.Add(new Label
            {
                Text = $"{gasto.Fecha:dd/MM/yyyy} · {categoria} · {monedaGasto}",
                FontSize = 11.5,
                TextColor = Color.FromArgb("#5C768D")
            });

            var filaComprobante = new Grid
            {
                ColumnDefinitions = new ColumnDefinitionCollection
                {
                    new ColumnDefinition { Width = GridLength.Star },
                    new ColumnDefinition { Width = GridLength.Auto }
                },
                ColumnSpacing = 8
            };

            var lblComp = new Label
            {
                Text = etiquetaImagen,
                FontSize = 11,
                TextColor = Color.FromArgb(colorEtiquetaImagen),
                VerticalOptions = LayoutOptions.Center,
                LineBreakMode = LineBreakMode.TailTruncation
            };
            Grid.SetColumn(lblComp, 0);
            filaComprobante.Children.Add(lblComp);

            var accionesFila = new HorizontalStackLayout
            {
                Spacing = 6,
                VerticalOptions = LayoutOptions.Center
            };

            string gastoIdCapturado = gasto.Id;
            string? comprobanteIdCapturado = !string.IsNullOrWhiteSpace(gasto.Comprobante?.Id)
                ? gasto.Comprobante.Id
                : gasto.ComprobanteId;

            if (mostrarBotonComprobante)
            {
                var btnImg = new Button
                {
                    Text = "Ver comprobante",
                    BackgroundColor = Color.FromArgb("#EAF5FB"),
                    TextColor = Color.FromArgb("#124B63"),
                    BorderColor = Color.FromArgb("#1686A3"),
                    BorderWidth = 1,
                    FontSize = 11,
                    FontAttributes = FontAttributes.Bold,
                    HeightRequest = 30,
                    CornerRadius = 8,
                    Padding = new Thickness(8, 0)
                };
                btnImg.Clicked += async (_, _) => await AbrirVisorComprobanteAsync(gastoIdCapturado, comprobanteIdCapturado);
                accionesFila.Children.Add(btnImg);
            }

            var btnDetalle = new Button
            {
                Text = "Detalle ›",
                BackgroundColor = Color.FromArgb("#124B63"),
                TextColor = Color.FromArgb("#FFFFFF"),
                BorderColor = Colors.Transparent,
                BorderWidth = 0,
                FontSize = 11,
                FontAttributes = FontAttributes.Bold,
                HeightRequest = 30,
                CornerRadius = 8,
                Padding = new Thickness(10, 0)
            };
            btnDetalle.Clicked += async (_, _) => await AbrirDetalleGastoAsync(gastoIdCapturado);
            accionesFila.Children.Add(btnDetalle);

            Grid.SetColumn(accionesFila, 1);
            filaComprobante.Children.Add(accionesFila);
            stack.Children.Add(filaComprobante);

            var tap = new TapGestureRecognizer();
            tap.Tapped += async (_, _) => await AbrirDetalleGastoAsync(gastoIdCapturado);
            card.GestureRecognizers.Add(tap);

            card.Content = stack;
            ContenedorGastosAsociados.Children.Add(card);
        }
    }

    private AlmacenamientoComprobantesServicio ObtenerAlmacenamientoComprobantes()
    {
        return Handler?.MauiContext?.Services.GetService<AlmacenamientoComprobantesServicio>()
               ?? IPlatformApplication.Current?.Services?.GetService<AlmacenamientoComprobantesServicio>()
               ?? new AlmacenamientoComprobantesServicio();
    }

    private IRendicionPdfServicio? ObtenerServicioPdf()
    {
        return Handler?.MauiContext?.Services.GetService<IRendicionPdfServicio>()
               ?? IPlatformApplication.Current?.Services?.GetService<IRendicionPdfServicio>();
    }

    private async void OnGenerarPdfClicked(object? sender, EventArgs e)
    {
        if (_generandoPdf || _accionPdfEnCurso || _ocupado || _navegando)
            return;

        var detalle = _detalleActual;
        var generacion = _detalleGeneracion;
        var uid = _detalleUid;
        if (detalle is null ||
            string.IsNullOrWhiteSpace(detalle.Rendicion.Id) ||
            !EsSesionVigente(generacion, uid) ||
            !string.Equals(detalle.Rendicion.UsuarioId, uid, StringComparison.Ordinal))
        {
            return;
        }

        var servicioPdf = ObtenerServicioPdf();
        if (servicioPdf is null)
        {
            await DisplayAlertAsync("Informe PDF", "El servicio de generación de PDF no está disponible.", "Aceptar");
            return;
        }

        CancelarOperacionPdf();
        long opId = Volatile.Read(ref _operacionPdfId);
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _ctsPdf, cts);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            try { prev.Dispose(); } catch { }
        }

        _generandoPdf = true;
        if (!_seccionPdfExpandida)
        {
            _seccionPdfExpandida = true;
            PanelContenidoPdf.IsVisible = true;
        }
        bool incluirProductosSnapshot = _incluirDetalleProductos;
        SwitchIncluirProductos.IsEnabled = false;
        BannerCambioConfigPdf.IsVisible = false;
        BtnGenerarPdf.IsEnabled = false;
        BtnGenerarPdf.Opacity = 0.55;
        BtnGenerarPdf.IsVisible = false;
        BtnVolverAGenerarPdf.IsEnabled = false;
        BtnVolverAGenerarPdf.Opacity = 0.55;
        PanelProcesandoPdf.IsVisible = true;
        PanelAccionesPdfGenerado.IsVisible = false;
        BannerPdfIncompleto.IsVisible = false;
        ActualizarEncabezadoSeccionPdf();

        try
        {
            var opciones = new OpcionesGeneracionPdf(IncluirDetalleProductos: incluirProductosSnapshot);
            var resultado = await servicioPdf.GenerarPdfRendicionAsync(
                detalle.Rendicion.Id,
                generacion,
                uid,
                cts.Token,
                opciones);

            if (opId != Volatile.Read(ref _operacionPdfId) ||
                !EsSesionVigente(generacion, uid) ||
                !ReferenceEquals(_detalleActual, detalle))
            {
                return;
            }

            if (resultado.Cancelado)
            {
                return;
            }

            if (!resultado.Exito || string.IsNullOrWhiteSpace(resultado.RutaArchivoPdf))
            {
                await DisplayAlertAsync(
                    "No se pudo generar el PDF",
                    resultado.MensajeError ?? "No se pudo generar el informe PDF de la rendición.",
                    "Aceptar");
                return;
            }

            _ultimoPdfGenerado = resultado;
            _ultimoPdfRendicionId = detalle.Rendicion.Id;
            _ultimoPdfGeneracion = generacion;
            _ultimoPdfUid = uid;

            string tamTexto = FormatearTamanoArchivo(resultado.TamanoBytes);
            string nombreArchivo = string.IsNullOrWhiteSpace(resultado.NombreArchivoSugerido)
                ? "Informe_preliminar.pdf"
                : resultado.NombreArchivoSugerido;
            string pagTexto = resultado.CantidadPaginas > 0
                ? $"{resultado.CantidadPaginas} pág. · "
                : string.Empty;
            string modoProductos = resultado.IncluyeDetalleProductos ? "Con detalle de productos" : "Sin detalle de productos";

            LblNombreArchivoPdf.Text = nombreArchivo;
            LblResumenPdfGenerado.Text =
                $"{pagTexto}{tamTexto} · {modoProductos}";
            BannerCambioConfigPdf.IsVisible = false;
            BannerPdfIncompleto.IsVisible = resultado.TieneDocumentacionIncompleta;
            PanelAccionesPdfGenerado.IsVisible = true;
            ActualizarEncabezadoSeccionPdf();

            if (resultado.TieneDocumentacionIncompleta)
            {
                await DisplayAlertAsync(
                    "PDF generado con documentación incompleta",
                    $"El informe PDF se generó correctamente, pero {resultado.AnexosIncompletos} comprobante(s) no tienen imagen disponible o presentan archivos dañados.",
                    "Aceptar");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DETALLERENDICION-PDF] Error controlado ({ex.GetType().Name}).");
            if (opId == Volatile.Read(ref _operacionPdfId) && EsSesionVigente(generacion, uid))
            {
                await DisplayAlertAsync("Informe PDF", "No se pudo generar el informe PDF. Intenta nuevamente.", "Aceptar");
            }
        }
        finally
        {
            var actual = Interlocked.CompareExchange(ref _ctsPdf, null, cts);
            if (ReferenceEquals(actual, cts))
            {
                try { cts.Dispose(); } catch { }
            }

            if (opId == Volatile.Read(ref _operacionPdfId))
            {
                _generandoPdf = false;
                SwitchIncluirProductos.IsEnabled = true;
                PanelProcesandoPdf.IsVisible = false;
                BtnGenerarPdf.IsEnabled = true;
                BtnGenerarPdf.Opacity = 1.0;
                BtnVolverAGenerarPdf.IsEnabled = true;
                BtnVolverAGenerarPdf.Opacity = 1.0;

                bool tienePdfPrevioVigente = TryObtenerPdfActualVigente(out var pdfVigente);
                BtnGenerarPdf.IsVisible = !tienePdfPrevioVigente;
                PanelAccionesPdfGenerado.IsVisible = tienePdfPrevioVigente;
                BannerPdfIncompleto.IsVisible = tienePdfPrevioVigente && pdfVigente.TieneDocumentacionIncompleta;
                ActualizarEncabezadoSeccionPdf();
            }
        }
    }

    private void OnCancelarPdfClicked(object? sender, EventArgs e)
    {
        CancelarOperacionPdf();
        _generandoPdf = false;
        SwitchIncluirProductos.IsEnabled = true;
        PanelProcesandoPdf.IsVisible = false;
        BtnGenerarPdf.IsEnabled = true;
        BtnGenerarPdf.Opacity = 1.0;
        BtnVolverAGenerarPdf.IsEnabled = true;
        BtnVolverAGenerarPdf.Opacity = 1.0;

        bool tienePdfPrevioVigente = TryObtenerPdfActualVigente(out var pdfVigente);
        BtnGenerarPdf.IsVisible = !tienePdfPrevioVigente;
        PanelAccionesPdfGenerado.IsVisible = tienePdfPrevioVigente;
        BannerPdfIncompleto.IsVisible = tienePdfPrevioVigente && pdfVigente.TieneDocumentacionIncompleta;
        ActualizarEncabezadoSeccionPdf();
    }

    private bool TryObtenerPdfActualVigente(out ResultadoGeneracionPdf pdf)
    {
        pdf = null!;
        if (_ultimoPdfGenerado is null)
            return false;

        if (_detalleActual is null || !EsSesionVigente(_ultimoPdfGeneracion, _ultimoPdfUid))
        {
            LimpiarEstadoPdf();
            return false;
        }

        if (!RendicionPdfServicio.EsPdfVigenteParaConfiguracion(
                _ultimoPdfGenerado,
                _detalleActual.Rendicion.Id,
                _ultimoPdfRendicionId,
                _incluirDetalleProductos))
        {
            return false;
        }

        pdf = _ultimoPdfGenerado;
        return true;
    }

    private async void OnAbrirPdfClicked(object? sender, EventArgs e)
    {
        if (_generandoPdf || _accionPdfEnCurso || _ocupado || _navegando)
            return;
        if (!TryObtenerPdfActualVigente(out var pdf))
            return;

        var servicioPdf = ObtenerServicioPdf();
        if (servicioPdf is null)
            return;

        _accionPdfEnCurso = true;
        try
        {
            var res = await servicioPdf.AbrirPdfAsync(pdf.RutaArchivoPdf!, pdf.NombreArchivoSugerido);
            if (!res.Exito && !res.Cancelado && EsSesionVigente(_detalleGeneracion, _detalleUid))
            {
                await DisplayAlertAsync("Abrir PDF", res.Mensaje ?? "No se pudo abrir el PDF.", "Aceptar");
            }
        }
        finally
        {
            _accionPdfEnCurso = false;
        }
    }

    private async void OnGuardarPdfClicked(object? sender, EventArgs e)
    {
        if (_generandoPdf || _accionPdfEnCurso || _ocupado || _navegando)
            return;
        if (!TryObtenerPdfActualVigente(out var pdf))
            return;

        var servicioPdf = ObtenerServicioPdf();
        if (servicioPdf is null)
            return;

        _accionPdfEnCurso = true;
        try
        {
            var res = await servicioPdf.GuardarPdfAsync(
                pdf.RutaArchivoPdf!,
                pdf.NombreArchivoSugerido ?? "Rendicion.pdf");

            if (res.Cancelado || !EsSesionVigente(_detalleGeneracion, _detalleUid))
                return;

            await DisplayAlertAsync(
                res.Exito ? "PDF guardado" : "Guardar PDF",
                res.Mensaje ?? (res.Exito ? "PDF guardado correctamente." : "No se pudo guardar el PDF."),
                "Aceptar");
        }
        finally
        {
            _accionPdfEnCurso = false;
        }
    }

    private async void OnCompartirPdfClicked(object? sender, EventArgs e)
    {
        if (_generandoPdf || _accionPdfEnCurso || _ocupado || _navegando)
            return;
        if (!TryObtenerPdfActualVigente(out var pdf))
            return;

        var servicioPdf = ObtenerServicioPdf();
        if (servicioPdf is null)
            return;

        _accionPdfEnCurso = true;
        try
        {
            var res = await servicioPdf.CompartirPdfAsync(pdf.RutaArchivoPdf!, pdf.NombreArchivoSugerido);
            if (!res.Exito && !res.Cancelado && EsSesionVigente(_detalleGeneracion, _detalleUid))
            {
                await DisplayAlertAsync("Compartir PDF", res.Mensaje ?? "No se pudo compartir el PDF.", "Aceptar");
            }
        }
        finally
        {
            _accionPdfEnCurso = false;
        }
    }

    private async Task AbrirVisorComprobanteAsync(string gastoId, string? comprobanteId)
    {
        if (_ocupado || _navegando || string.IsNullOrWhiteSpace(gastoId) || Shell.Current is null)
            return;

        // 1. Instantánea vigente de sesión (UID + generación)
        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid) ||
            generacion != _detalleGeneracion ||
            !string.Equals(uid, _detalleUid, StringComparison.Ordinal))
        {
            return;
        }

        // 2. Verificar que _detalleActual pertenezca al usuario activo
        var detalle = _detalleActual;
        if (detalle is null ||
            !string.Equals(detalle.Rendicion.UsuarioId, uid, StringComparison.Ordinal))
        {
            return;
        }

        // 3. Localizar el gasto dentro de la rendición actual y validar pertenencia
        var gasto = detalle.Gastos.FirstOrDefault(g =>
            string.Equals(g.Id, gastoId, StringComparison.Ordinal) &&
            string.Equals(g.UsuarioId, uid, StringComparison.Ordinal) &&
            string.Equals(g.RendicionId, detalle.Rendicion.Id, StringComparison.Ordinal));

        if (gasto is null)
        {
            await DisplayAlertAsync("Comprobante", MensajeErrorComprobante, "Aceptar");
            return;
        }

        // 4. Verificar relación concreta gasto -> comprobante (sin pasar nunca rutas físicas en la navegación)
        var comprobante = gasto.Comprobante;
        bool comprobanteValido = comprobante is not null &&
            (string.IsNullOrWhiteSpace(gasto.ComprobanteId) ||
             string.Equals(gasto.ComprobanteId, comprobante.Id, StringComparison.Ordinal)) &&
            (string.IsNullOrWhiteSpace(comprobanteId) ||
             string.Equals(comprobanteId, comprobante.Id, StringComparison.Ordinal));

        if (!comprobanteValido || string.IsNullOrWhiteSpace(comprobante!.ImagenRuta))
        {
            await DisplayAlertAsync("Comprobante", "Este gasto no tiene una imagen de comprobante asociada.", "Aceptar");
            return;
        }

        string compIdEfectivo = !string.IsNullOrWhiteSpace(comprobante.Id)
            ? comprobante.Id
            : (gasto.ComprobanteId ?? string.Empty);

        _navegando = true;
        try
        {
            string destino = string.IsNullOrWhiteSpace(compIdEfectivo)
                ? $"{VisorComprobante.RutaNavegacion}?gastoId={Uri.EscapeDataString(gasto.Id)}"
                : $"{VisorComprobante.RutaNavegacion}?gastoId={Uri.EscapeDataString(gasto.Id)}&comprobanteId={Uri.EscapeDataString(compIdEfectivo)}";

            await Shell.Current.GoToAsync(destino, animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DETALLERENDICION] Error abriendo visor ({ex.GetType().Name}).");
            if (EsSesionVigente(generacion, uid))
            {
                await DisplayAlertAsync("Comprobante", MensajeErrorComprobante, "Aceptar");
            }
        }
        finally
        {
            _navegando = false;
        }
    }

    private async Task AbrirDetalleGastoAsync(string gastoId)
    {
        if (_navegando || _ocupado || string.IsNullOrWhiteSpace(gastoId))
            return;

        var detalle = _detalleActual;
        if (detalle is null || !EsSesionVigente(_detalleGeneracion, _detalleUid))
            return;

        bool perteneceARendicion = detalle.Gastos.Any(g =>
            string.Equals(g.Id, gastoId, StringComparison.Ordinal) &&
            string.Equals(g.UsuarioId, _detalleUid, StringComparison.Ordinal));
        if (!perteneceARendicion)
            return;

        _navegando = true;
        try
        {
            if (Shell.Current is not null)
            {
                await Shell.Current.GoToAsync($"{Rutas.DetalleGasto}?id={Uri.EscapeDataString(gastoId)}", animate: false);
            }
        }
        finally
        {
            _navegando = false;
        }
    }

    private async void OnEditarBorradorClicked(object? sender, EventArgs e)
    {
        if (_navegando || _ocupado)
            return;

        var detalle = _detalleActual;
        if (detalle is null ||
            !EsSesionVigente(_detalleGeneracion, _detalleUid) ||
            !string.Equals(detalle.Rendicion.Estado, "Borrador", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _navegando = true;
        try
        {
            if (Shell.Current is not null)
            {
                await Shell.Current.GoToAsync($"{Rutas.CrearRendicion}?id={Uri.EscapeDataString(detalle.Rendicion.Id)}", animate: false);
            }
        }
        finally
        {
            _navegando = false;
        }
    }

    private async void OnPrepararEnvioClicked(object? sender, EventArgs e)
    {
        if (_ocupado || _navegando)
            return;

        var detalle = _detalleActual;
        var generacion = _detalleGeneracion;
        var uid = _detalleUid;

        if (detalle is null ||
            !EsSesionVigente(generacion, uid) ||
            !string.Equals(detalle.Rendicion.Estado, "Borrador", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (detalle.Gastos.Count == 0)
        {
            await DisplayAlertAsync("Preparar para envío", "Agrega al menos un gasto antes de preparar la rendición para envío.", "Aceptar");
            return;
        }

        if (detalle.EsMultimonedaHistorico)
        {
            await DisplayAlertAsync("Monedas mezcladas", "Este borrador contiene gastos en PEN y USD. Edítalo para conservar una sola moneda antes de prepararlo para envío.", "Aceptar");
            return;
        }

        _ocupado = true;
        try
        {
            bool confirmar = await DisplayAlertAsync(
                "Preparar para envío",
                "La rendición quedará preparada y pendiente de envío. La comunicación con administración estará disponible cuando se implemente la plataforma administrativa.",
                "Confirmar",
                "Cancelar");

            if (!confirmar)
                return;

            if (!EsSesionVigente(generacion, uid) || !ReferenceEquals(_detalleActual, detalle))
                return;

            var rendicion = detalle.Rendicion;
            rendicion.Estado = "Enviada";
            rendicion.FechaEnvio = DateTime.Now;
            rendicion.GastosIds = detalle.Gastos.Select(g => g.Id).ToList();

            bool guardado = _rendicionServicio is RendicionServicio servicioConcreto
                ? await servicioConcreto.GuardarRendicionSiSesionVigenteAsync(rendicion, generacion, uid)
                : await _rendicionServicio.GuardarRendicionAsync(rendicion);

            if (!EsSesionVigente(generacion, uid))
                return;

            if (guardado)
            {
                await DisplayAlertAsync(
                    "Rendición preparada",
                    "La rendición quedó cerrada localmente en estado Pendiente de envío.",
                    "Aceptar");

                if (EsSesionVigente(generacion, uid))
                {
                    await CargarDetalleAsync(rendicion.Id, generacion, uid!, Interlocked.Increment(ref _solicitudCargaId));
                }
            }
            else
            {
                rendicion.Estado = "Borrador";
                rendicion.FechaEnvio = null;
                await DisplayAlertAsync(
                    "No se pudo preparar",
                    _rendicionServicio.UltimoError ?? "No se pudo actualizar el estado de la rendición.",
                    "Aceptar");
            }
        }
        finally
        {
            _ocupado = false;
        }
    }

    private async void OnEliminarBorradorClicked(object? sender, EventArgs e)
    {
        if (_ocupado || _navegando)
            return;

        var detalle = _detalleActual;
        var generacion = _detalleGeneracion;
        var uid = _detalleUid;

        if (detalle is null ||
            string.IsNullOrWhiteSpace(detalle.Rendicion.Id) ||
            !EsSesionVigente(generacion, uid) ||
            !string.Equals(detalle.Rendicion.Estado, "Borrador", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ocupado = true;
        try
        {
            bool confirmar = await DisplayAlertAsync(
                "Eliminar borrador",
                $"¿Deseas eliminar el borrador \"{detalle.Rendicion.Titulo}\"? Los gastos asociados volverán a estado Pendiente.",
                "Sí, eliminar",
                "Cancelar");

            if (!confirmar)
                return;

            if (!EsSesionVigente(generacion, uid) || !ReferenceEquals(_detalleActual, detalle))
                return;

            bool eliminado = _rendicionServicio is RendicionServicio servicioConcreto
                ? await servicioConcreto.EliminarRendicionSiSesionVigenteAsync(detalle.Rendicion.Id, generacion, uid)
                : await _rendicionServicio.EliminarRendicionAsync(detalle.Rendicion.Id);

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
                await DisplayAlertAsync(
                    "Error",
                    _rendicionServicio.UltimoError ?? "No se pudo eliminar el borrador.",
                    "Aceptar");
            }
        }
        finally
        {
            _ocupado = false;
        }
    }

    private async void OnVolverClicked(object? sender, EventArgs e)
    {
        if (_navegando)
            return;

        _navegando = true;
        try
        {
            if (Shell.Current is not null)
            {
                await Shell.Current.GoToAsync("..", animate: false);
            }
        }
        finally
        {
            _navegando = false;
        }
    }
}
