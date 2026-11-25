using System.ComponentModel;
using System.Threading;
using Microsoft.Maui.ApplicationModel;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Vistas.MenuLateral.Cuenta;

namespace RendiGastos.Vistas.MenuLateral.Menu;

public partial class MenuLateral : ContentView
{
    private string _rutaActiva = Rutas.Inicio;
    private Shell? _shellSuscrito;
    private AutenticacionServicio? _authSuscrito;
    private long _solicitudPerfilId;
    private bool _navegando;

    public MenuLateral()
    {
        InitializeComponent();
        ActualizarEstadoActivo(_rutaActiva);
        MostrarVersionMenu();
        Loaded += OnMenuLateralLoaded;
        Unloaded += OnMenuLateralUnloaded;
    }

    private async void OnMenuLateralLoaded(object? sender, EventArgs e)
    {
        MostrarVersionMenu();
        SuscribirAutenticacion();
        await CargarUsuarioActualAsync();

        var shellActual = Shell.Current;
        if (shellActual is not null)
        {
            if (!ReferenceEquals(_shellSuscrito, shellActual))
            {
                DesuscribirShell();
                _shellSuscrito = shellActual;
                _shellSuscrito.Navigated += OnShellNavigated;
                _shellSuscrito.PropertyChanged += OnShellPropertyChanged;
            }
            SincronizarRutaDesdeShell();
        }
    }

    private void OnMenuLateralUnloaded(object? sender, EventArgs e)
    {
        DesuscribirShell();
        DesuscribirAutenticacion();
    }

    private void SuscribirAutenticacion()
    {
        var authConcreto = ObtenerServicioAutenticacion() as AutenticacionServicio
                           ?? AutenticacionServicio.InstanciaActiva;
        if (authConcreto is null || ReferenceEquals(_authSuscrito, authConcreto))
            return;

        DesuscribirAutenticacion();
        _authSuscrito = authConcreto;
        _authSuscrito.SesionCambiada += OnSesionCambiada;
    }

    private void DesuscribirAutenticacion()
    {
        if (_authSuscrito is not null)
        {
            _authSuscrito.SesionCambiada -= OnSesionCambiada;
            _authSuscrito = null;
        }
    }

    private void OnSesionCambiada()
    {
        Interlocked.Increment(ref _solicitudPerfilId);

        MainThread.BeginInvokeOnMainThread(() =>
        {
            var auth = ObtenerServicioAutenticacion();
            var sesionActiva = auth is AutenticacionServicio authConcreto
                ? authConcreto.TieneSesionValida()
                : !string.IsNullOrWhiteSpace(auth?.ObtenerUidActual());

            if (!sesionActiva)
            {
                MostrarEstadoNeutroUsuario();
                ActualizarEstadoActivo(Rutas.Inicio);
            }
            else
            {
                _ = CargarUsuarioActualAsync();
            }
        });
    }

    private void DesuscribirShell()
    {
        if (_shellSuscrito is not null)
        {
            _shellSuscrito.Navigated -= OnShellNavigated;
            _shellSuscrito.PropertyChanged -= OnShellPropertyChanged;
            _shellSuscrito = null;
        }
    }

    private void OnShellNavigated(object? sender, ShellNavigatedEventArgs e)
    {
        var ubicacion = Shell.Current?.CurrentState?.Location?.OriginalString ?? string.Empty;
        if (ubicacion.Contains(Rutas.Login, StringComparison.OrdinalIgnoreCase))
        {
            Interlocked.Increment(ref _solicitudPerfilId);
            MostrarEstadoNeutroUsuario();
            ActualizarEstadoActivo(Rutas.Inicio);
            return;
        }

        SincronizarRutaDesdeShell();
    }

    private void OnShellPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(Shell.FlyoutIsPresented) && Shell.Current?.FlyoutIsPresented == true)
        {
            _ = CargarUsuarioActualAsync();
        }
    }

    private void MostrarVersionMenu()
    {
        try
        {
            var version = AppInfo.Current?.VersionString;
            LblVersionMenu.Text = !string.IsNullOrWhiteSpace(version)
                ? $"RendiGastos v{version} · INTAI S.A.C."
                : "RendiGastos · INTAI S.A.C.";
        }
        catch
        {
            LblVersionMenu.Text = "RendiGastos · INTAI S.A.C.";
        }
    }

    private void SincronizarRutaDesdeShell()
    {
        var ubicacion = Shell.Current?.CurrentState?.Location?.OriginalString ?? string.Empty;

        if (ubicacion.Contains(Rutas.Gastos, StringComparison.OrdinalIgnoreCase))
            ActualizarEstadoActivo(Rutas.Gastos);
        else if (ubicacion.Contains(Rutas.Scanit, StringComparison.OrdinalIgnoreCase))
            ActualizarEstadoActivo(Rutas.Scanit);
        else if (ubicacion.Contains(Rutas.Rendiciones, StringComparison.OrdinalIgnoreCase))
            ActualizarEstadoActivo(Rutas.Rendiciones);
        else if (ubicacion.Contains(Rutas.Configuracion, StringComparison.OrdinalIgnoreCase))
            ActualizarEstadoActivo(Rutas.Configuracion);
        else if (ubicacion.Contains(Rutas.AcercaDeRendiGastos, StringComparison.OrdinalIgnoreCase))
            ActualizarEstadoActivo(Rutas.AcercaDeRendiGastos);
        else if (ubicacion.Contains(Rutas.Inicio, StringComparison.OrdinalIgnoreCase))
            ActualizarEstadoActivo(Rutas.Inicio);
    }

    private void MostrarEstadoNeutroUsuario()
    {
        LblNombreUsuario.Text = string.Empty;
        LblNombreUsuario.IsVisible = false;
        LblCorreoUsuario.Text = "Usuario corporativo";
        LblInicialUsuario.Text = "U";
    }

    private async Task CargarUsuarioActualAsync()
    {
        var solicitudId = Interlocked.Increment(ref _solicitudPerfilId);
        try
        {
            var auth = ObtenerServicioAutenticacion();
            var authConcreto = auth as AutenticacionServicio ?? AutenticacionServicio.InstanciaActiva;
            long generacionSesion = 0;
            string? uidActual;

            if (authConcreto is not null)
            {
                (generacionSesion, uidActual) = authConcreto.ObtenerInstantaneaSesion();
                if (!authConcreto.EsSesionVigente(generacionSesion, uidActual))
                {
                    MostrarEstadoNeutroUsuario();
                    return;
                }
            }
            else
            {
                uidActual = auth?.ObtenerUidActual();
                if (string.IsNullOrWhiteSpace(uidActual))
                {
                    MostrarEstadoNeutroUsuario();
                    return;
                }
            }

            var correo = await SecureStorage.GetAsync("firebase_email");

            if (solicitudId != Volatile.Read(ref _solicitudPerfilId))
                return;

            if (authConcreto is not null)
            {
                if (!authConcreto.EsSesionVigente(generacionSesion, uidActual))
                {
                    MostrarEstadoNeutroUsuario();
                    return;
                }
            }
            else if (!string.Equals(auth?.ObtenerUidActual(), uidActual, StringComparison.Ordinal))
            {
                MostrarEstadoNeutroUsuario();
                return;
            }

            if (!string.IsNullOrWhiteSpace(correo))
            {
                var correoLimpio = correo.Trim();
                var nombreGuardado = Preferences.Get($"nombre_usuario_{correoLimpio.ToLowerInvariant()}", string.Empty)?.Trim();
                bool tieneNombreReal = !string.IsNullOrWhiteSpace(nombreGuardado) &&
                                       !string.Equals(nombreGuardado, correoLimpio, StringComparison.OrdinalIgnoreCase);

                LblNombreUsuario.Text = tieneNombreReal ? nombreGuardado : string.Empty;
                LblNombreUsuario.IsVisible = tieneNombreReal;
                LblCorreoUsuario.Text = correoLimpio;
                LblInicialUsuario.Text = (tieneNombreReal ? nombreGuardado! : correoLimpio)[0].ToString().ToUpperInvariant();
            }
            else
            {
                MostrarEstadoNeutroUsuario();
            }
        }
        catch
        {
            if (solicitudId == Volatile.Read(ref _solicitudPerfilId))
            {
                MostrarEstadoNeutroUsuario();
            }
        }
    }

    private void ActualizarEstadoActivo(string ruta)
    {
        _rutaActiva = ruta;

        ConfigurarItem(ItemInicio, LblTituloInicio, string.Equals(ruta, Rutas.Inicio, StringComparison.OrdinalIgnoreCase));
        ConfigurarItem(ItemGastos, LblTituloGastos, string.Equals(ruta, Rutas.Gastos, StringComparison.OrdinalIgnoreCase));
        ConfigurarItem(ItemScanit, LblTituloScanit, string.Equals(ruta, Rutas.Scanit, StringComparison.OrdinalIgnoreCase));
        ConfigurarItem(ItemRendiciones, LblTituloRendiciones, string.Equals(ruta, Rutas.Rendiciones, StringComparison.OrdinalIgnoreCase));
        ConfigurarItem(ItemConfiguracion, LblTituloConfiguracion, string.Equals(ruta, Rutas.Configuracion, StringComparison.OrdinalIgnoreCase));
        ConfigurarItem(ItemAcercaDe, LblTituloAcercaDe, string.Equals(ruta, Rutas.AcercaDeRendiGastos, StringComparison.OrdinalIgnoreCase));
    }

    private static void ConfigurarItem(Border contenedor, Label titulo, bool activo)
    {
        contenedor.BackgroundColor = Color.FromArgb(activo ? "#F0F9FF" : "#FFFFFF");
        contenedor.Stroke = Color.FromArgb(activo ? "#1995C9" : "#E5EAF0");
        contenedor.StrokeThickness = activo ? 1.5 : 1;
        titulo.TextColor = Color.FromArgb(activo ? "#176B87" : "#173847");
    }

    private IAutenticacionServicio? ObtenerServicioAutenticacion()
    {
        return Handler?.MauiContext?.Services.GetService<IAutenticacionServicio>()
               ?? IPlatformApplication.Current?.Services?.GetService<IAutenticacionServicio>()
               ?? AutenticacionServicio.InstanciaActiva;
    }

    private async Task NavegarAsync(string ruta)
    {
        if (_navegando || Shell.Current is null)
            return;

        _navegando = true;
        try
        {
            ActualizarEstadoActivo(ruta);
            Shell.Current.FlyoutIsPresented = false;
            await Shell.Current.GoToAsync($"//{ruta}", animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MENULATERAL] Error navegando a {ruta}: {ex.Message}");
        }
        finally
        {
            _navegando = false;
        }
    }

    private async Task NavegarRelativaAsync(string ruta)
    {
        if (_navegando || Shell.Current is null)
            return;

        _navegando = true;
        try
        {
            Shell.Current.FlyoutIsPresented = false;
            await Shell.Current.GoToAsync(ruta, animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MENULATERAL] Error navegando a {ruta}: {ex.Message}");
        }
        finally
        {
            _navegando = false;
        }
    }

    private async void OnInicioTapped(object? sender, TappedEventArgs e) => await NavegarAsync(Rutas.Inicio);
    private async void OnGastosTapped(object? sender, TappedEventArgs e) => await NavegarAsync(Rutas.Gastos);
    private async void OnScanitTapped(object? sender, TappedEventArgs e) => await NavegarAsync(Rutas.Scanit);
    private async void OnRendicionesTapped(object? sender, TappedEventArgs e) => await NavegarAsync(Rutas.Rendiciones);

    private async void OnConfiguracionTapped(object? sender, TappedEventArgs e) => await NavegarAsync(Rutas.Configuracion);

    private async void OnAcercaDeTapped(object? sender, TappedEventArgs e) => await NavegarAsync(Rutas.AcercaDeRendiGastos);

    private async void OnNuevoGastoTapped(object? sender, TappedEventArgs e) => await NavegarRelativaAsync(Rutas.CrearGasto);

    private async void OnNuevaRendicionTapped(object? sender, TappedEventArgs e) => await NavegarRelativaAsync(Rutas.CrearRendicion);

    private async void OnPerfilUsuarioTapped(object? sender, TappedEventArgs e)
    {
        if (_navegando || Shell.Current is null)
            return;

        _navegando = true;
        try
        {
            var authService = ObtenerServicioAutenticacion();
            if (authService is null)
            {
                await Shell.Current.DisplayAlertAsync("Perfil", "No se pudo acceder al servicio de cuenta.", "Aceptar");
                return;
            }

            if (string.IsNullOrWhiteSpace(authService.ObtenerUidActual()))
            {
                await Shell.Current.DisplayAlertAsync("Cuenta", "Inicia sesión para administrar tu cuenta.", "Aceptar");
                return;
            }

            Shell.Current.FlyoutIsPresented = false;
            await Shell.Current.Navigation.PushAsync(new EditarPerfil(authService));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MENULATERAL] Error abriendo perfil: {ex.Message}");
        }
        finally
        {
            _navegando = false;
        }
    }

    private async void OnCerrarSesionTapped(object? sender, TappedEventArgs e)
    {
        if (_navegando || Shell.Current is null)
            return;

        _navegando = true;
        try
        {
            bool confirmar = await Shell.Current.DisplayAlertAsync(
                "Cerrar sesión", "¿Estás seguro de que deseas salir?", "Sí, salir", "Cancelar");

            if (!confirmar)
                return;

            var authService = ObtenerServicioAutenticacion();
            if (authService is null)
            {
                await Shell.Current.DisplayAlertAsync(
                    "Cerrar sesión", "No se pudo acceder al servicio de autenticación. Intenta nuevamente.", "Aceptar");
                return;
            }

            await authService.CerrarSesionAsync();
            Interlocked.Increment(ref _solicitudPerfilId);
            MostrarEstadoNeutroUsuario();
            ActualizarEstadoActivo(Rutas.Inicio);
            Shell.Current.FlyoutIsPresented = false;
            await Shell.Current.GoToAsync(Rutas.RutaLogin, animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MENULATERAL] Error cerrando sesión: {ex.Message}");
        }
        finally
        {
            _navegando = false;
        }
    }
}
