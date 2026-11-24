using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;
using RendiGastos.Vistas.MenuLateral.Cuenta;

namespace RendiGastos.Vistas.MenuLateral.Ajustes;

public partial class Configuracion : ContentPage
{
    private readonly IAutenticacionServicio _autenticacion;
    private bool _ocupado;

    public Configuracion(IAutenticacionServicio autenticacion, IGastoServicio gastoServicio)
    {
        InitializeComponent();
        _autenticacion = autenticacion ?? throw new ArgumentNullException(nameof(autenticacion));
        ArgumentNullException.ThrowIfNull(gastoServicio);
    }

    private string? ObtenerUidValido()
    {
        var uid = _autenticacion.ObtenerUidActual();
        if (string.IsNullOrWhiteSpace(uid) ||
            string.Equals(uid, "usuario_local", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return uid;
    }

    private async Task AbrirCuentaAsync(bool contrasena)
    {
        if (_ocupado)
            return;

        _ocupado = true;
        try
        {
            if (ObtenerUidValido() is null)
            {
                await DisplayAlertAsync("Cuenta", "Inicia sesión para administrar tu cuenta.", "Aceptar");
                return;
            }

            Page pagina = contrasena
                ? new CambiarContrasena(_autenticacion)
                : new EditarPerfil(_autenticacion);
            await Navigation.PushAsync(pagina);
        }
        catch
        {
            await DisplayAlertAsync("Cuenta", "No se pudo abrir esta opción. Vuelve a intentarlo.", "Aceptar");
        }
        finally
        {
            _ocupado = false;
        }
    }

    private async void OnPerfilTapped(object? sender, EventArgs e) => await AbrirCuentaAsync(false);

    private async void OnCambiarContrasenaTapped(object? sender, EventArgs e) => await AbrirCuentaAsync(true);

    private async void OnAcercaDeTapped(object? sender, EventArgs e)
    {
        if (_ocupado)
            return;

        _ocupado = true;
        try
        {
            if (Shell.Current is null)
            {
                await DisplayAlertAsync("Acerca de RendiGastos", "No se pudo abrir esta pantalla. Vuelve a intentarlo.", "Aceptar");
                return;
            }

            await Shell.Current.GoToAsync($"//{Rutas.AcercaDeRendiGastos}", animate: false);
        }
        catch
        {
            await DisplayAlertAsync("Acerca de RendiGastos", "No se pudo abrir esta opción. Vuelve a intentarlo.", "Aceptar");
        }
        finally
        {
            _ocupado = false;
        }
    }

    private async void OnCerrarSesionTapped(object? sender, EventArgs e)
    {
        if (_ocupado)
            return;

        _ocupado = true;
        try
        {
            bool confirmar = await DisplayAlertAsync(
                "Cerrar sesión",
                "¿Estás seguro de que deseas salir de tu cuenta en este dispositivo?",
                "Sí, salir",
                "Cancelar");

            if (!confirmar)
                return;

            bool resultado = await _autenticacion.CerrarSesionAsync();
            bool sesionSigueActiva = !string.IsNullOrWhiteSpace(_autenticacion.ObtenerUidActual());

            if (!resultado || sesionSigueActiva)
            {
                await DisplayAlertAsync(
                    "Cerrar sesión",
                    "No se pudo confirmar el cierre completo de la sesión local. Intenta nuevamente.",
                    "Aceptar");
                return;
            }

            if (Shell.Current is null)
            {
                await DisplayAlertAsync(
                    "Cerrar sesión",
                    "La sesión local se cerró, pero no se pudo redirigir al inicio de sesión. Reinicia la aplicación.",
                    "Aceptar");
                return;
            }

            Shell.Current.FlyoutIsPresented = false;
            await Shell.Current.GoToAsync(Rutas.RutaLogin, animate: false);
        }
        catch
        {
            await DisplayAlertAsync(
                "Cerrar sesión",
                "Ocurrió un problema al cerrar sesión. Vuelve a intentarlo.",
                "Aceptar");
        }
        finally
        {
            _ocupado = false;
        }
    }

    private async void OnRegresarInicioTapped(object? sender, EventArgs e)
    {
        if (_ocupado)
            return;

        _ocupado = true;
        try
        {
            if (Shell.Current is null)
                return;

            var rutaDestino = (Shell.Current as AppShell)?.RutaAnterior ?? Rutas.RutaInicio;
            await Shell.Current.GoToAsync(rutaDestino, animate: false);
        }
        catch
        {
            await DisplayAlertAsync("Navegación", "No se pudo regresar a la pantalla anterior. Vuelve a intentarlo.", "Aceptar");
        }
        finally
        {
            _ocupado = false;
        }
    }
}