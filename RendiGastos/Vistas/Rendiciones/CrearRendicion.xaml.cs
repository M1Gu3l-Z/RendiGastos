using System.Threading;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Controls.Shapes;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Modelos.Rendiciones;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;
using RendiGastos.Servicios.Rendiciones;

namespace RendiGastos.Vistas.Rendiciones;

[QueryProperty(nameof(RendicionId), "id")]
public partial class CrearRendicion : ContentPage
{
    private readonly IRendicionServicio _rendicionServicio;
    private readonly IGastoServicio _gastoServicio;
    private readonly HashSet<string> _gastosSeleccionadosIds = new(StringComparer.OrdinalIgnoreCase);
    private List<Gasto> _todosGastosElegibles = new();
    private List<Gasto> _gastosFiltradosPorMoneda = new();

    private AutenticacionServicio? _authSuscrito;
    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private long _solicitudCargaId;

    private string? _rendicionEnEdicionId;
    private Rendicion? _rendicionOriginal;
    private string _monedaSeleccionada = "PEN";
    private bool _formularioInicializado;
    private bool _operacionEnCurso;
    private bool _navegando;

    public string? RendicionId { get; set; }

    public CrearRendicion(IRendicionServicio rendicionServicio, IGastoServicio gastoServicio)
    {
        InitializeComponent();
        _rendicionServicio = rendicionServicio ?? throw new ArgumentNullException(nameof(rendicionServicio));
        _gastoServicio = gastoServicio ?? throw new ArgumentNullException(nameof(gastoServicio));

        Loaded += OnCrearRendicionLoaded;
        Unloaded += OnCrearRendicionUnloaded;
    }

    private void OnCrearRendicionLoaded(object? sender, EventArgs e)
    {
        SuscribirCambiosSesion();
    }

    private void OnCrearRendicionUnloaded(object? sender, EventArgs e)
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
        MainThread.BeginInvokeOnMainThread(() =>
        {
            var (generacion, uid) = ObtenerInstantaneaSesion();
            if (generacion != _generacionSesionActual ||
                !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal) ||
                string.IsNullOrWhiteSpace(uid))
            {
                _generacionSesionActual = generacion;
                _uidSesionActual = uid;
                LimpiarFormularioCompleto();
            }
        });
    }

    private void LimpiarFormularioCompleto()
    {
        _formularioInicializado = false;
        _rendicionEnEdicionId = null;
        _rendicionOriginal = null;
        _monedaSeleccionada = "PEN";
        _todosGastosElegibles = new List<Gasto>();
        _gastosFiltradosPorMoneda = new List<Gasto>();
        _gastosSeleccionadosIds.Clear();
        _operacionEnCurso = false;
        _navegando = false;

        TxtTitulo.Text = string.Empty;
        TxtDescripcion.Text = string.Empty;
        ErrorBorder.IsVisible = false;
        LblError.Text = string.Empty;
        ContenedorGastosSeleccionables.Children.Clear();
        BarraAccionesSeleccion.IsVisible = false;
        LblCabeceraTitulo.Text = "NUEVA RENDICIÓN";
        LblFormularioTitulo.Text = "Crear Informe de Rendición";
        ActualizarEstiloMoneda();
        ActualizarResumenSeleccion();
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

    private static string? ExtraerIdDeUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return null;

        var match = System.Text.RegularExpressions.Regex.Match(url, @"[?&]id=([^&?]+)");
        return match.Success ? Uri.UnescapeDataString(match.Groups[1].Value) : null;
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
            LimpiarFormularioCompleto();
            return;
        }

        bool cambioSesion = generacion != _generacionSesionActual ||
                            !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal);

        var idObjetivo = RendicionId;
        if (string.IsNullOrWhiteSpace(idObjetivo))
        {
            var url = Shell.Current?.CurrentState?.Location?.ToString() ?? string.Empty;
            idObjetivo = ExtraerIdDeUrl(url);
        }

        bool cambioDestino = !string.Equals(_rendicionEnEdicionId ?? string.Empty, idObjetivo ?? string.Empty, StringComparison.Ordinal);

        if (cambioSesion || !_formularioInicializado || cambioDestino)
        {
            _generacionSesionActual = generacion;
            _uidSesionActual = uid;
            LimpiarFormularioCompleto();
            _rendicionEnEdicionId = string.IsNullOrWhiteSpace(idObjetivo) ? null : idObjetivo;
            _formularioInicializado = true;

            if (!string.IsNullOrWhiteSpace(_rendicionEnEdicionId))
            {
                await CargarBorradorExistenteAsync(_rendicionEnEdicionId, generacion, uid!, solicitudId);
                if (!EsCargaVigente(generacion, uid!, solicitudId))
                    return;
            }
        }

        OcultarTeclado();
        await CargarGastosDisponiblesAsync(generacion, uid!, solicitudId);
    }

    private async Task CargarBorradorExistenteAsync(string rendicionId, long generacion, string uid, long solicitudId)
    {
        try
        {
            var detalle = await _rendicionServicio.ObtenerDetalleRendicionAsync(rendicionId);
            if (!EsCargaVigente(generacion, uid, solicitudId))
                return;

            if (detalle is null || !string.Equals(detalle.Rendicion.UsuarioId, uid, StringComparison.Ordinal))
            {
                MostrarError("La rendición solicitada no existe o no pertenece a tu cuenta.");
                BtnGuardarBorrador.IsEnabled = false;
                BtnPrepararEnvio.IsEnabled = false;
                return;
            }

            if (!string.Equals(detalle.Rendicion.Estado, "Borrador", StringComparison.OrdinalIgnoreCase))
            {
                MostrarError("Solo las rendiciones en estado Borrador pueden editarse directamente.");
                BtnGuardarBorrador.IsEnabled = false;
                BtnPrepararEnvio.IsEnabled = false;
                return;
            }

            _rendicionOriginal = detalle.Rendicion;
            TxtTitulo.Text = detalle.Rendicion.Titulo;
            TxtDescripcion.Text = detalle.Rendicion.Descripcion;
            _monedaSeleccionada = NormalizarMoneda(detalle.Rendicion.Moneda);

            _gastosSeleccionadosIds.Clear();
            foreach (var g in detalle.Gastos)
            {
                if (string.Equals(NormalizarMoneda(g.Moneda), _monedaSeleccionada, StringComparison.OrdinalIgnoreCase))
                {
                    _gastosSeleccionadosIds.Add(g.Id);
                }
            }

            LblCabeceraTitulo.Text = "EDITAR BORRADOR";
            LblFormularioTitulo.Text = "Editar Borrador de Rendición";
            BtnGuardarBorrador.IsEnabled = true;
            BtnPrepararEnvio.IsEnabled = true;
            ActualizarEstiloMoneda();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[CREARRENDICION] Error cargando borrador: {ex.Message}");
            if (EsCargaVigente(generacion, uid, solicitudId))
            {
                MostrarError("No se pudo cargar el borrador de la rendición.");
            }
        }
    }

    private async Task CargarGastosDisponiblesAsync(long generacion, string uid, long solicitudId)
    {
        try
        {
            var todos = (await _gastoServicio.ObtenerGastosAsync())
                .Where(g => string.Equals(g.UsuarioId, uid, StringComparison.Ordinal))
                .ToList();

            if (!EsCargaVigente(generacion, uid, solicitudId))
                return;

            // Solo gastos elegibles del usuario:
            // - Pendientes sin rendición asignada, O
            // - Ya asociados al mismo borrador que se está editando (nunca Aprobado, Rechazado ni de otra rendición).
            _todosGastosElegibles = todos
                .Where(g =>
                {
                    if (g.Monto <= 0)
                        return false;

                    if (string.Equals(g.Estado, "Aprobado", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(g.Estado, "Rechazado", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    bool sinRendicion = string.IsNullOrWhiteSpace(g.RendicionId);
                    if (sinRendicion)
                    {
                        return string.Equals(g.Estado, "Pendiente", StringComparison.OrdinalIgnoreCase);
                    }

                    return !string.IsNullOrWhiteSpace(_rendicionEnEdicionId) &&
                           string.Equals(g.RendicionId, _rendicionEnEdicionId, StringComparison.Ordinal) &&
                           (string.Equals(g.Estado, "En Rendición", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(g.Estado, "Pendiente", StringComparison.OrdinalIgnoreCase));
                })
                .OrderByDescending(g => g.Fecha)
                .ToList();

            // Si estamos creando una rendición nueva y el usuario aún no seleccionó nada,
            // ajustar automáticamente la moneda inicial si solo existen gastos en USD.
            if (string.IsNullOrWhiteSpace(_rendicionEnEdicionId) &&
                _gastosSeleccionadosIds.Count == 0 &&
                _todosGastosElegibles.Count > 0)
            {
                bool hayPen = _todosGastosElegibles.Any(g => NormalizarMoneda(g.Moneda) == "PEN");
                bool hayUsd = _todosGastosElegibles.Any(g => NormalizarMoneda(g.Moneda) == "USD");
                if (!hayPen && hayUsd)
                {
                    _monedaSeleccionada = "USD";
                }
            }

            // Mantener solo selecciones vigentes que aún existan y coincidan con la moneda seleccionada.
            var idsCompatibles = _todosGastosElegibles
                .Where(g => NormalizarMoneda(g.Moneda) == _monedaSeleccionada)
                .Select(g => g.Id)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _gastosSeleccionadosIds.IntersectWith(idsCompatibles);

            ActualizarEstiloMoneda();
            RenderizarGastosPorMoneda();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error cargando gastos para rendición: {ex.Message}");
            if (EsCargaVigente(generacion, uid, solicitudId))
            {
                MostrarError("No se pudieron cargar los gastos disponibles.");
            }
        }
    }

    private void RenderizarGastosPorMoneda()
    {
        _gastosFiltradosPorMoneda = _todosGastosElegibles
            .Where(g => NormalizarMoneda(g.Moneda) == _monedaSeleccionada)
            .ToList();

        ContenedorGastosSeleccionables.Children.Clear();
        BarraAccionesSeleccion.IsVisible = _gastosFiltradosPorMoneda.Count > 0;

        if (_gastosFiltradosPorMoneda.Count == 0)
        {
            var nombreMoneda = _monedaSeleccionada == "USD" ? "dólares (USD)" : "soles (PEN)";
            ContenedorGastosSeleccionables.Children.Add(new Label
            {
                Text = $"No hay gastos pendientes disponibles en {nombreMoneda}. Puedes guardar un borrador vacío o cambiar de moneda.",
                FontSize = 12,
                TextColor = Color.FromArgb("#5C768D"),
                HorizontalTextAlignment = TextAlignment.Center,
                Margin = new Thickness(4, 6)
            });
            ActualizarResumenSeleccion();
            return;
        }

        string simbolo = SimboloMoneda(_monedaSeleccionada);

        foreach (var gasto in _gastosFiltradosPorMoneda)
        {
            bool seleccionado = _gastosSeleccionadosIds.Contains(gasto.Id);

            var fila = new Border
            {
                BackgroundColor = Color.FromArgb("#FFFFFF"),
                Stroke = Color.FromArgb(seleccionado ? "#1686A3" : "#D7E7EE"),
                StrokeThickness = seleccionado ? 1.5 : 1,
                StrokeShape = new RoundRectangle { CornerRadius = new CornerRadius(12) },
                Padding = new Thickness(10, 8)
            };

            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitionCollection
                {
                    new ColumnDefinition { Width = GridLength.Auto },
                    new ColumnDefinition { Width = GridLength.Star },
                    new ColumnDefinition { Width = GridLength.Auto }
                },
                ColumnSpacing = 8
            };

            var chk = new CheckBox
            {
                IsChecked = seleccionado,
                Color = Color.FromArgb("#1686A3"),
                VerticalOptions = LayoutOptions.Center
            };
            string idCapturado = gasto.Id;
            chk.CheckedChanged += (_, args) =>
            {
                if (args.Value)
                {
                    _gastosSeleccionadosIds.Add(idCapturado);
                    fila.Stroke = Color.FromArgb("#1686A3");
                    fila.StrokeThickness = 1.5;
                }
                else
                {
                    _gastosSeleccionadosIds.Remove(idCapturado);
                    fila.Stroke = Color.FromArgb("#D7E7EE");
                    fila.StrokeThickness = 1;
                }

                ActualizarResumenSeleccion();
            };
            Grid.SetColumn(chk, 0);

            var infoStack = new VerticalStackLayout
            {
                VerticalOptions = LayoutOptions.Center,
                Spacing = 1
            };
            infoStack.Children.Add(new Label
            {
                Text = gasto.Descripcion,
                FontSize = 13,
                FontAttributes = FontAttributes.Bold,
                TextColor = Color.FromArgb("#124B63"),
                LineBreakMode = LineBreakMode.TailTruncation
            });
            infoStack.Children.Add(new Label
            {
                Text = $"{gasto.Fecha:dd/MM/yyyy} · {gasto.Categoria?.Nombre ?? "General"}",
                FontSize = 11,
                TextColor = Color.FromArgb("#5C768D")
            });
            Grid.SetColumn(infoStack, 1);

            var lblMonto = new Label
            {
                Text = $"{simbolo} {gasto.Monto:N2}",
                FontSize = 13.5,
                FontAttributes = FontAttributes.Bold,
                TextColor = Color.FromArgb("#1686A3"),
                VerticalOptions = LayoutOptions.Center
            };
            Grid.SetColumn(lblMonto, 2);

            grid.Children.Add(chk);
            grid.Children.Add(infoStack);
            grid.Children.Add(lblMonto);
            fila.Content = grid;

            ContenedorGastosSeleccionables.Children.Add(fila);
        }

        ActualizarResumenSeleccion();
    }

    private void ActualizarEstiloMoneda()
    {
        bool esPen = _monedaSeleccionada == "PEN";

        CardMonedaPen.BackgroundColor = Color.FromArgb(esPen ? "#EAF5FB" : "#FFFFFF");
        CardMonedaPen.Stroke = Color.FromArgb(esPen ? "#1686A3" : "#D7E7EE");
        CardMonedaPen.StrokeThickness = esPen ? 1.5 : 1.0;
        LblEstadoPen.Text = esPen ? "✓ Seleccionada" : "Tocar para elegir";
        LblEstadoPen.TextColor = Color.FromArgb(esPen ? "#1686A3" : "#6B8290");

        CardMonedaUsd.BackgroundColor = Color.FromArgb(!esPen ? "#EAF5FB" : "#FFFFFF");
        CardMonedaUsd.Stroke = Color.FromArgb(!esPen ? "#1686A3" : "#D7E7EE");
        CardMonedaUsd.StrokeThickness = !esPen ? 1.5 : 1.0;
        LblEstadoUsd.Text = !esPen ? "✓ Seleccionada" : "Tocar para elegir";
        LblEstadoUsd.TextColor = Color.FromArgb(!esPen ? "#1686A3" : "#6B8290");
    }

    private void ActualizarResumenSeleccion()
    {
        var seleccionados = _gastosFiltradosPorMoneda
            .Where(g => _gastosSeleccionadosIds.Contains(g.Id))
            .ToList();
        decimal total = seleccionados.Sum(g => g.Monto);
        string simbolo = SimboloMoneda(_monedaSeleccionada);
        LblResumenSeleccion.Text = $"{simbolo} {total:N2} ({seleccionados.Count})";
    }

    private async Task CambiarMonedaAsync(string nuevaMoneda)
    {
        if (_operacionEnCurso || string.Equals(_monedaSeleccionada, nuevaMoneda, StringComparison.OrdinalIgnoreCase))
            return;

        if (_gastosSeleccionadosIds.Count > 0)
        {
            bool confirmar = await DisplayAlertAsync(
                "Cambiar moneda",
                $"Tienes {_gastosSeleccionadosIds.Count} gasto(s) seleccionado(s) en {_monedaSeleccionada}. Si cambias a {nuevaMoneda}, se descartará únicamente la selección actual sin eliminar ningún gasto. ¿Deseas continuar?",
                "Sí, cambiar",
                "Cancelar");

            if (!confirmar)
                return;

            _gastosSeleccionadosIds.Clear();
        }

        _monedaSeleccionada = nuevaMoneda;
        ErrorBorder.IsVisible = false;
        ActualizarEstiloMoneda();
        RenderizarGastosPorMoneda();
    }

    private async void OnMonedaPenTapped(object? sender, TappedEventArgs e) => await CambiarMonedaAsync("PEN");

    private async void OnMonedaUsdTapped(object? sender, TappedEventArgs e) => await CambiarMonedaAsync("USD");

    private void OnSeleccionarTodosClicked(object? sender, EventArgs e)
    {
        if (_operacionEnCurso)
            return;

        foreach (var g in _gastosFiltradosPorMoneda)
        {
            _gastosSeleccionadosIds.Add(g.Id);
        }
        RenderizarGastosPorMoneda();
    }

    private void OnLimpiarSeleccionClicked(object? sender, EventArgs e)
    {
        if (_operacionEnCurso)
            return;

        _gastosSeleccionadosIds.Clear();
        RenderizarGastosPorMoneda();
    }

    private void OcultarTeclado()
    {
        TxtTitulo.Unfocus();
        TxtDescripcion.Unfocus();
    }

    private void MostrarError(string mensaje)
    {
        LblError.Text = mensaje;
        ErrorBorder.IsVisible = true;
    }

    private async Task ProcesarGuardadoAsync(string estadoDestino)
    {
        if (_operacionEnCurso || _navegando)
            return;

        OcultarTeclado();
        ErrorBorder.IsVisible = false;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            LimpiarFormularioCompleto();
            MostrarError("Tu sesión expiró. Inicia sesión nuevamente.");
            return;
        }

        string titulo = TxtTitulo.Text?.Trim() ?? string.Empty;
        string descripcion = TxtDescripcion.Text?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(titulo))
        {
            MostrarError("Por favor ingresa un título para la rendición.");
            return;
        }

        var seleccionados = _gastosFiltradosPorMoneda
            .Where(g => _gastosSeleccionadosIds.Contains(g.Id))
            .ToList();

        if (seleccionados.Any(g => NormalizarMoneda(g.Moneda) != _monedaSeleccionada))
        {
            MostrarError("No se permite mezclar gastos de diferentes monedas en la misma rendición.");
            return;
        }

        if (string.Equals(estadoDestino, "Enviada", StringComparison.OrdinalIgnoreCase) && seleccionados.Count == 0)
        {
            MostrarError("Selecciona al menos un comprobante antes de preparar la rendición para envío.");
            return;
        }

        _operacionEnCurso = true;
        try
        {
            if (string.Equals(estadoDestino, "Enviada", StringComparison.OrdinalIgnoreCase))
            {
                bool confirmar = await DisplayAlertAsync(
                    "Preparar para envío",
                    "La rendición quedará preparada y pendiente de envío. La comunicación con administración estará disponible cuando se implemente la plataforma administrativa.",
                    "Confirmar",
                    "Cancelar");

                if (!confirmar)
                    return;

                if (!EsSesionVigente(generacion, uid))
                {
                    LimpiarFormularioCompleto();
                    return;
                }
            }

            decimal total = seleccionados.Sum(g => g.Monto);
            string simbolo = SimboloMoneda(_monedaSeleccionada);

            var rendicionAGuardar = new Rendicion
            {
                Id = _rendicionOriginal?.Id ?? Guid.NewGuid().ToString("N"),
                Titulo = titulo,
                Descripcion = string.IsNullOrWhiteSpace(descripcion) ? "Informe corporativo de gastos" : descripcion,
                FechaCreacion = _rendicionOriginal?.FechaCreacion ?? DateTime.Now,
                FechaEnvio = string.Equals(estadoDestino, "Enviada", StringComparison.OrdinalIgnoreCase) ? DateTime.Now : null,
                Estado = estadoDestino,
                Moneda = _monedaSeleccionada,
                SimboloMoneda = simbolo,
                Total = total,
                CantidadGastos = seleccionados.Count,
                GastosIds = seleccionados.Select(g => g.Id).ToList()
            };

            bool guardado = _rendicionServicio is RendicionServicio servicioConcreto
                ? await servicioConcreto.GuardarRendicionSiSesionVigenteAsync(rendicionAGuardar, generacion, uid)
                : await _rendicionServicio.GuardarRendicionAsync(rendicionAGuardar);

            if (!EsSesionVigente(generacion, uid))
            {
                LimpiarFormularioCompleto();
                return;
            }

            if (guardado)
            {
                string etiquetaEstado = string.Equals(estadoDestino, "Enviada", StringComparison.OrdinalIgnoreCase)
                    ? "Pendiente de envío"
                    : "Borrador";

                await DisplayAlertAsync(
                    "Rendición guardada",
                    $"Se guardó \"{titulo}\" ({seleccionados.Count} comprobante(s) · {simbolo} {total:N2}) en estado {etiquetaEstado}.",
                    "Aceptar");

                if (!EsSesionVigente(generacion, uid))
                {
                    LimpiarFormularioCompleto();
                    return;
                }

                LimpiarFormularioCompleto();

                if (Shell.Current is not null)
                {
                    await Shell.Current.GoToAsync("..", animate: false);
                }
            }
            else
            {
                MostrarError(_rendicionServicio.UltimoError ?? "No se pudo guardar la rendición. Intenta nuevamente.");
            }
        }
        finally
        {
            _operacionEnCurso = false;
        }
    }

    private async void OnGuardarBorradorClicked(object? sender, EventArgs e) => await ProcesarGuardadoAsync("Borrador");

    private async void OnPrepararEnvioClicked(object? sender, EventArgs e) => await ProcesarGuardadoAsync("Enviada");

    private async void OnVolverClicked(object? sender, EventArgs e)
    {
        if (_operacionEnCurso || _navegando)
            return;

        _navegando = true;
        try
        {
            OcultarTeclado();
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
