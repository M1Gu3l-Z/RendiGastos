using RendiGastos.Modelos.Rendiciones;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Rendiciones;

namespace RendiGastos.Vistas.Rendiciones;

public partial class Rendiciones : ContentPage
{
    private readonly IRendicionServicio _rendicionServicio;
    private bool _navegando = false;

    public Rendiciones(IRendicionServicio rendicionServicio)
    {
        InitializeComponent();
        _rendicionServicio = rendicionServicio ?? throw new ArgumentNullException(nameof(rendicionServicio));
    }

    private void OnAbrirMenuTapped(object? sender, TappedEventArgs e)
    {
        if (Shell.Current is not null)
        {
            Shell.Current.FlyoutIsPresented = true;
        }
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _navegando = false;
        await CargarRendicionesAsync();
    }

    private async Task CargarRendicionesAsync()
    {
        try
        {
            var items = (await _rendicionServicio.ObtenerRendicionesAsync()).ToList();
            decimal suma = items.Sum(r => r.Total);

            LblTotalRendido.Text = $"S/ {suma:N2}";
            LblCantidadRendiciones.Text = $"{items.Count} informe{(items.Count != 1 ? "s" : "")}";

            if (items.Count == 0)
            {
                ListaRendiciones.IsVisible = false;
                BorderVacio.IsVisible = true;
            }
            else
            {
                ListaRendiciones.ItemsSource = items;
                ListaRendiciones.IsVisible = true;
                BorderVacio.IsVisible = false;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al cargar rendiciones: {ex.Message}");
        }
    }

    private async void OnRendicionTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Border border || border.BindingContext is not Rendicion rendicion)
            return;

        string accion = await DisplayActionSheet(
            $"{rendicion.Titulo} (S/ {rendicion.Total:N2})",
            "Cancelar",
            "Eliminar rendición",
            "Enviar a Aprobación",
            "Marcar como Aprobada",
            "Volver a Borrador");

        if (accion == "Enviar a Aprobación")
        {
            rendicion.Estado = "Enviada";
            rendicion.FechaEnvio = DateTime.Now;
            await _rendicionServicio.GuardarRendicionAsync(rendicion);
            await CargarRendicionesAsync();
        }
        else if (accion == "Marcar como Aprobada")
        {
            rendicion.Estado = "Aprobada";
            await _rendicionServicio.GuardarRendicionAsync(rendicion);
            await CargarRendicionesAsync();
        }
        else if (accion == "Volver a Borrador")
        {
            rendicion.Estado = "Borrador";
            await _rendicionServicio.GuardarRendicionAsync(rendicion);
            await CargarRendicionesAsync();
        }
        else if (accion == "Eliminar rendición" && !string.IsNullOrWhiteSpace(rendicion.Id))
        {
            bool confirmar = await DisplayAlert(
                "Eliminar rendición",
                $"¿Estás seguro de eliminar \"{rendicion.Titulo}\"?",
                "Sí, eliminar",
                "Cancelar");

            if (confirmar)
            {
                await _rendicionServicio.EliminarRendicionAsync(rendicion.Id);
                await CargarRendicionesAsync();
            }
        }
    }

    private async void OnNuevaRendicionClicked(object? sender, EventArgs e)
    {
        if (_navegando) return;
        _navegando = true;

        await Shell.Current.GoToAsync(Rutas.CrearRendicion, animate: false);
    }
}
