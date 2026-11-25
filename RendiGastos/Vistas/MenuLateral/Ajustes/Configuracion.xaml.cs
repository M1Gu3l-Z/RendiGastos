using Microsoft.Maui.ApplicationModel;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;
using RendiGastos.Vistas.MenuLateral.Cuenta;

namespace RendiGastos.Vistas.MenuLateral.Ajustes;

public partial class Configuracion : ContentPage
{
    private readonly IAutenticacionServicio _autenticacion;
    private AutenticacionServicio? _authSuscrito;
    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private long _generacionInvalidada;
    private bool _ocupado;
    private bool _sesionInvalidada;

    public Configuracion(IAutenticacionServicio autenticacion, IGastoServicio gastoServicio)
    {
        InitializeComponent();
        _autenticacion = autenticacion ?? throw new ArgumentNullException(nameof(autenticacion));
        ArgumentNullException.ThrowIfNull(gastoServicio);

        Loaded += OnConfiguracionLoaded;
        Unloaded += OnConfiguracionUnloaded;
        SincronizarEstadoSesion();
    }

    private void OnConfiguracionLoaded(object? sender, EventArgs e)
    {
        SuscribirCambiosSesion();
        SincronizarEstadoSesion();
    }

    private void OnConfiguracionUnloaded(object? sender, EventArgs e)
    {
        DesuscribirCambiosSesion();
    }

    protected override void OnAppearing()
    {
        base.OnAppearing();
        SuscribirCambiosSesion();
        SincronizarEstadoSesion();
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
        MainThread.BeginInvokeOnMainThread(() =>
        {
            SincronizarEstadoSesion();
        });
    }

    private (long Generacion, string? Uid) ObtenerInstantaneaSesion()
    {
        if (_autenticacion is AutenticacionServicio authConcreto)
            return authConcreto.ObtenerInstantaneaSesion();

        return (0, ObtenerUidValido());
    }

    private bool EsSesionVigente(long generacionEsperada, string? uidEsperado)
    {
        if (string.IsNullOrWhiteSpace(uidEsperado))
            return false;

        if (_autenticacion is AutenticacionServicio authConcreto)
            return authConcreto.EsSesionVigente(generacionEsperada, uidEsperado);

        return string.Equals(ObtenerUidValido(), uidEsperado, StringComparison.Ordinal);
    }

    private void MarcarSesionInvalidadaLocal(long generacion)
    {
        _sesionInvalidada = true;
        _uidSesionActual = null;
        _generacionSesionActual = generacion;
        if (generacion > _generacionInvalidada)
        {
            _generacionInvalidada = generacion;
        }
    }

    private bool SincronizarEstadoSesion()
    {
        var (generacion, uid) = ObtenerInstantaneaSesion();

        if (_autenticacion is AutenticacionServicio authConcreto)
        {
            if (!authConcreto.EsSesionVigente(generacion, uid))
            {
                MarcarSesionInvalidadaLocal(generacion);
                return false;
            }

            if (_sesionInvalidada && generacion <= _generacionInvalidada)
            {
                return false;
            }

            _generacionSesionActual = generacion;
            _uidSesionActual = uid;
            _sesionInvalidada = false;
            return true;
        }

        if (string.IsNullOrWhiteSpace(uid))
        {
            _sesionInvalidada = true;
            _uidSesionActual = null;
            return false;
        }

        if (_sesionInvalidada && string.Equals(_uidSesionActual, uid, StringComparison.Ordinal))
        {
            return false;
        }

        _uidSesionActual = uid;
        _sesionInvalidada = false;
        return true;
    }

    private string? ObtenerUidValido()
    {
        if (_autenticacion is AutenticacionServicio authConcreto && !authConcreto.TieneSesionValida())
            return null;

        var uid = _autenticacion.ObtenerUidActual();
        if (string.IsNullOrWhiteSpace(uid) ||
            string.Equals(uid, "usuario_local", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return uid;
    }

    private async Task NavegarALoginSeguroAsync()
    {
        try
        {
            if (Shell.Current is not null)
            {
                Shell.Current.FlyoutIsPresented = false;
                await Shell.Current.GoToAsync(Rutas.RutaLogin, animate: false);
                return;
            }
        }
        catch
        {
            // Fallback controlado abajo
        }

        await DisplayAlertAsync(
            "Cerrar sesión",
            "La sesión local se cerró, pero no se pudo redirigir al inicio de sesión. Reinicia la aplicación.",
            "Aceptar");
    }

    private async Task AbrirCuentaAsync(bool contrasena)
    {
        if (_ocupado)
            return;

        _ocupado = true;
        try
        {
            if (!SincronizarEstadoSesion())
            {
                await DisplayAlertAsync("Cuenta", "Inicia sesión para administrar tu cuenta.", "Aceptar");
                await NavegarALoginSeguroAsync();
                return;
            }

            Page pagina = contrasena
                ? new CambiarContrasena(_autenticacion)
                : new EditarPerfil(_autenticacion);
            await Navigation.PushAsync(pagina);
        }
        catch
        {
            if (!SincronizarEstadoSesion())
            {
                await NavegarALoginSeguroAsync();
            }
            else
            {
                await DisplayAlertAsync("Cuenta", "No se pudo abrir esta opción. Vuelve a intentarlo.", "Aceptar");
            }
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
            if (!SincronizarEstadoSesion())
            {
                await NavegarALoginSeguroAsync();
                return;
            }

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
            if (!SincronizarEstadoSesion())
            {
                await NavegarALoginSeguroAsync();
                return;
            }

            var (generacionInicial, uidInicial) = ObtenerInstantaneaSesion();

            bool confirmar = await DisplayAlertAsync(
                "Cerrar sesión",
                "¿Estás seguro de que deseas salir de tu cuenta en este dispositivo?",
                "Sí, salir",
                "Cancelar");

            if (!confirmar)
                return;

            if (!EsSesionVigente(generacionInicial, uidInicial))
            {
                if (!SincronizarEstadoSesion())
                {
                    await NavegarALoginSeguroAsync();
                }
                return;
            }

            bool resultado = await _autenticacion.CerrarSesionAsync();
            bool sesionSigueActiva = ObtenerUidValido() is not null;

            if (sesionSigueActiva)
            {
                await DisplayAlertAsync(
                    "Cerrar sesión",
                    "No se pudo cerrar la sesión activa. Intenta nuevamente.",
                    "Aceptar");
                return;
            }

            MarcarSesionInvalidadaLocal(ObtenerInstantaneaSesion().Generacion);
            if (!resultado)
            {
                await DisplayAlertAsync(
                    "Cerrar sesión",
                    "La sesión se cerró en la aplicación, pero no se pudo confirmar la limpieza completa ni el bloqueo persistente de los datos locales de sesión. Reinicia la aplicación e inicia sesión nuevamente.",
                    "Aceptar");
            }

            await NavegarALoginSeguroAsync();
        }
        catch
        {
            if (!SincronizarEstadoSesion())
            {
                await NavegarALoginSeguroAsync();
            }
            else
            {
                await DisplayAlertAsync(
                    "Cerrar sesión",
                    "Ocurrió un problema al cerrar sesión. Vuelve a intentarlo.",
                    "Aceptar");
            }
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
            if (!SincronizarEstadoSesion())
            {
                await NavegarALoginSeguroAsync();
                return;
            }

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

    protected override bool OnBackButtonPressed() => _ocupado || !SincronizarEstadoSesion() || base.OnBackButtonPressed();
}