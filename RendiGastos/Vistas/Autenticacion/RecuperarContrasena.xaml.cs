using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;

namespace RendiGastos.Vistas.Autenticacion;

public partial class RecuperarPassword : ContentPage
{
    private bool _navegando = false;
    private readonly IAutenticacionServicio _autenticacionServicio;

    public RecuperarPassword(IAutenticacionServicio autenticacionServicio)
    {
        InitializeComponent();
        _autenticacionServicio = autenticacionServicio ?? throw new ArgumentNullException(nameof(autenticacionServicio));
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _navegando = false;

        // Limpiar el campo para una nueva consulta
        TxtEmailRecuperar.Text = string.Empty;
        ErrorBorder.IsVisible = false;

        ContenedorRecuperar.Opacity = 0;
        await ContenedorRecuperar.FadeTo(1, 200, Easing.CubicOut);
    }

    // El botón "Enviar" del teclado (ReturnType="Send") ahora también dispara el envío
    private void OnEmailCompleted(object? sender, EventArgs e) => OnEnviarClicked(sender!, e);

    private async void OnEnviarClicked(object sender, EventArgs e)
    {
        if (_navegando) return;

        // Ocultar teclado inmediatamente
        TxtEmailRecuperar.Unfocus();

        string correo = TxtEmailRecuperar.Text?.Trim() ?? string.Empty;

        ErrorBorder.IsVisible = false;

        if (string.IsNullOrWhiteSpace(correo))
        {
            LblError.Text = "Por favor, ingresa tu correo electrónico.";
            ErrorBorder.IsVisible = true;
            return;
        }

        if (!EsCorreoValido(correo))
        {
            LblError.Text = "El formato de correo no es válido.";
            ErrorBorder.IsVisible = true;
            return;
        }

        _navegando = true;

        try
        {
            bool enviado = await _autenticacionServicio.RecuperarContrasenaAsync(correo);

            if (enviado)
            {
                await DisplayAlert(
                    "Enlace enviado",
                    $"Se han enviado las instrucciones de recuperación a:\n{correo}",
                    "Aceptar"
                );

                await Task.Delay(100);
                await ContenedorRecuperar.FadeTo(0, 180, Easing.CubicIn);
                await Shell.Current.GoToAsync(Rutas.RutaLogin);
            }
            else
            {
                LblError.Text = "No se pudo enviar el enlace de recuperación. Verifica tu correo.";
                ErrorBorder.IsVisible = true;
                _navegando = false;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al enviar recuperación: {ex}");
            LblError.Text = "Ocurrió un error. Intenta nuevamente.";
            ErrorBorder.IsVisible = true;
            _navegando = false;
        }
    }

    // Más estricta que "contiene @ y ." (rechaza "@.", "a@b.", espacios, etc.)
    private static bool EsCorreoValido(string correo)
    {
        if (correo.Contains(' ')) return false;

        int arroba = correo.IndexOf('@');
        if (arroba <= 0 || arroba != correo.LastIndexOf('@')) return false;

        string dominio = correo[(arroba + 1)..];
        int punto = dominio.LastIndexOf('.');
        return punto > 0 && punto < dominio.Length - 1;
    }

    private async void OnVolverLoginClicked(object sender, EventArgs e)
    {
        if (_navegando) return;
        _navegando = true;

        try
        {
            // Ocultar teclado antes de retroceder
            TxtEmailRecuperar.Unfocus();
            await Task.Delay(50);

            await ContenedorRecuperar.FadeTo(0, 150, Easing.CubicIn);
            await Shell.Current.GoToAsync(Rutas.RutaLogin);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al volver a Login: {ex}");
            _navegando = false;
            ContenedorRecuperar.Opacity = 1;
        }
    }
}