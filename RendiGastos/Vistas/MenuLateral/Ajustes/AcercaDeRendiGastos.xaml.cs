using Microsoft.Maui.ApplicationModel;
using RendiGastos.Navegacion;

namespace RendiGastos.Vistas.MenuLateral.Ajustes;

public partial class AcercaDeRendiGastos : ContentPage
{
    private bool _navegando;

    public AcercaDeRendiGastos()
    {
        InitializeComponent();
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        MostrarVersionReal();
    }

    private void MostrarVersionReal()
    {
        try
        {
            var version = AppInfo.Current?.Version;
            if (version is not null)
            {
                // Solo se muestran los componentes válidos (evita valores como -1 de Build)
                string texto = $"v{version.Major}.{version.Minor}";
                if (version.Build > 0)
                {
                    texto = $"{texto}.{version.Build}";
                }
                LblVersion.Text = texto;
                LblVersionValor.Text = texto;
            }
            else
            {
                LblVersion.Text = "Versión no disponible";
                LblVersionValor.Text = "Versión no disponible";
            }
        }
        catch
        {
            LblVersion.Text = "Versión no disponible";
            LblVersionValor.Text = "Versión no disponible";
        }
    }

    private async void OnRegresarTapped(object? sender, TappedEventArgs e)
    {
        if (_navegando || Shell.Current is null)
            return;

        _navegando = true;
        try
        {
            var rutaDestino = (Shell.Current as AppShell)?.RutaAnterior ?? Rutas.RutaInicio;
            await Shell.Current.GoToAsync(rutaDestino, animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ACERCADE] Error al regresar: {ex.Message}");
        }
        finally
        {
            _navegando = false;
        }
    }
}
