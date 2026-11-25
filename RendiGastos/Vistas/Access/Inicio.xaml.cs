using System.Threading;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;
using RendiGastos.Servicios.Rendiciones;

namespace RendiGastos.Vistas.Access;

public partial class Inicio : ContentPage
{
    private readonly IGastoServicio _gastoServicio;
    private readonly IRendicionServicio _rendicionServicio;
    private readonly IAutenticacionServicio _autenticacion;
    private AutenticacionServicio? _authSuscrito;
    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private long _solicitudCargaId;
    private bool _navegando = false;

    public Inicio(
        IGastoServicio gastoServicio,
        IRendicionServicio rendicionServicio,
        IAutenticacionServicio autenticacion)
    {
        InitializeComponent();
        _gastoServicio = gastoServicio ?? throw new ArgumentNullException(nameof(gastoServicio));
        _rendicionServicio = rendicionServicio ?? throw new ArgumentNullException(nameof(rendicionServicio));
        _autenticacion = autenticacion ?? throw new ArgumentNullException(nameof(autenticacion));

        Loaded += OnInicioLoaded;
        Unloaded += OnInicioUnloaded;
    }

    private void OnInicioLoaded(object? sender, EventArgs e)
    {
        SuscribirCambiosSesion();
    }

    private void OnInicioUnloaded(object? sender, EventArgs e)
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
        if (_autenticacion is AutenticacionServicio authConcreto)
            return authConcreto.ObtenerInstantaneaSesion();

        return (0, _autenticacion.ObtenerUidActual());
    }

    private bool EsSesionVigente(long generacionEsperada, string? uidEsperado)
    {
        if (string.IsNullOrWhiteSpace(uidEsperado))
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

    private void LimpiarEstadoVisual()
    {
        LblSaludo.Text = "¡Hola!";
        LblTotalMonto.Text = "S/ 0.00";
        LblTotalPendientes.Text = "0";
        LblTotalRendiciones.Text = "0";
        ListaRecientes.ItemsSource = null;
        ListaRecientes.IsVisible = false;
        BorderVacio.IsVisible = true;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _navegando = false;
        PanelContenido.Opacity = 1;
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

        await ActualizarSaludoUsuarioAsync(generacion, uid!, cargaId);
        await CargarMetricasAsync(generacion, uid!, cargaId);
    }

    private async Task ActualizarSaludoUsuarioAsync(long generacion, string uid, long cargaId)
    {
        try
        {
            var correo = await SecureStorage.GetAsync("firebase_email");
            if (!EsCargaVigente(generacion, uid, cargaId))
                return;

            if (!string.IsNullOrWhiteSpace(correo))
            {
                var nombreGuardado = Preferences.Get($"nombre_usuario_{correo.ToLowerInvariant()}", string.Empty);
                var nombreMostrar = !string.IsNullOrWhiteSpace(nombreGuardado)
                    ? nombreGuardado.Split(' ')[0]
                    : correo.Split('@')[0];
                LblSaludo.Text = $"¡Hola, {nombreMostrar}!";
            }
            else
            {
                LblSaludo.Text = "¡Hola!";
            }
        }
        catch
        {
            if (EsCargaVigente(generacion, uid, cargaId))
            {
                LblSaludo.Text = "¡Hola!";
            }
        }
    }

    private async Task CargarMetricasAsync(long generacion, string uid, long cargaId)
    {
        try
        {
            var gastosTask = _gastoServicio.ObtenerGastosAsync();
            var rendicionesTask = _rendicionServicio.ObtenerRendicionesAsync();
            await Task.WhenAll(gastosTask, rendicionesTask);

            if (!EsCargaVigente(generacion, uid, cargaId))
                return;

            var gastos = gastosTask.Result
                .Where(g => string.Equals(g.UsuarioId, uid, StringComparison.Ordinal))
                .ToList();
            var rendiciones = rendicionesTask.Result
                .Where(r => string.Equals(r.UsuarioId, uid, StringComparison.Ordinal))
                .ToList();

            decimal total = gastos.Sum(g => g.Monto);
            int pendientes = gastos.Count(g =>
                string.Equals(g.Estado, "Pendiente", StringComparison.OrdinalIgnoreCase));

            LblTotalMonto.Text = $"S/ {total:N2}";
            LblTotalPendientes.Text = pendientes.ToString();
            LblTotalRendiciones.Text = rendiciones.Count.ToString();

            var recientes = gastos.Take(5).ToList();
            if (recientes.Count > 0)
            {
                ListaRecientes.ItemsSource = recientes;
                ListaRecientes.IsVisible = true;
                BorderVacio.IsVisible = false;
            }
            else
            {
                ListaRecientes.ItemsSource = null;
                ListaRecientes.IsVisible = false;
                BorderVacio.IsVisible = true;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al cargar métricas: {ex.Message}");
            if (EsCargaVigente(generacion, uid, cargaId))
            {
                ListaRecientes.ItemsSource = null;
                ListaRecientes.IsVisible = false;
                BorderVacio.IsVisible = true;
            }
        }
    }

    private void OnAbrirMenuTapped(object? sender, TappedEventArgs e)
    {
        if (Shell.Current is not null)
        {
            Shell.Current.FlyoutIsPresented = true;
        }
    }

    private async void OnIrAScanitClicked(object? sender, EventArgs e)
    {
        if (_navegando) return;
        _navegando = true;
        await Shell.Current.GoToAsync(Rutas.RutaScanit, animate: false);
    }

    private async void OnNuevaRendicionClicked(object? sender, EventArgs e)
    {
        if (_navegando) return;
        _navegando = true;
        await Shell.Current.GoToAsync(Rutas.CrearRendicion, animate: false);
    }

    private async void OnNuevoGastoClicked(object? sender, EventArgs e)
    {
        if (_navegando) return;
        _navegando = true;
        await Shell.Current.GoToAsync(Rutas.CrearGasto, animate: false);
    }

    private async void OnGastoRecienteTapped(object? sender, TappedEventArgs e)
    {
        if (_navegando) return;

        if (sender is Border border && border.BindingContext is Gasto gasto && !string.IsNullOrWhiteSpace(gasto.Id))
        {
            _navegando = true;
            await Shell.Current.GoToAsync($"{Rutas.DetalleGasto}?id={gasto.Id}", animate: false);
        }
    }

    private async void OnCerrarSesionClicked(object? sender, EventArgs e)
    {
        if (_navegando) return;

        bool confirmar = await DisplayAlert("Cerrar Sesión", "¿Estás seguro de que deseas salir?", "Sí, salir", "Cancelar");
        if (confirmar)
        {
            _navegando = true;
            try
            {
                await _autenticacion.CerrarSesionAsync();
                Interlocked.Increment(ref _solicitudCargaId);
                LimpiarEstadoVisual();
                await Shell.Current.GoToAsync(Rutas.RutaLogin, animate: false);
            }
            finally
            {
                _navegando = false;
            }
        }
    }
}
