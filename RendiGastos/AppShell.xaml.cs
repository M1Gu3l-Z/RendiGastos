using Microsoft.Extensions.DependencyInjection;
using Microsoft.Maui.ApplicationModel;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Vistas.Autenticacion;

namespace RendiGastos;

public partial class AppShell : Shell
{
    private bool _redirigiendoALogin;
    private bool _limpiandoPilas;
    private bool _limpiezaPilasPendiente;
    private string _rutaAnterior = Rutas.RutaInicio;
    private AutenticacionServicio? _authSuscrito;

    public string RutaAnterior => _rutaAnterior;

    public AppShell()
    {
        InitializeComponent();

        Routing.RegisterRoute(Rutas.Registro, typeof(Registro));
        Routing.RegisterRoute(Rutas.RecuperarPassword, typeof(RecuperarPassword));
        Routing.RegisterRoute(Rutas.CrearRendicion, typeof(Vistas.Rendiciones.CrearRendicion));
        Routing.RegisterRoute(Rutas.DetalleRendicion, typeof(Vistas.Rendiciones.DetalleRendicion));
        Routing.RegisterRoute(Rutas.CrearGasto, typeof(Vistas.Gastos.CrearGasto));
        Routing.RegisterRoute(Rutas.DetalleGasto, typeof(Vistas.Gastos.DetalleGasto));
        Routing.RegisterRoute(Vistas.Gastos.VisorComprobante.RutaNavegacion, typeof(Vistas.Gastos.VisorComprobante));

        Loaded += OnShellLoaded;
        Unloaded += OnShellUnloaded;
        SuscribirCambiosSesion();
    }

    private void OnShellLoaded(object? sender, EventArgs e)
    {
        SuscribirCambiosSesion();
    }

    private void OnShellUnloaded(object? sender, EventArgs e)
    {
        DesuscribirCambiosSesion();
    }

    private void SuscribirCambiosSesion()
    {
        var auth = ObtenerAutenticacionConcreta();
        if (auth is null || ReferenceEquals(_authSuscrito, auth))
            return;

        DesuscribirCambiosSesion();
        _authSuscrito = auth;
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
        _rutaAnterior = Rutas.RutaInicio;
        _limpiezaPilasPendiente = true;

        MainThread.BeginInvokeOnMainThread(async () =>
        {
            await LimpiarPilasPrivadasAsync();
        });
    }

    protected override void OnNavigated(ShellNavigatedEventArgs args)
    {
        base.OnNavigated(args);

        if (_limpiezaPilasPendiente)
        {
            MainThread.BeginInvokeOnMainThread(async () =>
            {
                await LimpiarPilasPrivadasAsync();
            });
        }
    }

    private static bool EsSeccionPublica(ShellSection section)
    {
        if (string.Equals(section.Route, Rutas.Login, StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (var content in section.Items)
        {
            if (string.Equals(content.Route, Rutas.Login, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static bool EsPaginaPublica(Page? page)
    {
        return page is Login || page is Registro || page is RecuperarPassword;
    }

    private async Task LimpiarPilasPrivadasAsync()
    {
        if (_limpiandoPilas)
            return;

        _limpiandoPilas = true;
        try
        {
            _rutaAnterior = Rutas.RutaInicio;

            if (!TieneSesionActivaValida())
            {
                FlyoutIsPresented = false;
            }

            // 1. Limpiar modales privados en la navegación raíz del Shell.
            await LimpiarModalesPrivadosAsync(Navigation);

            // 2. Limpiar NavigationStack y ModalStack de cada sección privada (pestañas y rutas del menú).
            bool quedaronPaginasPrivadas = false;
            foreach (var shellItem in Items.ToList())
            {
                foreach (var section in shellItem.Items.ToList())
                {
                    if (EsSeccionPublica(section))
                        continue;

                    await LimpiarModalesPrivadosAsync(section.Navigation);

                    if (section.Navigation?.NavigationStack is not { Count: > 1 })
                        continue;

                    try
                    {
                        await section.Navigation.PopToRootAsync(animated: false);
                    }
                    catch
                    {
                        // Si la sección está inactiva o en transición, remover páginas explícitamente abajo.
                    }

                    var stackRestante = section.Navigation.NavigationStack;
                    for (int i = stackRestante.Count - 1; i >= 1; i--)
                    {
                        var page = stackRestante[i];
                        if (page is null || EsPaginaPublica(page))
                            continue;

                        try
                        {
                            section.Navigation.RemovePage(page);
                        }
                        catch
                        {
                            quedaronPaginasPrivadas = true;
                        }
                    }

                    if (section.Navigation.NavigationStack.Count > 1)
                    {
                        quedaronPaginasPrivadas = true;
                    }
                }
            }

            // 3. Limpiar cualquier página privada apilada directamente en Shell.Navigation.
            if (Navigation?.NavigationStack is { Count: > 1 })
            {
                var stackRaiz = Navigation.NavigationStack;
                for (int i = stackRaiz.Count - 1; i >= 1; i--)
                {
                    var page = stackRaiz[i];
                    if (page is null || EsPaginaPublica(page))
                        continue;

                    try
                    {
                        Navigation.RemovePage(page);
                    }
                    catch
                    {
                        quedaronPaginasPrivadas = true;
                    }
                }
            }

            _limpiezaPilasPendiente = quedaronPaginasPrivadas;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[APPSHELL] Error limpiando pilas privadas: {ex.Message}");
        }
        finally
        {
            _limpiandoPilas = false;
        }
    }

    private static async Task LimpiarModalesPrivadosAsync(INavigation? navigation)
    {
        if (navigation is null)
            return;

        int guard = 0;
        while (navigation.ModalStack is { Count: > 0 } && guard < 16)
        {
            guard++;
            var topModal = navigation.ModalStack[^1];
            if (EsPaginaPublica(topModal))
                break;

            try
            {
                await navigation.PopModalAsync(animated: false);
            }
            catch
            {
                break;
            }
        }
    }

    private static AutenticacionServicio? ObtenerAutenticacionConcreta()
    {
        return IPlatformApplication.Current?.Services?.GetService<IAutenticacionServicio>() as AutenticacionServicio
               ?? AutenticacionServicio.InstanciaActiva;
    }

    protected override void OnNavigating(ShellNavigatingEventArgs args)
    {
        base.OnNavigating(args);

        if (_authSuscrito is null)
        {
            SuscribirCambiosSesion();
        }

        var destino = args.Target?.Location?.OriginalString ?? string.Empty;
        var origen = args.Current?.Location?.OriginalString ?? CurrentState?.Location?.OriginalString ?? string.Empty;

        if (!EsRutaPublica(destino, origen) && !TieneSesionActivaValida())
        {
            _rutaAnterior = Rutas.RutaInicio;
            _limpiezaPilasPendiente = true;

            if (args.CanCancel)
            {
                args.Cancel();
            }

            FlyoutIsPresented = false;

            bool yaEnLogin = origen.Equals(Rutas.RutaLogin, StringComparison.OrdinalIgnoreCase) ||
                             origen.Equals(Rutas.Login, StringComparison.OrdinalIgnoreCase) ||
                             origen.EndsWith("/Login", StringComparison.OrdinalIgnoreCase);

            if (!yaEnLogin && !_redirigiendoALogin)
            {
                _redirigiendoALogin = true;
                Dispatcher.Dispatch(async () =>
                {
                    try
                    {
                        await LimpiarPilasPrivadasAsync();
                        await GoToAsync(Rutas.RutaLogin, animate: false);
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[APPSHELL] Error redirigiendo a Login: {ex.Message}");
                    }
                    finally
                    {
                        _redirigiendoALogin = false;
                    }
                });
            }

            return;
        }

        if (EsRutaLogin(destino))
        {
            _rutaAnterior = Rutas.RutaInicio;
            _limpiezaPilasPendiente = true;
            return;
        }

        if (destino.EndsWith("/Menu", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(destino, "Menu", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(destino, "//Menu", StringComparison.OrdinalIgnoreCase))
        {
            if (args.CanCancel)
            {
                args.Cancel();
            }

            Dispatcher.Dispatch(() =>
            {
                FlyoutIsPresented = true;
            });
            return;
        }

        if ((destino.Contains(Rutas.AcercaDeRendiGastos, StringComparison.OrdinalIgnoreCase) ||
             destino.Contains(Rutas.Configuracion, StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrWhiteSpace(origen))
        {
            if (origen.Contains(Rutas.Gastos, StringComparison.OrdinalIgnoreCase))
                _rutaAnterior = Rutas.RutaGastos;
            else if (origen.Contains(Rutas.Scanit, StringComparison.OrdinalIgnoreCase))
                _rutaAnterior = Rutas.RutaScanit;
            else if (origen.Contains(Rutas.Rendiciones, StringComparison.OrdinalIgnoreCase))
                _rutaAnterior = Rutas.RutaRendiciones;
            else if (origen.Contains(Rutas.Inicio, StringComparison.OrdinalIgnoreCase))
                _rutaAnterior = Rutas.RutaInicio;
        }
    }

    private static bool EsRutaLogin(string destino)
    {
        if (string.IsNullOrWhiteSpace(destino))
            return false;

        var rutaLimpia = destino.Split('?')[0].Trim();
        var segmentos = rutaLimpia.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segmentos.Length == 0)
            return false;

        return string.Equals(segmentos[^1], Rutas.Login, StringComparison.OrdinalIgnoreCase);
    }

    public static bool EsRutaPublica(string destino, string origen = "")
    {
        if (string.IsNullOrWhiteSpace(destino))
            return true;

        var rutaLimpia = destino.Split('?')[0].Trim();

        if (string.Equals(rutaLimpia, "..", StringComparison.Ordinal))
        {
            return origen.Contains(Rutas.Login, StringComparison.OrdinalIgnoreCase) ||
                   origen.Contains(Rutas.Registro, StringComparison.OrdinalIgnoreCase) ||
                   origen.Contains(Rutas.RecuperarPassword, StringComparison.OrdinalIgnoreCase);
        }

        var segmentos = rutaLimpia.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segmentos.Length == 0)
            return true;

        var ultimoSegmento = segmentos[^1];
        return string.Equals(ultimoSegmento, Rutas.Login, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ultimoSegmento, Rutas.Registro, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(ultimoSegmento, Rutas.RecuperarPassword, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TieneSesionActivaValida()
    {
        var servicio = IPlatformApplication.Current?.Services?.GetService<IAutenticacionServicio>()
                       ?? AutenticacionServicio.InstanciaActiva;

        if (servicio is AutenticacionServicio authConcreto)
        {
            return authConcreto.TieneSesionValida();
        }

        if (servicio is not null)
        {
            var uid = servicio.ObtenerUidActual();
            return !string.IsNullOrWhiteSpace(uid) &&
                   !string.Equals(uid, "usuario_local", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }
}
