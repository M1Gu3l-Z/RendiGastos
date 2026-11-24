using RendiGastos.Modelos.Gastos;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Gastos;

namespace RendiGastos.Vistas.Gastos;

public partial class Gastos : ContentPage
{
    private readonly IGastoServicio _gastoServicio;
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
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _navegando = false;
        await CargarGastosAsync();
    }

    private async Task CargarGastosAsync()
    {
        try
        {
            var gastos = (await _gastoServicio.ObtenerGastosAsync()).ToList();
            _todosLosGastos = gastos;
            AplicarFiltros();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al cargar gastos: {ex.Message}");
            MostrarEstadoVacio();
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
