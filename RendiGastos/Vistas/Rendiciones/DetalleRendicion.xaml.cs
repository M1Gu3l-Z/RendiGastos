using System.Threading;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls.Shapes;
using Microsoft.Maui.Storage;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Rendiciones;
using Path = System.IO.Path;
#if WINDOWS
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
#endif

namespace RendiGastos.Vistas.Rendiciones;

[QueryProperty(nameof(RendicionId), "id")]
public partial class DetalleRendicion : ContentPage
{
    private const long TamanoMaximoComprobanteBytes = 16L * 1024L * 1024L;
    private const int TamanoMinimoComprobanteBytes = 12;
    private const string MensajeErrorComprobante = "No se pudo visualizar el comprobante.";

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

    private static readonly string[] SubdirectoriosAppDataPermitidos =
    [
        "comprobantes",
        "scanit_captures",
        "scanit_preprocessed"
    ];

    private readonly IRendicionServicio _rendicionServicio;
    private AutenticacionServicio? _authSuscrito;
    private RendicionDetalleInfo? _detalleActual;
    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private long _detalleGeneracion;
    private string? _detalleUid;
    private long _solicitudCargaId;
    private long _solicitudComprobanteId;
    private bool _ocupado;
    private bool _navegando;
    private bool _cargandoComprobante;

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
        Interlocked.Increment(ref _solicitudComprobanteId);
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
        Interlocked.Increment(ref _solicitudComprobanteId);
        _detalleActual = null;
        _detalleGeneracion = 0;
        _detalleUid = null;
        _ocupado = false;
        _navegando = false;
        _cargandoComprobante = false;

        OverlayComprobante.IsVisible = false;
        ImgComprobanteOverlay.Source = null;
        LblTituloComprobanteOverlay.Text = "Comprobante";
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
        Interlocked.Increment(ref _solicitudComprobanteId);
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
            LblDetalleEstadoRevision.Text = "Rendición aprobada. Registro histórico en modo de solo lectura.";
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

            bool tieneImagenDisponible = TryResolverRutaComprobantePermitida(gasto.Comprobante?.ImagenRuta, out _);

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
                Text = tieneImagenDisponible ? $"{infoComp} · Imagen disponible" : $"{infoComp} · Sin imagen local",
                FontSize = 11,
                TextColor = Color.FromArgb(tieneImagenDisponible ? "#124B63" : "#7E93A1"),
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

            if (tieneImagenDisponible)
            {
                var btnImg = new Button
                {
                    Text = "Ver imagen",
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
                btnImg.Clicked += async (_, _) => await MostrarImagenComprobanteAsync(gastoIdCapturado, comprobanteIdCapturado);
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

    private static IReadOnlyList<string> ObtenerDirectoriosComprobantesPermitidos()
    {
        var directorios = new List<string>(SubdirectoriosCachePermitidos.Length + SubdirectoriosAppDataPermitidos.Length);

        try
        {
            var cacheDir = FileSystem.CacheDirectory;
            if (!string.IsNullOrWhiteSpace(cacheDir))
            {
                foreach (var sub in SubdirectoriosCachePermitidos)
                {
                    directorios.Add(Path.Combine(cacheDir, sub));
                }
            }
        }
        catch
        {
            // Ignorar si la plataforma no expone CacheDirectory en este contexto.
        }

        try
        {
            var appDataDir = FileSystem.AppDataDirectory;
            if (!string.IsNullOrWhiteSpace(appDataDir))
            {
                foreach (var sub in SubdirectoriosAppDataPermitidos)
                {
                    directorios.Add(Path.Combine(appDataDir, sub));
                }
            }
        }
        catch
        {
            // Ignorar si la plataforma no expone AppDataDirectory en este contexto.
        }

        return directorios;
    }

    private static bool TryResolverRutaComprobantePermitida(string? rutaCruda, out string rutaCanonizada)
    {
        return TryResolverRutaComprobantePermitida(rutaCruda, ObtenerDirectoriosComprobantesPermitidos(), out rutaCanonizada);
    }

    private static bool TryResolverRutaComprobantePermitida(
        string? rutaCruda,
        IReadOnlyList<string> directoriosAutorizados,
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

        // En Windows rechazar Alternate Data Streams (':' fuera de la unidad C:) y puntos/espacios finales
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

            if (!VerificarSinRedireccionEnComponentes(dirCanonico, candidatoCanonico))
                return false;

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

    private static bool TieneFirmaImagenValida(byte[] bytes)
    {
        if (bytes is null || bytes.Length < TamanoMinimoComprobanteBytes)
            return false;

        // JPEG: FF D8 FF
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return true;

        // PNG: 89 50 4E 47 0D 0A 1A 0A + longitud/tipo IHDR
        if (bytes.Length >= 24 &&
            bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 &&
            bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A &&
            bytes[12] == (byte)'I' && bytes[13] == (byte)'H' && bytes[14] == (byte)'D' && bytes[15] == (byte)'R')
        {
            return true;
        }

        // WEBP: RIFF....WEBP
        if (bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F' &&
            bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
        {
            return true;
        }

        // BMP: BM + cabecera DIB válida
        if (bytes.Length >= 18 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
        {
            int dibSize = BitConverter.ToInt32(bytes, 14);
            if (dibSize is 12 or 40 or 52 or 56 or 108 or 124)
                return true;
        }

        return false;
    }

    private static async Task<bool> EsImagenDecodificableAsync(byte[] bytes)
    {
        if (!TieneFirmaImagenValida(bytes))
            return false;

#if ANDROID
        return await Task.Run(() =>
        {
            try
            {
                using var boundsOptions = new Android.Graphics.BitmapFactory.Options
                {
                    InJustDecodeBounds = true
                };
                Android.Graphics.BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, boundsOptions);
                if (boundsOptions.OutWidth <= 0 || boundsOptions.OutHeight <= 0)
                    return false;

                int maxDim = Math.Max(boundsOptions.OutWidth, boundsOptions.OutHeight);
                int sampleSize = 1;
                while (maxDim / sampleSize > 256)
                {
                    sampleSize *= 2;
                }

                using var decodeOptions = new Android.Graphics.BitmapFactory.Options
                {
                    InSampleSize = sampleSize,
                    InPreferredConfig = Android.Graphics.Bitmap.Config.Rgb565
                };
                using var bitmap = Android.Graphics.BitmapFactory.DecodeByteArray(bytes, 0, bytes.Length, decodeOptions);
                return bitmap is not null && bitmap.Width > 0 && bitmap.Height > 0;
            }
            catch
            {
                return false;
            }
        }).ConfigureAwait(false);
#elif WINDOWS
        try
        {
            using var inMemoryStream = new InMemoryRandomAccessStream();
            await inMemoryStream.WriteAsync(bytes.AsBuffer()).AsTask().ConfigureAwait(false);
            inMemoryStream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(inMemoryStream).AsTask().ConfigureAwait(false);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0)
                return false;

            uint maxDim = Math.Max(decoder.PixelWidth, decoder.PixelHeight);
            double escala = maxDim > 256u ? 256.0 / maxDim : 1.0;
            var transform = new BitmapTransform
            {
                ScaledWidth = Math.Max(1u, (uint)Math.Round(decoder.PixelWidth * escala)),
                ScaledHeight = Math.Max(1u, (uint)Math.Round(decoder.PixelHeight * escala)),
                InterpolationMode = BitmapInterpolationMode.NearestNeighbor
            };

            var pixelProvider = await decoder.GetPixelDataAsync(
                BitmapPixelFormat.Bgra8,
                BitmapAlphaMode.Premultiplied,
                transform,
                ExifOrientationMode.IgnoreExifOrientation,
                ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);

            var pixels = pixelProvider.DetachPixelData();
            return pixels is { Length: > 0 };
        }
        catch
        {
            return false;
        }
#else
        await Task.CompletedTask;
        return true;
#endif
    }

    private static async Task<byte[]?> CargarYValidarImagenComprobanteAsync(string? rutaCruda)
    {
        try
        {
            if (!TryResolverRutaComprobantePermitida(rutaCruda, out var rutaCanonizada))
                return null;

            byte[] bytes;
            await using (var fs = new FileStream(
                rutaCanonizada,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 81920,
                options: FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (fs.Length < TamanoMinimoComprobanteBytes || fs.Length > TamanoMaximoComprobanteBytes)
                    return null;

                using var ms = new MemoryStream((int)fs.Length);
                var buffer = new byte[81920];
                long totalLeido = 0;
                int leidos;
                while ((leidos = await fs.ReadAsync(buffer.AsMemory(0, buffer.Length)).ConfigureAwait(false)) > 0)
                {
                    totalLeido += leidos;
                    if (totalLeido > TamanoMaximoComprobanteBytes)
                        return null;

                    ms.Write(buffer, 0, leidos);
                }

                if (totalLeido < TamanoMinimoComprobanteBytes)
                    return null;

                bytes = ms.ToArray();
            }

            if (!await EsImagenDecodificableAsync(bytes).ConfigureAwait(false))
                return null;

            return bytes;
        }
        catch
        {
            return null;
        }
    }

    private async Task MostrarImagenComprobanteAsync(string gastoId, string? comprobanteId)
    {
        if (_cargandoComprobante || _ocupado || _navegando || string.IsNullOrWhiteSpace(gastoId))
            return;

        // 1-2. Instantánea vigente de sesión (UID + generación)
        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid) ||
            generacion != _detalleGeneracion ||
            !string.Equals(uid, _detalleUid, StringComparison.Ordinal))
        {
            return;
        }

        // 3. Verificar que _detalleActual pertenezca al usuario activo
        var detalle = _detalleActual;
        if (detalle is null ||
            !string.Equals(detalle.Rendicion.UsuarioId, uid, StringComparison.Ordinal))
        {
            return;
        }

        // 4. Localizar el gasto dentro de la rendición actual y validar pertenencia
        var gasto = detalle.Gastos.FirstOrDefault(g =>
            string.Equals(g.Id, gastoId, StringComparison.Ordinal) &&
            string.Equals(g.UsuarioId, uid, StringComparison.Ordinal) &&
            string.Equals(g.RendicionId, detalle.Rendicion.Id, StringComparison.Ordinal));

        if (gasto is null)
        {
            await DisplayAlertAsync("Comprobante", MensajeErrorComprobante, "Aceptar");
            return;
        }

        // 5-6. Verificar relación concreta gasto -> comprobante y obtener ruta desde _detalleActual
        var comprobante = gasto.Comprobante;
        bool comprobanteValido = comprobante is not null &&
            (string.IsNullOrWhiteSpace(gasto.ComprobanteId) ||
             string.Equals(gasto.ComprobanteId, comprobante.Id, StringComparison.Ordinal)) &&
            (string.IsNullOrWhiteSpace(comprobanteId) ||
             string.Equals(comprobanteId, comprobante.Id, StringComparison.Ordinal));

        if (!comprobanteValido || string.IsNullOrWhiteSpace(comprobante!.ImagenRuta))
        {
            await DisplayAlertAsync("Comprobante", MensajeErrorComprobante, "Aceptar");
            return;
        }

        var rutaAutorizada = comprobante.ImagenRuta;
        var tituloComprobante = string.IsNullOrWhiteSpace(gasto.Descripcion) ? "Comprobante" : gasto.Descripcion;
        var solicitudComprobanteId = Interlocked.Increment(ref _solicitudComprobanteId);

        _cargandoComprobante = true;
        try
        {
            // 7. Resolver, validar seguridad de ruta/enlaces/extensión/contenido y leer bytes de forma acotada
            var imagenBytes = await Task.Run(() => CargarYValidarImagenComprobanteAsync(rutaAutorizada));

            // 8. Revalidar sesión, generación, detalle activo y vigencia de la solicitud antes de tocar la UI
            if (solicitudComprobanteId != Volatile.Read(ref _solicitudComprobanteId) ||
                !EsSesionVigente(generacion, uid) ||
                !ReferenceEquals(_detalleActual, detalle) ||
                generacion != _detalleGeneracion ||
                !string.Equals(uid, _detalleUid, StringComparison.Ordinal))
            {
                return;
            }

            if (imagenBytes is null)
            {
                await DisplayAlertAsync("Comprobante", MensajeErrorComprobante, "Aceptar");
                return;
            }

            LblTituloComprobanteOverlay.Text = tituloComprobante;
            ImgComprobanteOverlay.Source = ImageSource.FromStream(() => new MemoryStream(imagenBytes, writable: false));
            OverlayComprobante.IsVisible = true;
        }
        catch
        {
            if (solicitudComprobanteId == Volatile.Read(ref _solicitudComprobanteId) &&
                EsSesionVigente(generacion, uid))
            {
                await DisplayAlertAsync("Comprobante", MensajeErrorComprobante, "Aceptar");
            }
        }
        finally
        {
            if (solicitudComprobanteId == Volatile.Read(ref _solicitudComprobanteId))
            {
                _cargandoComprobante = false;
            }
        }
    }

    private void OnCerrarComprobanteOverlayClicked(object? sender, EventArgs e)
    {
        Interlocked.Increment(ref _solicitudComprobanteId);
        OverlayComprobante.IsVisible = false;
        ImgComprobanteOverlay.Source = null;
        LblTituloComprobanteOverlay.Text = "Comprobante";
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

        if (OverlayComprobante.IsVisible)
        {
            Interlocked.Increment(ref _solicitudComprobanteId);
            OverlayComprobante.IsVisible = false;
            ImgComprobanteOverlay.Source = null;
            LblTituloComprobanteOverlay.Text = "Comprobante";
            return;
        }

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
