using Microsoft.Extensions.DependencyInjection;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Vistas.Autenticacion;

namespace RendiGastos;

public partial class AppShell : Shell
{
    private bool _redirigiendoALogin;
    private string _rutaAnterior = Rutas.RutaInicio;

    public string RutaAnterior => _rutaAnterior;

    public AppShell()
    {
        InitializeComponent();

        Routing.RegisterRoute(Rutas.Registro, typeof(Registro));
        Routing.RegisterRoute(Rutas.RecuperarPassword, typeof(RecuperarPassword));
        Routing.RegisterRoute(Rutas.CrearRendicion, typeof(Vistas.Rendiciones.CrearRendicion));
        Routing.RegisterRoute(Rutas.CrearGasto, typeof(Vistas.Gastos.CrearGasto));
        Routing.RegisterRoute(Rutas.DetalleGasto, typeof(Vistas.Gastos.DetalleGasto));
    }

    protected override void OnNavigating(ShellNavigatingEventArgs args)
    {
        base.OnNavigating(args);

        var destino = args.Target?.Location?.OriginalString ?? string.Empty;
        var origen = args.Current?.Location?.OriginalString ?? CurrentState?.Location?.OriginalString ?? string.Empty;

        if (!EsRutaPublica(destino, origen) && !TieneSesionActivaValida())
        {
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
