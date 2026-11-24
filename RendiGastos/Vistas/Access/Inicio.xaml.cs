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
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _navegando = false;
        PanelContenido.Opacity = 1;

        await ActualizarSaludoUsuarioAsync();
        await CargarMetricasAsync();
    }

    private async Task ActualizarSaludoUsuarioAsync()
    {
        try
        {
            var correo = await SecureStorage.GetAsync("firebase_email");
            if (!string.IsNullOrWhiteSpace(correo))
            {
                var nombreGuardado = Preferences.Get($"nombre_usuario_{correo.ToLowerInvariant()}", string.Empty);
                var nombreMostrar = !string.IsNullOrWhiteSpace(nombreGuardado)
                    ? nombreGuardado.Split(' ')[0]
                    : correo.Split('@')[0];
                LblSaludo.Text = $"¡Hola, {nombreMostrar}!";
            }
        }
        catch
        {
            // Mantener saludo por defecto
        }
    }

    private async Task CargarMetricasAsync()
    {
        try
        {
            var gastosTask = _gastoServicio.ObtenerGastosAsync();
            var rendicionesTask = _rendicionServicio.ObtenerRendicionesAsync();
            await Task.WhenAll(gastosTask, rendicionesTask);

            var gastos = gastosTask.Result.ToList();
            var rendiciones = rendicionesTask.Result.ToList();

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
                ListaRecientes.IsVisible = false;
                BorderVacio.IsVisible = true;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al cargar métricas: {ex.Message}");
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
            await _autenticacion.CerrarSesionAsync();
            await Shell.Current.GoToAsync(Rutas.RutaLogin, animate: false);
        }
    }
}
