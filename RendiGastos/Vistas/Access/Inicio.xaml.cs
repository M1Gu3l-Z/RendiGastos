using System.Threading;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;
using RendiGastos.Servicios.Gastos;
using RendiGastos.Servicios.Rendiciones;

namespace RendiGastos.Vistas.Access;

public partial class Inicio : ContentPage
{
    private const double TamanoFuenteTotalNormal = 18.0;
    private const double TamanoFuenteTotalLargoUnaMoneda = 15.0;
    private const double TamanoFuenteTotalMuyLargoUnaMoneda = 13.5;
    private const double TamanoFuenteTotalMultimoneda = 13.5;
    private const double TamanoFuenteTotalMultimonedaLargo = 12.0;
    private const int CantidadGastosRecientes = 5;

    private readonly IGastoServicio _gastoServicio;
    private readonly IRendicionServicio _rendicionServicio;
    private readonly IAutenticacionServicio _autenticacion;
    private AutenticacionServicio? _authSuscrito;
    private long _generacionSesionActual;
    private string? _uidSesionActual;
    private long _solicitudCargaId;
    private long _operacionNavegacionId;
    private bool _navegando;

    public Inicio(
        IGastoServicio gastoServicio,
        IRendicionServicio rendicionServicio,
        IAutenticacionServicio autenticacion)
    {
        InitializeComponent();
        _gastoServicio = gastoServicio ?? throw new ArgumentNullException(nameof(gastoServicio));
        _rendicionServicio = rendicionServicio ?? throw new ArgumentNullException(nameof(rendicionServicio));
        _autenticacion = autenticacion ?? throw new ArgumentNullException(nameof(autenticacion));

        Loaded += OnInicioLoaded;
        Unloaded += OnInicioUnloaded;
    }

    private void OnInicioLoaded(object? sender, EventArgs e)
    {
        SuscribirCambiosSesion();
    }

    private void OnInicioUnloaded(object? sender, EventArgs e)
    {
        DesuscribirCambiosSesion();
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
        Interlocked.Increment(ref _solicitudCargaId);
        MainThread.BeginInvokeOnMainThread(() =>
        {
            var (generacion, uid) = ObtenerInstantaneaSesion();
            if (generacion != _generacionSesionActual ||
                !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal) ||
                !EsUidAutenticadoValido(uid))
            {
                _generacionSesionActual = generacion;
                _uidSesionActual = EsUidAutenticadoValido(uid) ? uid : null;
                LimpiarEstadoVisual();
            }
        });
    }

    private static bool EsUidAutenticadoValido(string? uid)
    {
        return !string.IsNullOrWhiteSpace(uid) &&
               !string.Equals(uid, "usuario_local", StringComparison.OrdinalIgnoreCase);
    }

    private string? ObtenerUidValido()
    {
        if (_autenticacion is AutenticacionServicio authConcreto && !authConcreto.TieneSesionValida())
            return null;

        var uid = _autenticacion.ObtenerUidActual();
        return EsUidAutenticadoValido(uid) ? uid : null;
    }

    private (long Generacion, string? Uid) ObtenerInstantaneaSesion()
    {
        if (_autenticacion is AutenticacionServicio authConcreto)
        {
            var (generacion, uid) = authConcreto.ObtenerInstantaneaSesion();
            return (generacion, EsUidAutenticadoValido(uid) ? uid : null);
        }

        return (0, ObtenerUidValido());
    }

    private bool EsSesionVigente(long generacionEsperada, string? uidEsperado)
    {
        if (!EsUidAutenticadoValido(uidEsperado))
            return false;

        if (_autenticacion is AutenticacionServicio authConcreto)
            return authConcreto.EsSesionVigente(generacionEsperada, uidEsperado);

        return string.Equals(ObtenerUidValido(), uidEsperado, StringComparison.Ordinal);
    }

    private bool EsCargaVigente(long generacionEsperada, string uidEsperado, long cargaId)
    {
        return cargaId == Volatile.Read(ref _solicitudCargaId) &&
               EsSesionVigente(generacionEsperada, uidEsperado);
    }

    private void RestaurarEstiloTotalMontoPorDefecto()
    {
        LblTotalMonto.FontSize = TamanoFuenteTotalNormal;
        LblTotalMonto.MaxLines = 1;
        LblTotalMonto.LineBreakMode = LineBreakMode.TailTruncation;
        LblTotalMonto.Text = "S/ 0.00";
    }

    private void LimpiarIndicadoresYRecientes()
    {
        RestaurarEstiloTotalMontoPorDefecto();
        LblTotalPendientes.Text = "0";
        LblTotalRendiciones.Text = "0";
        ListaRecientes.ItemsSource = null;
        ListaRecientes.IsVisible = false;
        BorderVacio.IsVisible = true;
    }

    private void LimpiarEstadoVisual()
    {
        LblSaludo.Text = "¡Hola!";
        LimpiarIndicadoresYRecientes();
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        Interlocked.Increment(ref _operacionNavegacionId);
        _navegando = false;
        PanelContenido.Opacity = 1;
        SuscribirCambiosSesion();

        var cargaId = Interlocked.Increment(ref _solicitudCargaId);
        var (generacion, uid) = ObtenerInstantaneaSesion();

        if (!EsSesionVigente(generacion, uid))
        {
            _generacionSesionActual = generacion;
            _uidSesionActual = null;
            LimpiarEstadoVisual();
            return;
        }

        if (generacion != _generacionSesionActual ||
            !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal))
        {
            _generacionSesionActual = generacion;
            _uidSesionActual = uid;
            LimpiarEstadoVisual();
        }

        await ActualizarSaludoUsuarioAsync(generacion, uid!, cargaId);
        if (!EsCargaVigente(generacion, uid!, cargaId))
            return;

        await CargarMetricasAsync(generacion, uid!, cargaId);
    }

    private async Task ActualizarSaludoUsuarioAsync(long generacion, string uid, long cargaId)
    {
        try
        {
            var correo = await SecureStorage.GetAsync("firebase_email");
            if (!EsCargaVigente(generacion, uid, cargaId))
                return;

            if (!string.IsNullOrWhiteSpace(correo))
            {
                var correoLimpio = correo.Trim();
                var nombreGuardado = Preferences.Get($"nombre_usuario_{correoLimpio.ToLowerInvariant()}", string.Empty);
                string? primerNombre = null;

                if (!string.IsNullOrWhiteSpace(nombreGuardado))
                {
                    var partesNombre = nombreGuardado.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (partesNombre.Length > 0)
                    {
                        primerNombre = partesNombre[0];
                    }
                }

                if (string.IsNullOrWhiteSpace(primerNombre))
                {
                    var partesCorreo = correoLimpio.Split('@', StringSplitOptions.RemoveEmptyEntries);
                    if (partesCorreo.Length > 0)
                    {
                        primerNombre = partesCorreo[0].Trim();
                    }
                }

                if (!EsCargaVigente(generacion, uid, cargaId))
                    return;

                LblSaludo.Text = !string.IsNullOrWhiteSpace(primerNombre)
                    ? $"¡Hola, {primerNombre}!"
                    : "¡Hola!";
            }
            else
            {
                LblSaludo.Text = "¡Hola!";
            }
        }
        catch
        {
            if (EsCargaVigente(generacion, uid, cargaId))
            {
                LblSaludo.Text = "¡Hola!";
            }
        }
    }

    private static (string Codigo, string Simbolo) ResolverMonedaGasto(Gasto gasto)
    {
        var monedaCruda = gasto.Moneda?.Trim() ?? string.Empty;
        var monedaUpper = monedaCruda.ToUpperInvariant();
        var simboloCrudo = gasto.SimboloMoneda?.Trim() ?? string.Empty;
        var simboloUpper = simboloCrudo.ToUpperInvariant();

        if (monedaUpper is "USD" or "$" or "US$" or "DOLARES" or "DÓLARES")
            return ("USD", "$");

        if (monedaUpper is "PEN" or "S/" or "SOLES" or "NUEVOS SOLES")
            return ("PEN", "S/");

        if (string.IsNullOrEmpty(monedaUpper))
        {
            if (simboloUpper is "$" or "US$" or "USD")
                return ("USD", "$");

            if (string.IsNullOrEmpty(simboloUpper) || simboloUpper is "S/" or "PEN")
                return ("PEN", "S/");

            return (simboloUpper, simboloCrudo);
        }

        // Conservar monedas desconocidas sin convertirlas silenciosamente a PEN
        string simboloReal = !string.IsNullOrWhiteSpace(simboloCrudo) &&
                             !string.Equals(simboloCrudo, "S/", StringComparison.OrdinalIgnoreCase)
            ? simboloCrudo
            : monedaUpper;
        return (monedaUpper, simboloReal);
    }

    private static int OrdenPrioridadMoneda(string codigoMoneda)
    {
        if (string.Equals(codigoMoneda, "PEN", StringComparison.OrdinalIgnoreCase))
            return 0;
        if (string.Equals(codigoMoneda, "USD", StringComparison.OrdinalIgnoreCase))
            return 1;
        return 2;
    }

    private static Gasto CrearCopiaPresentacionGasto(Gasto origen)
    {
        var (codigo, simbolo) = ResolverMonedaGasto(origen);
        return new Gasto
        {
            Id = origen.Id,
            UsuarioId = origen.UsuarioId,
            Descripcion = origen.Descripcion,
            Monto = origen.Monto,
            Moneda = codigo,
            SimboloMoneda = simbolo,
            Fecha = origen.Fecha,
            CategoriaGastoId = origen.CategoriaGastoId,
            Categoria = origen.Categoria,
            ComprobanteId = origen.ComprobanteId,
            Comprobante = origen.Comprobante,
            Estado = origen.Estado,
            RendicionId = origen.RendicionId,
            OrigenScanit = origen.OrigenScanit
        };
    }

    private void AplicarTotalGastosPorMoneda(IReadOnlyList<Gasto> gastos)
    {
        if (gastos.Count == 0)
        {
            RestaurarEstiloTotalMontoPorDefecto();
            return;
        }

        var acumulados = new Dictionary<string, (string Simbolo, decimal Total)>(StringComparer.OrdinalIgnoreCase);
        foreach (var gasto in gastos)
        {
            var (codigo, simbolo) = ResolverMonedaGasto(gasto);
            if (acumulados.TryGetValue(codigo, out var actual))
            {
                acumulados[codigo] = (actual.Simbolo, actual.Total + gasto.Monto);
            }
            else
            {
                acumulados[codigo] = (simbolo, gasto.Monto);
            }
        }

        var ordenados = acumulados
            .OrderBy(kv => OrdenPrioridadMoneda(kv.Key))
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ordenados.Count == 1)
        {
            var unico = ordenados[0].Value;
            string texto = $"{unico.Simbolo} {unico.Total:N2}";
            double tamano = texto.Length >= 15
                ? TamanoFuenteTotalMuyLargoUnaMoneda
                : (texto.Length >= 12 ? TamanoFuenteTotalLargoUnaMoneda : TamanoFuenteTotalNormal);

            LblTotalMonto.FontSize = tamano;
            LblTotalMonto.MaxLines = 1;
            LblTotalMonto.LineBreakMode = LineBreakMode.TailTruncation;
            LblTotalMonto.Text = texto;
            return;
        }

        var lineas = ordenados
            .Select(kv => $"{kv.Value.Simbolo} {kv.Value.Total:N2}")
            .ToList();
        int longitudMaxima = lineas.Max(l => l.Length);

        LblTotalMonto.FontSize = longitudMaxima >= 13
            ? TamanoFuenteTotalMultimonedaLargo
            : TamanoFuenteTotalMultimoneda;
        LblTotalMonto.MaxLines = lineas.Count;
        LblTotalMonto.LineBreakMode = LineBreakMode.WordWrap;
        LblTotalMonto.Text = string.Join("\n", lineas);
    }

    private async Task CargarMetricasAsync(long generacion, string uid, long cargaId)
    {
        try
        {
            var gastosTask = _gastoServicio.ObtenerGastosAsync();
            var rendicionesTask = _rendicionServicio.ObtenerRendicionesAsync();
            await Task.WhenAll(gastosTask, rendicionesTask);

            if (!EsCargaVigente(generacion, uid, cargaId))
                return;

            var errorGastos = _gastoServicio.UltimoError;
            var errorRendiciones = _rendicionServicio.UltimoError;
            bool huboErrorConsulta = !string.IsNullOrWhiteSpace(errorGastos) ||
                                     !string.IsNullOrWhiteSpace(errorRendiciones);

            if (huboErrorConsulta)
            {
                LimpiarIndicadoresYRecientes();
                if (EsCargaVigente(generacion, uid, cargaId))
                {
                    await DisplayAlertAsync(
                        "Inicio",
                        "No se pudo cargar la información actualizada. Intenta nuevamente.",
                        "Aceptar");
                }
                return;
            }

            var gastos = gastosTask.Result
                .Where(g => string.Equals(g.UsuarioId, uid, StringComparison.Ordinal))
                .ToList();
            var rendiciones = rendicionesTask.Result
                .Where(r => string.Equals(r.UsuarioId, uid, StringComparison.Ordinal))
                .ToList();

            int pendientes = gastos.Count(g =>
                string.Equals(g.Estado, "Pendiente", StringComparison.OrdinalIgnoreCase));

            var recientes = gastos
                .OrderByDescending(g => g.Fecha)
                .ThenByDescending(g => g.Id, StringComparer.Ordinal)
                .Take(CantidadGastosRecientes)
                .Select(CrearCopiaPresentacionGasto)
                .ToList();

            if (!EsCargaVigente(generacion, uid, cargaId))
                return;

            AplicarTotalGastosPorMoneda(gastos);
            LblTotalPendientes.Text = pendientes.ToString();
            LblTotalRendiciones.Text = rendiciones.Count.ToString();

            if (recientes.Count > 0)
            {
                ListaRecientes.ItemsSource = recientes;
                ListaRecientes.IsVisible = true;
                BorderVacio.IsVisible = false;
            }
            else
            {
                ListaRecientes.ItemsSource = null;
                ListaRecientes.IsVisible = false;
                BorderVacio.IsVisible = true;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Error al cargar métricas: {ex.Message}");
            if (EsCargaVigente(generacion, uid, cargaId))
            {
                LimpiarIndicadoresYRecientes();
                await DisplayAlertAsync(
                    "Inicio",
                    "No se pudo cargar la información actualizada. Intenta nuevamente.",
                    "Aceptar");
            }
        }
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
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[INICIO] Error redirigiendo a Login: {ex.Message}");
        }

        await DisplayAlertAsync(
            "Cerrar sesión",
            "La sesión local se cerró, pero no se pudo redirigir al inicio de sesión. Reinicia la aplicación.",
            "Aceptar");
    }

    private async Task NavegarSeguroAsync(string ruta)
    {
        if (_navegando || string.IsNullOrWhiteSpace(ruta))
            return;

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            Interlocked.Increment(ref _solicitudCargaId);
            _generacionSesionActual = generacion;
            _uidSesionActual = null;
            LimpiarEstadoVisual();
            await NavegarALoginSeguroAsync();
            return;
        }

        if (Shell.Current is null)
            return;

        long operacionId = Interlocked.Increment(ref _operacionNavegacionId);
        _navegando = true;
        try
        {
            await Shell.Current.GoToAsync(ruta, animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[INICIO] Error de navegación: {ex.Message}");
            if (EsSesionVigente(generacion, uid))
            {
                await DisplayAlertAsync(
                    "Navegación",
                    "No se pudo abrir la pantalla solicitada. Intenta nuevamente.",
                    "Aceptar");
            }
        }
        finally
        {
            if (operacionId == Volatile.Read(ref _operacionNavegacionId))
            {
                _navegando = false;
            }
        }
    }

    private void OnAbrirMenuTapped(object? sender, TappedEventArgs e)
    {
        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid))
        {
            LimpiarEstadoVisual();
            return;
        }

        if (Shell.Current is not null)
        {
            Shell.Current.FlyoutIsPresented = true;
        }
    }

    private async void OnIrAScanitClicked(object? sender, EventArgs e)
    {
        await NavegarSeguroAsync(Rutas.RutaScanit);
    }

    private async void OnNuevaRendicionClicked(object? sender, EventArgs e)
    {
        await NavegarSeguroAsync(Rutas.CrearRendicion);
    }

    private async void OnNuevoGastoClicked(object? sender, EventArgs e)
    {
        await NavegarSeguroAsync(Rutas.CrearGasto);
    }

    private async void OnGastoRecienteTapped(object? sender, TappedEventArgs e)
    {
        if (_navegando)
            return;

        if (sender is not Border border ||
            border.BindingContext is not Gasto gasto ||
            string.IsNullOrWhiteSpace(gasto.Id))
        {
            return;
        }

        var (generacion, uid) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(generacion, uid) ||
            generacion != _generacionSesionActual ||
            !string.Equals(uid, _uidSesionActual, StringComparison.Ordinal) ||
            !string.Equals(gasto.UsuarioId, uid, StringComparison.Ordinal))
        {
            return;
        }

        await NavegarSeguroAsync($"{Rutas.DetalleGasto}?id={Uri.EscapeDataString(gasto.Id)}");
    }

    private async void OnCerrarSesionClicked(object? sender, EventArgs e)
    {
        if (_navegando)
            return;

        long operacionId = Interlocked.Increment(ref _operacionNavegacionId);
        _navegando = true;
        try
        {
            var (generacionInicial, uidInicial) = ObtenerInstantaneaSesion();
            if (!EsSesionVigente(generacionInicial, uidInicial))
            {
                Interlocked.Increment(ref _solicitudCargaId);
                _generacionSesionActual = generacionInicial;
                _uidSesionActual = null;
                LimpiarEstadoVisual();
                await NavegarALoginSeguroAsync();
                return;
            }

            bool confirmar = await DisplayAlertAsync(
                "Cerrar sesión",
                "¿Estás seguro de que deseas salir?",
                "Sí, salir",
                "Cancelar");

            if (!confirmar)
                return;

            if (!EsSesionVigente(generacionInicial, uidInicial))
            {
                if (ObtenerUidValido() is null)
                {
                    Interlocked.Increment(ref _solicitudCargaId);
                    _generacionSesionActual = ObtenerInstantaneaSesion().Generacion;
                    _uidSesionActual = null;
                    LimpiarEstadoVisual();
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

            Interlocked.Increment(ref _solicitudCargaId);
            _generacionSesionActual = ObtenerInstantaneaSesion().Generacion;
            _uidSesionActual = null;
            LimpiarEstadoVisual();

            if (!resultado)
            {
                await DisplayAlertAsync(
                    "Cerrar sesión",
                    "La sesión se cerró en la aplicación, pero no se pudo confirmar la limpieza completa ni el bloqueo persistente de los datos locales de sesión. Reinicia la aplicación e inicia sesión nuevamente.",
                    "Aceptar");
            }

            await NavegarALoginSeguroAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[INICIO] Error al cerrar sesión: {ex.Message}");
            if (ObtenerUidValido() is null)
            {
                Interlocked.Increment(ref _solicitudCargaId);
                _generacionSesionActual = ObtenerInstantaneaSesion().Generacion;
                _uidSesionActual = null;
                LimpiarEstadoVisual();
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
            if (operacionId == Volatile.Read(ref _operacionNavegacionId))
            {
                _navegando = false;
            }
        }
    }
}
