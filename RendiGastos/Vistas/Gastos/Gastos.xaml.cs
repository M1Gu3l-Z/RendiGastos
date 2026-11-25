using System.Threading;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;

namespace RendiGastos.Vistas.Gastos;

public partial class Gastos : ContentPage
{
    private readonly IGastoServicio _gastoServicio;
    private AutenticacionServicio? _authSuscrito;
    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private long _solicitudCargaId;
    private bool _limpiandoEstado;
    private bool _navegando = false;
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
                LimpiarEstadoVisual();
            }
        });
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
        if (string.IsNullOrWhiteSpace(uidEsperado))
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

    private void LimpiarEstadoVisual()
    {
        _limpiandoEstado = true;
        try
        {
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

    private async Task CargarGastosAsync(long generacion, string uid, long cargaId)
    {
        try
        {
            var gastos = (await _gastoServicio.ObtenerGastosAsync())
                .Where(g => string.Equals(g.UsuarioId, uid, StringComparison.Ordinal))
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
                MostrarEstadoVacio();
            }
        }
    }

    private void AplicarFiltros()
    {
        var filtrados = _todosLosGastos.AsEnumerable();

        if (_filtroActual != "Todos")
        {
            filtrados = filtrados.Where(g =>
                string.Equals(g.Estado, _filtroActual, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(_textoBusqueda))
        {
            var busqueda = _textoBusqueda.ToLowerInvariant();
            filtrados = filtrados.Where(g =>
                (g.Descripcion?.ToLowerInvariant().Contains(busqueda) ?? false) ||
                (g.Categoria?.Nombre?.ToLowerInvariant().Contains(busqueda) ?? false) ||
                (g.Comprobante?.RucEmisor?.ToLowerInvariant().Contains(busqueda) ?? false) ||
                (g.Comprobante?.SerieNumero?.ToLowerInvariant().Contains(busqueda) ?? false));
        }

        var lista = filtrados.ToList();
        decimal suma = lista.Sum(g => g.Monto);

        LblContador.Text = $"{lista.Count} gasto{(lista.Count != 1 ? "s" : "")}";
        LblSumaFiltrada.Text = $"Total: S/ {suma:N2}";

        if (lista.Count == 0)
        {
            ListaGastos.ItemsSource = null;
            ListaGastos.IsVisible = false;
            BorderVacio.IsVisible = true;
        }
        else
        {
            ListaGastos.ItemsSource = lista;
            ListaGastos.IsVisible = true;
            BorderVacio.IsVisible = false;
        }
    }

    private void MostrarEstadoVacio()
    {
        ListaGastos.ItemsSource = null;
        ListaGastos.IsVisible = false;
        BorderVacio.IsVisible = true;
        LblContador.Text = "0 gastos";
        LblSumaFiltrada.Text = "Total: S/ 0.00";
    }

    private void OnAbrirMenuTapped(object? sender, TappedEventArgs e)
    {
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

        FiltroAprobados.BackgroundColor = _filtroActual == "Aprobado" ? Color.FromArgb("#176B87") : Color.FromArgb("#FFFFFF");
        LblFiltroAprobados.TextColor = _filtroActual == "Aprobado" ? Color.FromArgb("#FFFFFF") : Color.FromArgb("#6B8290");

        FiltroRechazados.BackgroundColor = _filtroActual == "Rechazado" ? Color.FromArgb("#176B87") : Color.FromArgb("#FFFFFF");
        LblFiltroRechazados.TextColor = _filtroActual == "Rechazado" ? Color.FromArgb("#FFFFFF") : Color.FromArgb("#6B8290");
    }

    private async void OnIrAScanitClicked(object? sender, EventArgs e)
    {
        if (_navegando) return;
        _navegando = true;
        await Shell.Current.GoToAsync(Rutas.RutaScanit, animate: false);
    }

    private async void OnNuevoGastoClicked(object? sender, EventArgs e)
    {
        if (_navegando) return;
        _navegando = true;
        await Shell.Current.GoToAsync(Rutas.CrearGasto, animate: false);
    }

    private async void OnGastoTapped(object? sender, TappedEventArgs e)
    {
        if (_navegando) return;

        if (sender is Border border && border.BindingContext is Gasto gasto && !string.IsNullOrWhiteSpace(gasto.Id))
        {
            _navegando = true;
            await Shell.Current.GoToAsync($"{Rutas.DetalleGasto}?id={gasto.Id}", animate: false);
        }
    }
}
