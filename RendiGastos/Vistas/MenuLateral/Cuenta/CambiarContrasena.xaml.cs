using RendiGastos.Servicios.Autenticacion;

namespace RendiGastos.Vistas.MenuLateral.Cuenta;

public partial class CambiarContrasena : ContentPage
{
    private readonly IAutenticacionServicio _servicio;
    private bool _ocupado;

    public CambiarContrasena(IAutenticacionServicio servicio)
    {
        InitializeComponent();
        _servicio = servicio;
    }

    private void OnToggleActualClicked(object? sender, EventArgs e)
    {
        TxtActual.IsPassword = !TxtActual.IsPassword;
        BtnToggleActual.Text = TxtActual.IsPassword ? "Mostrar" : "Ocultar";
    }

    private void OnToggleNuevaClicked(object? sender, EventArgs e)
    {
        TxtNueva.IsPassword = !TxtNueva.IsPassword;
        BtnToggleNueva.Text = TxtNueva.IsPassword ? "Mostrar" : "Ocultar";
    }

    private void OnToggleConfirmarClicked(object? sender, EventArgs e)
    {
        TxtConfirmar.IsPassword = !TxtConfirmar.IsPassword;
        BtnToggleConfirmar.Text = TxtConfirmar.IsPassword ? "Mostrar" : "Ocultar";
    }

    private async void OnGuardarClicked(object? sender, EventArgs e)
    {
        if (_ocupado) return;

        var actual = TxtActual.Text ?? string.Empty;
        var nueva = TxtNueva.Text ?? string.Empty;
        var confirmar = TxtConfirmar.Text ?? string.Empty;

        if (string.IsNullOrWhiteSpace(actual) ||
            string.IsNullOrWhiteSpace(nueva) ||
            string.IsNullOrWhiteSpace(confirmar))
        {
            await DisplayAlertAsync("Campos requeridos", "Por favor completa todos los campos.", "Aceptar");
            return;
        }

        if (nueva.Length < 6)
        {
            await DisplayAlertAsync("Contraseña demasiado corta", "La nueva contraseña debe tener al menos 6 caracteres.", "Aceptar");
            return;
        }

        if (actual == nueva)
        {
            await DisplayAlertAsync("Contraseña igual", "La nueva contraseña debe ser diferente de la actual.", "Aceptar");
            return;
        }

        if (nueva != confirmar)
        {
            await DisplayAlertAsync("Contraseñas no coinciden", "La confirmación no coincide con la nueva contraseña.", "Aceptar");
            return;
        }

        _ocupado = true;
        BtnGuardar.IsEnabled = false;
        TxtActual.IsEnabled = false;
        TxtNueva.IsEnabled = false;
        TxtConfirmar.IsEnabled = false;

        try
        {
            var resultado = await _servicio.CambiarContrasenaAsync(actual, nueva);
            await DisplayAlertAsync(resultado.exito ? "Contraseña actualizada" : "No se pudo cambiar", resultado.mensaje, "Aceptar");

            if (resultado.exito)
            {
                TxtActual.Text = string.Empty;
                TxtNueva.Text = string.Empty;
                TxtConfirmar.Text = string.Empty;
                await Navigation.PopAsync();
            }
        }
        catch
        {
            await DisplayAlertAsync("Seguridad", "No se pudo completar la operación. Verifica tu conexión e intenta nuevamente.", "Aceptar");
        }
        finally
        {
            _ocupado = false;
            BtnGuardar.IsEnabled = true;
            TxtActual.IsEnabled = true;
            TxtNueva.IsEnabled = true;
            TxtConfirmar.IsEnabled = true;
        }
    }

    private async void OnVolverClicked(object? sender, EventArgs e)
    {
        await Navigation.PopAsync();
    }
}