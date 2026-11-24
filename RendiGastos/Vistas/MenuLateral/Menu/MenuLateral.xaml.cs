using System.ComponentModel;
using Microsoft.Maui.ApplicationModel;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Vistas.MenuLateral.Cuenta;

namespace RendiGastos.Vistas.MenuLateral.Menu;

public partial class MenuLateral : ContentView
{
    private string _rutaActiva = Rutas.Inicio;
    private Shell? _shellSuscrito;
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

    private async Task CargarUsuarioActualAsync()
    {
        try
        {
            var correo = await SecureStorage.GetAsync("firebase_email");
            if (string.IsNullOrWhiteSpace(correo))
            {
                correo = Preferences.Get("usuario_recordado", string.Empty);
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
                LblNombreUsuario.Text = string.Empty;
                LblNombreUsuario.IsVisible = false;
                LblCorreoUsuario.Text = "Usuario corporativo";
                LblInicialUsuario.Text = "U";
            }
        }
        catch
        {
            // Ignorar si SecureStorage aún no está disponible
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
               ?? IPlatformApplication.Current?.Services?.GetService<IAutenticacionServicio>();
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
