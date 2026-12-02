using System.Threading;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;

namespace RendiGastos.Vistas.Gastos;

public partial class Gastos : ContentPage
{
    private const double TamanoFuenteSumaNormal = 12.0;
    private const double TamanoFuenteSumaMultimoneda = 11.5;

    private readonly IGastoServicio _gastoServicio;
    private AutenticacionServicio? _authSuscrito;
    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private long _solicitudCargaId;
    private long _operacionNavegacionId;
    private bool _limpiandoEstado;
    private bool _navegando;
    private string _filtroActual = "Todos";
    private string _textoBusqueda = string.Empty;
    private List<Gasto> _todosLosGastos = new();

    public Gastos(IGastoServicio gastoServicio)
    {
        InitializeComponent();
        _gastoServicio = gastoServicio ?? throw new ArgumentNullException(nameof(gastoServicio));

        TxtBusqueda.TextChanged += OnBusquedaTextChanged;

        FiltroTodos.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => OnFiltroClicked("Todos")) });
        FiltroPendientes.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => OnFiltroClicked("Pendiente")) });
        FiltroEnRendicion.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => OnFiltroClicked("EnRendicion")) });
        FiltroAprobados.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => OnFiltroClicked("Aprobado")) });
        FiltroRechazados.GestureRecognizers.Add(new TapGestureRecognizer { Command = new Command(() => OnFiltroClicked("Rechazado")) });

        Loaded += OnGastosLoaded;
        Unloaded += OnGastosUnloaded;
    }

    private void OnGastosLoaded(object? sender, EventArgs e)
    {
        SuscribirCambiosSesion();
    }

    private void OnGastosUnloaded(object? sender, EventArgs e)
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

    private static bool EsUidAutenticadoValido(string? uid)
    {
        return !string.IsNullOrWhiteSpace(uid) &&
               !string.Equals(uid, "usuario_local", StringComparison.OrdinalIgnoreCase);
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
                LimpiarEstadoVisual();
            }
        });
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

    private bool EsCargaVigente(long generacionEsperada, string uidEsperado, long cargaId)
    {
        return cargaId == Volatile.Read(ref _solicitudCargaId) &&
               EsSesionVigente(generacionEsperada, uidEsperado);
    }

    private void RestaurarEstiloSumaPorDefecto(string texto = "Total: S/ 0.00")
    {
        LblSumaFiltrada.FontSize = TamanoFuenteSumaNormal;
        LblSumaFiltrada.MaxLines = 1;
        LblSumaFiltrada.LineBreakMode = LineBreakMode.TailTruncation;
        LblSumaFiltrada.Text = texto;
    }

    private void LimpiarEstadoVisual()
    {
        _limpiandoEstado = true;
        try
        {
            _navegando = false;
            _filtroActual = "Todos";
            _textoBusqueda = string.Empty;
            TxtBusqueda.Text = string.Empty;
            BtnLimpiar.IsVisible = false;
            _todosLosGastos = new List<Gasto>();
            ActualizarEstiloFiltros();
            MostrarEstadoVacio();
        }
        finally
        {
            _limpiandoEstado = false;
        }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        Interlocked.Increment(ref _operacionNavegacionId);
        _navegando = false;
        SuscribirCambiosSesion();

        var cargaId = Interlocked.Increment(ref _solicitudCargaId);
        var (generacion, uid) = ObtenerInstantaneaSesion();

        if (!EsSesionVigente(generacion, uid))
        {
            _generacionSesionActual = generacion;
            _uidSesionActual = null;
            LimpiarEstadoVisual();
            return;
        }

        if (generacion != _generacionSesionActual ||
            !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal))
        {
            _generacionSesionActual = generacion;
            _uidSesionActual = uid;
            LimpiarEstadoVisual();
        }

        await CargarGastosAsync(generacion, uid!, cargaId);
    }

    private static (string Codigo, string Simbolo) ResolverMonedaGasto(Gasto gasto)
    {
        var monedaCruda = gasto.Moneda?.Trim() ?? string.Empty;
        var monedaUpper = monedaCruda.ToUpperInvariant();
        var simboloCrudo = gasto.SimboloMoneda?.Trim() ?? string.Empty;
        var simboloUpper = simboloCrudo.ToUpperInvariant();

        if (monedaUpper is "USD" or "$" or "US$" or "DOLARES" or "DÓLARES")
            return ("USD", "$");

        if (monedaUpper is "PEN" or "S/" or "S/." or "SOLES" or "NUEVOS SOLES")
            return ("PEN", "S/");

        if (string.IsNullOrEmpty(monedaUpper))
        {
            if (simboloUpper is "$" or "US$" or "USD")
                return ("USD", "$");

            if (string.IsNullOrEmpty(simboloUpper) || simboloUpper is "S/" or "S/." or "PEN")
                return ("PEN", "S/");

            return (simboloUpper, simboloCrudo);
        }

        // Conservar monedas desconocidas sin reclasificarlas silenciosamente como PEN
        string simboloReal = !string.IsNullOrWhiteSpace(simboloCrudo) &&
                             !string.Equals(simboloCrudo, "S/", StringComparison.OrdinalIgnoreCase) &&
                             !string.Equals(simboloCrudo, "S/.", StringComparison.OrdinalIgnoreCase)
            ? simboloCrudo
            : monedaUpper;
        return (monedaUpper, simboloReal);
    }

    private static int OrdenPrioridadMoneda(string codigoMoneda)
    {
        if (string.Equals(codigoMoneda, "PEN", StringComparison.OrdinalIgnoreCase))
            return 0;
        if (string.Equals(codigoMoneda, "USD", StringComparison.OrdinalIgnoreCase))
            return 1;
        return 2;
    }

    private static Gasto CrearCopiaPresentacionGasto(Gasto origen)
    {
        var (codigo, simbolo) = ResolverMonedaGasto(origen);
        return new Gasto
        {
            Id = origen.Id,
            UsuarioId = origen.UsuarioId,
            Descripcion = origen.Descripcion,
            Monto = origen.Monto,
            Moneda = codigo,
            SimboloMoneda = simbolo,
            Fecha = origen.Fecha,
            CategoriaGastoId = origen.CategoriaGastoId,
            Categoria = origen.Categoria,
            ComprobanteId = origen.ComprobanteId,
            Comprobante = origen.Comprobante,
            Estado = origen.Estado,
            RendicionId = origen.RendicionId,
            OrigenScanit = origen.OrigenScanit
        };
    }

    private void AplicarSumaFiltradaPorMoneda(IReadOnlyList<Gasto> lista)
    {
        if (lista.Count == 0)
        {
            RestaurarEstiloSumaPorDefecto("Total: S/ 0.00");
            return;
        }

        var acumulados = new Dictionary<string, (string Simbolo, decimal Total)>(StringComparer.OrdinalIgnoreCase);
        foreach (var gasto in lista)
        {
            var (codigo, simbolo) = ResolverMonedaGasto(gasto);
            if (acumulados.TryGetValue(codigo, out var actual))
            {
                acumulados[codigo] = (actual.Simbolo, actual.Total + gasto.Monto);
            }
            else
            {
                acumulados[codigo] = (simbolo, gasto.Monto);
            }
        }

        var ordenados = acumulados
            .OrderBy(kv => OrdenPrioridadMoneda(kv.Key))
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ordenados.Count == 1)
        {
            var unico = ordenados[0].Value;
            RestaurarEstiloSumaPorDefecto($"Total: {unico.Simbolo} {unico.Total:N2}");
            return;
        }

        var lineas = ordenados
            .Select(kv => $"{kv.Key}: {kv.Value.Simbolo} {kv.Value.Total:N2}")
            .ToList();

        LblSumaFiltrada.FontSize = TamanoFuenteSumaMultimoneda;
        LblSumaFiltrada.MaxLines = lineas.Count;
        LblSumaFiltrada.LineBreakMode = LineBreakMode.WordWrap;
        LblSumaFiltrada.Text = string.Join("\n", lineas);
    }

    private async Task CargarGastosAsync(long generacion, string uid, long cargaId)
    {
        try
        {
            var resultado = await _gastoServicio.ObtenerGastosAsync();
            var errorServicio = _gastoServicio.UltimoError;

            if (!EsCargaVigente(generacion, uid, cargaId))
                return;

            if (!string.IsNullOrWhiteSpace(errorServicio))
            {
                _todosLosGastos = new List<Gasto>();
                MostrarEstadoError();
                if (EsCargaVigente(generacion, uid, cargaId))
                {
                    await DisplayAlertAsync(
                        "Gastos",
                        "No se pudieron cargar tus gastos. Vuelve a intentarlo.",
                        "Aceptar");
                }
                return;
            }

            var gastos = resultado
                .Where(g => string.Equals(g.UsuarioId, uid, StringComparison.Ordinal))
                .OrderByDescending(g => g.Fecha)
                .ThenByDescending(g => g.Id, StringComparer.Ordinal)
                .ToList();

            if (!EsCargaVigente(generacion, uid, cargaId))
                return;

            _todosLosGastos = gastos;
            AplicarFiltros();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al cargar gastos: {ex.Message}");
            if (EsCargaVigente(generacion, uid, cargaId))
            {
                _todosLosGastos = new List<Gasto>();
                MostrarEstadoError();
                await DisplayAlertAsync(
                    "Gastos",
                    "No se pudieron cargar tus gastos. Vuelve a intentarlo.",
                    "Aceptar");
            }
        }
    }

    private void AplicarFiltros()
    {
        var filtrados = _todosLosGastos.AsEnumerable();

        if (_filtroActual == "EnRendicion")
        {
            // Relación real gasto -> rendición (incluye rendiciones borrador, pendientes de envío e históricas)
            filtrados = filtrados.Where(g => !string.IsNullOrWhiteSpace(g.RendicionId));
        }
        else if (_filtroActual != "Todos")
        {
            filtrados = filtrados.Where(g =>
                string.Equals(g.Estado, _filtroActual, StringComparison.OrdinalIgnoreCase));
        }

        var busqueda = _textoBusqueda.Trim();
        if (!string.IsNullOrEmpty(busqueda))
        {
            filtrados = filtrados.Where(g =>
                (!string.IsNullOrEmpty(g.Descripcion) && g.Descripcion.Contains(busqueda, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(g.Categoria?.Nombre) && g.Categoria.Nombre.Contains(busqueda, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(g.Comprobante?.RazonSocialEmisor) && g.Comprobante.RazonSocialEmisor.Contains(busqueda, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(g.Comprobante?.RucEmisor) && g.Comprobante.RucEmisor.Contains(busqueda, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(g.Comprobante?.SerieNumero) && g.Comprobante.SerieNumero.Contains(busqueda, StringComparison.OrdinalIgnoreCase)));
        }

        var listaBase = filtrados.ToList();
        var listaPresentacion = listaBase
            .Select(CrearCopiaPresentacionGasto)
            .ToList();

        LblContador.Text = $"{listaPresentacion.Count} gasto{(listaPresentacion.Count != 1 ? "s" : "")}";
        AplicarSumaFiltradaPorMoneda(listaBase);

        if (listaPresentacion.Count == 0)
        {
            ListaGastos.ItemsSource = null;
            ListaGastos.IsVisible = false;
            RestaurarTextoEstadoVacio();
            BorderVacio.IsVisible = true;
        }
        else
        {
            ListaGastos.ItemsSource = listaPresentacion;
            ListaGastos.IsVisible = true;
            BorderVacio.IsVisible = false;
        }
    }

    private void RestaurarTextoEstadoVacio()
    {
        LblVacioIcono.Text = "🧾";
        LblVacioTitulo.Text = "No se encontraron gastos";
        LblVacioSubtitulo.Text = "Pulsa '⚡ Scanit' para escanear una boleta/factura o '+ Nuevo' para ingreso manual.";
    }

    private void MostrarEstadoVacio()
    {
        ListaGastos.ItemsSource = null;
        ListaGastos.IsVisible = false;
        RestaurarTextoEstadoVacio();
        BorderVacio.IsVisible = true;
        LblContador.Text = "0 gastos";
        RestaurarEstiloSumaPorDefecto("Total: S/ 0.00");
    }

    private void MostrarEstadoError()
    {
        ListaGastos.ItemsSource = null;
        ListaGastos.IsVisible = false;
        LblVacioIcono.Text = "⚠️";
        LblVacioTitulo.Text = "No se pudieron cargar los gastos";
        LblVacioSubtitulo.Text = "Vuelve a abrir la pestaña o intenta nuevamente en unos momentos.";
        BorderVacio.IsVisible = true;
        LblContador.Text = "Sin datos actualizados";
        RestaurarEstiloSumaPorDefecto("Total: —");
    }

    private void OnAbrirMenuTapped(object? sender, TappedEventArgs e)
    {
        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            LimpiarEstadoVisual();
            return;
        }

        if (Shell.Current is not null)
        {
            Shell.Current.FlyoutIsPresented = true;
        }
    }

    private void OnBusquedaTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_limpiandoEstado)
            return;

        _textoBusqueda = e.NewTextValue ?? string.Empty;
        BtnLimpiar.IsVisible = !string.IsNullOrWhiteSpace(_textoBusqueda);
        AplicarFiltros();
    }

    private void OnLimpiarBusquedaClicked(object? sender, EventArgs e)
    {
        TxtBusqueda.Text = string.Empty;
    }

    private void OnFiltroClicked(string filtro)
    {
        _filtroActual = filtro;
        ActualizarEstiloFiltros();
        AplicarFiltros();
    }

    private void ActualizarEstiloFiltros()
    {
        FiltroTodos.BackgroundColor = _filtroActual == "Todos" ? Color.FromArgb("#176B87") : Color.FromArgb("#FFFFFF");
        LblFiltroTodos.TextColor = _filtroActual == "Todos" ? Color.FromArgb("#FFFFFF") : Color.FromArgb("#6B8290");

        FiltroPendientes.BackgroundColor = _filtroActual == "Pendiente" ? Color.FromArgb("#176B87") : Color.FromArgb("#FFFFFF");
        LblFiltroPendientes.TextColor = _filtroActual == "Pendiente" ? Color.FromArgb("#FFFFFF") : Color.FromArgb("#6B8290");

        FiltroEnRendicion.BackgroundColor = _filtroActual == "EnRendicion" ? Color.FromArgb("#176B87") : Color.FromArgb("#FFFFFF");
        LblFiltroEnRendicion.TextColor = _filtroActual == "EnRendicion" ? Color.FromArgb("#FFFFFF") : Color.FromArgb("#6B8290");

        FiltroAprobados.BackgroundColor = _filtroActual == "Aprobado" ? Color.FromArgb("#176B87") : Color.FromArgb("#FFFFFF");
        LblFiltroAprobados.TextColor = _filtroActual == "Aprobado" ? Color.FromArgb("#FFFFFF") : Color.FromArgb("#6B8290");

        FiltroRechazados.BackgroundColor = _filtroActual == "Rechazado" ? Color.FromArgb("#176B87") : Color.FromArgb("#FFFFFF");
        LblFiltroRechazados.TextColor = _filtroActual == "Rechazado" ? Color.FromArgb("#FFFFFF") : Color.FromArgb("#6B8290");
    }

    private async Task NavegarSeguroAsync(string ruta)
    {
        if (_navegando || string.IsNullOrWhiteSpace(ruta))
            return;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            Interlocked.Increment(ref _solicitudCargaId);
            _generacionSesionActual = generacion;
            _uidSesionActual = null;
            LimpiarEstadoVisual();
            return;
        }

        if (Shell.Current is null)
            return;

        long operacionId = Interlocked.Increment(ref _operacionNavegacionId);
        _navegando = true;
        try
        {
            await Shell.Current.GoToAsync(ruta, animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[GASTOS] Error de navegación: {ex.Message}");
            if (EsSesionVigente(generacion, uid))
            {
                await DisplayAlertAsync(
                    "Navegación",
                    "No se pudo abrir la pantalla solicitada. Intenta nuevamente.",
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
        await NavegarSeguroAsync(Rutas.RutaScanit);
    }

    private async void OnNuevoGastoClicked(object? sender, EventArgs e)
    {
        await NavegarSeguroAsync(Rutas.CrearGasto);
    }

    private async void OnGastoTapped(object? sender, TappedEventArgs e)
    {
        if (_navegando)
            return;

        if (sender is not Border border ||
            border.BindingContext is not Gasto gasto ||
            string.IsNullOrWhiteSpace(gasto.Id))
        {
            return;
        }

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid) ||
            generacion != _generacionSesionActual ||
            !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal) ||
            !string.Equals(gasto.UsuarioId, uid, StringComparison.Ordinal))
        {
            return;
        }

        await NavegarSeguroAsync($"{Rutas.DetalleGasto}?id={Uri.EscapeDataString(gasto.Id)}");
    }
}
