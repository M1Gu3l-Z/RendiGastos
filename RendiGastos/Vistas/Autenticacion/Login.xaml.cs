using System.Diagnostics;
using System.Threading;
using Microsoft.Maui.ApplicationModel;
using Microsoft.Maui.Networking;
using RendiGastos.Navegacion;
using RendiGastos.Servicios.Autenticacion;

namespace RendiGastos.Vistas.Autenticacion;

public partial class Login : ContentPage
{
    private const string ClaveUsuarioRecordado = "usuario_recordado";
    private const uint DuracionAnimacionEntradaSplashMs = 400;
    private const int DuracionBienvenidaVisibleMs = 4000;
    private const uint DuracionAnimacionSalidaSplashMs = 250;
    private const int TiempoMaximoEsperaRenderSplashMs = 1500;

    // Proceso actual: 0 = bienvenida pendiente en arranque en frío, 1 = ya iniciada/mostrada en esta ejecución.
    private static int _splashMostradoEnEjecucion;

    private readonly IAutenticacionServicio _autenticacionServicio;
    private long _operacionAccesoId;
    private CancellationTokenSource? _accesoCts;
    private bool _paginaActiva;
    private bool _splashEnCurso;
    private bool _autenticandoEnCurso;
    private bool _navegando;
    private bool _navegandoAInicioAutorizado;

    public Login(IAutenticacionServicio autenticacionServicio)
    {
        InitializeComponent();
        _autenticacionServicio = autenticacionServicio ?? throw new ArgumentNullException(nameof(autenticacionServicio));

        Loaded += OnLoginLoaded;

        if (Volatile.Read(ref _splashMostradoEnEjecucion) == 0)
        {
            SplashOverlay.IsVisible = true;
            SplashOverlay.InputTransparent = false;
            SplashOverlay.Opacity = 1;
            SplashLogoContainer.Opacity = 0;
            SplashLogoContainer.Scale = 0.85;
        }
        else
        {
            OcultarSplashOverlayInmediato();
        }

        // Siempre visible para evitar pop-in tardío
        FormularioContainer.Opacity = 1;

        AplicarCorreoRecordado();
    }

    private void OnLoginLoaded(object? sender, EventArgs e)
    {
        _paginaActiva = true;
    }

    private void AplicarCorreoRecordado()
    {
        string guardado = Preferences.Get(ClaveUsuarioRecordado, string.Empty);
        if (!string.IsNullOrWhiteSpace(guardado))
        {
            TxtEmail.Text = guardado.Trim();
            ChkRecordarme.IsChecked = true;
        }
        else
        {
            TxtEmail.Text = string.Empty;
            ChkRecordarme.IsChecked = false;
        }
    }

    private void OcultarSplashOverlayInmediato()
    {
        SplashOverlay.CancelAnimations();
        SplashLogoContainer.CancelAnimations();
        SplashOverlay.Opacity = 0;
        SplashOverlay.IsVisible = false;
        SplashOverlay.InputTransparent = true;
    }

    protected override async void OnAppearing()
    {
        base.OnAppearing();
        _paginaActiva = true;

        if (Shell.Current is not null)
        {
            Shell.Current.FlyoutIsPresented = false;
        }

        // Proteger una autenticación legítima ya en curso frente a un OnAppearing tardío o reentrante:
        // jamás invalidar _operacionAccesoId, borrar la contraseña ni revocar la operación vigente.
        if (_autenticandoEnCurso)
        {
            Debug.WriteLine("[ACC-TRACE] LOGIN_ON_APPEARING_WHILE_AUTH_ACTIVE");
            return;
        }

        Interlocked.Increment(ref _operacionAccesoId);
        _navegando = false;
        _navegandoAInicioAutorizado = false;
        EstablecerEstadoOcupadoBoton(ObtenerBotonIngresar(), ocupado: false);

        // Asegurar que el formulario esté 100% visible sin parpadeos antes de cualquier await
        FormularioContainer.Opacity = 1;

        TxtPassword.Text = string.Empty;
        if (ChkRecordarme?.IsChecked != true)
        {
            TxtEmail.Text = string.Empty;
        }
        ErrorBorder.IsVisible = false;

        TxtPassword.IsPassword = true;
        LblMostrar.Text = "Mostrar";

        TxtEmail.Unfocus();
        TxtPassword.Unfocus();

        // DA-04 (fail-closed): si Login aparece mientras una sesión previa permanece activa en memoria
        // (p. ej. recreación excepcional de actividad Android con proceso vivo), revocar inmediatamente
        // la autorización privada para que Login nunca coexista con acceso privado habilitado.
        await RevocarSesionActivaResidualSiExisteAsync();

        if (Interlocked.CompareExchange(ref _splashMostradoEnEjecucion, 1, 0) == 0)
        {
            await EjecutarSplashInicialAsync();
        }
        else if (!_splashEnCurso)
        {
            OcultarSplashOverlayInmediato();
        }

        Debug.WriteLine($"[ACC-TRACE] LOGIN_VISIBLE splashShown={Volatile.Read(ref _splashMostradoEnEjecucion)} splashRunning={_splashEnCurso}");
    }

    protected override void OnDisappearing()
    {
        base.OnDisappearing();
        _paginaActiva = false;
        Interlocked.Increment(ref _operacionAccesoId);

        if (_navegandoAInicioAutorizado)
        {
            Debug.WriteLine("[ACC-TRACE] LOGIN_DISAPPEARING_NAV_INICIO");
        }

        CancelarAccesoEnCurso();
    }

    private void CancelarAccesoEnCurso()
    {
        var cts = Interlocked.Exchange(ref _accesoCts, null);
        if (cts is null)
            return;

        try
        {
            cts.Cancel();
        }
        catch
        {
            // Ignorar si ya fue liberado
        }
        finally
        {
            cts.Dispose();
        }
    }

    private async Task RevocarSesionActivaResidualSiExisteAsync()
    {
        try
        {
            if (_autenticacionServicio is AutenticacionServicio authConcreto)
            {
                if (!authConcreto.RevocarAutorizacionEnMemoriaSiActiva())
                    return;

                // DA-04 + DO-08: ante recreación excepcional de actividad Android, revocar fail-closed
                // la sesión activa en memoria/runtime SIN destruir una autorización offline legítima.
                await authConcreto.InvalidarSesionActivaSinRevocarOfflineAsync();
                return;
            }

            var uidActual = _autenticacionServicio.ObtenerUidActual();
            if (!string.IsNullOrWhiteSpace(uidActual) &&
                !string.Equals(uidActual, "usuario_local", StringComparison.OrdinalIgnoreCase))
            {
                await _autenticacionServicio.CerrarSesionAsync();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LOGIN] Error revocando sesión residual ({ex.GetType().Name}).");
        }
    }

    private async Task EsperarInterfazListaParaBienvenidaAsync()
    {
        if (!IsLoaded)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            EventHandler? handler = null;
            handler = (_, _) => tcs.TrySetResult(true);
            Loaded += handler;
            try
            {
                if (!IsLoaded)
                {
                    await Task.WhenAny(tcs.Task, Task.Delay(TiempoMaximoEsperaRenderSplashMs));
                }
            }
            finally
            {
                Loaded -= handler;
            }
        }

        // Ceder un ciclo del despachador UI para asegurar que SplashOverlay ya fue renderizado antes de iniciar el conteo.
        await Task.Yield();
    }

    private async Task EjecutarSplashInicialAsync()
    {
        if (_splashEnCurso)
            return;

        _splashEnCurso = true;
        var swTotal = Stopwatch.StartNew();
        Debug.WriteLine("[ACC-TRACE] SPLASH_START");
        try
        {
            SplashOverlay.IsVisible = true;
            SplashOverlay.InputTransparent = false;
            SplashOverlay.Opacity = 1;

            await EsperarInterfazListaParaBienvenidaAsync();

            if (_autenticacionServicio is AutenticacionServicio authConcreto)
            {
                authConcreto.PrecalentarRecursosAccesoEnSegundoPlano();
            }

            var swVisible = Stopwatch.StartNew();
            Debug.WriteLine($"[ACC-TRACE] SPLASH_VISIBLE waitRenderMs={swTotal.ElapsedMilliseconds}");

            await Task.WhenAll(
                SplashLogoContainer.FadeTo(1, DuracionAnimacionEntradaSplashMs, Easing.CubicOut),
                SplashLogoContainer.ScaleTo(1.0, DuracionAnimacionEntradaSplashMs, Easing.CubicOut)
            );

            // DA-01 / DA-02 / DEF-ACC-01: No restaurar sesiones automáticamente ni navegar a Inicio desde la bienvenida.
            // Mantener aproximadamente 4000 ms de visualización efectiva desde que el contenido es visible.
            int esperaRestanteMs = Math.Max(0, DuracionBienvenidaVisibleMs - (int)swVisible.ElapsedMilliseconds);
            if (esperaRestanteMs > 0)
            {
                await Task.Delay(esperaRestanteMs);
            }

            await SplashOverlay.FadeTo(0, DuracionAnimacionSalidaSplashMs, Easing.CubicIn);
            Debug.WriteLine($"[ACC-TRACE] SPLASH_END visibleMs={swVisible.ElapsedMilliseconds} totalMs={swTotal.ElapsedMilliseconds}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[LOGIN] Error durante bienvenida ({ex.GetType().Name}).");
        }
        finally
        {
            OcultarSplashOverlayInmediato();
            _splashEnCurso = false;
        }
    }

    private async Task OcultarTecladoAsync()
    {
        try
        {
            TxtEmail.Unfocus();
            TxtPassword.Unfocus();

            var tareasOcultar = new List<Task>(2);
            if (TxtEmail.IsSoftInputShowing())
            {
                tareasOcultar.Add(TxtEmail.HideSoftInputAsync(CancellationToken.None));
            }
            if (TxtPassword.IsSoftInputShowing())
            {
                tareasOcultar.Add(TxtPassword.HideSoftInputAsync(CancellationToken.None));
            }

            if (tareasOcultar.Count > 0)
            {
                await Task.WhenAny(Task.WhenAll(tareasOcultar), Task.Delay(150));
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[LOGIN] Aviso ocultando teclado ({ex.GetType().Name}).");
        }
    }

    private Button? ObtenerBotonIngresar(object? sender = null)
    {
        if (sender is Button botonSender)
            return botonSender;

        if (FormularioContainer?.Content is Layout layout)
        {
            foreach (var hijo in layout.Children)
            {
                if (hijo is Button b && string.Equals(b.Text, "Ingresar", StringComparison.Ordinal))
                    return b;
            }
        }

        return null;
    }

    private static void EstablecerEstadoOcupadoBoton(Button? boton, bool ocupado)
    {
        if (boton is null)
            return;

        try
        {
            boton.IsEnabled = !ocupado;
        }
        catch
        {
            // Ignorar si la vista ya fue descargada
        }
    }

    private void OnEmailCompleted(object? sender, EventArgs e) => TxtPassword.Focus();

    private void OnPasswordCompleted(object? sender, EventArgs e) => OnIngresarClicked(sender ?? TxtPassword, e);

    private void OnTogglePasswordTapped(object? sender, TappedEventArgs e)
    {
        TxtPassword.IsPassword = !TxtPassword.IsPassword;
        LblMostrar.Text = TxtPassword.IsPassword ? "Mostrar" : "Ocultar";
    }

    private async void OnIngresarClicked(object? sender, EventArgs e)
    {
        Debug.WriteLine($"[ACC-TRACE] LOGIN_TAP_RECEIVED src={sender?.GetType().Name ?? "null"} nav={_navegando} auth={_autenticandoEnCurso} splash={_splashEnCurso} active={_paginaActiva}");

        if (_navegando || _autenticandoEnCurso || _splashEnCurso || !_paginaActiva)
        {
            Debug.WriteLine($"[ACC-TRACE] LOGIN_BLOCKED nav={_navegando} auth={_autenticandoEnCurso} splash={_splashEnCurso} active={_paginaActiva}");
            return;
        }

        string usuario = TxtEmail.Text?.Trim() ?? string.Empty;
        string clave = TxtPassword.Text?.Trim() ?? string.Empty;

        ErrorBorder.IsVisible = false;

        if (string.IsNullOrWhiteSpace(usuario) || string.IsNullOrWhiteSpace(clave))
        {
            MostrarError("Por favor completa todos los campos.");
            return;
        }

        var botonIngresar = ObtenerBotonIngresar(sender);
        long operacionId = Interlocked.Increment(ref _operacionAccesoId);
        CancelarAccesoEnCurso();
        var ctsLocal = new CancellationTokenSource();
        Interlocked.Exchange(ref _accesoCts, ctsLocal);
        _navegando = true;
        _autenticandoEnCurso = true;
        _navegandoAInicioAutorizado = false;
        EstablecerEstadoOcupadoBoton(botonIngresar, ocupado: true);
        var swAcceso = Stopwatch.StartNew();
        Debug.WriteLine($"[ACC-TRACE] LOGIN_ACCEPTED op={operacionId}");

        try
        {
            // Ocultar teclado de forma segura sin abortar el inicio de sesión
            await OcultarTecladoAsync();

            if (!EsOperacionVigente(operacionId))
            {
                Debug.WriteLine($"[ACC-TRACE] LOGIN_ABORTED_AFTER_KEYBOARD op={operacionId}");
                return;
            }

            string? uidAutenticado;
            long generacionAutenticada = 0;
            bool esSesionOffline = false;
            string? avisoInformativo = null;

            if (_autenticacionServicio is AutenticacionServicio authConcreto)
            {
                AlmacenSeguroSincronizacion.TrazarAuthSegura($"[ACC-TRACE] LOGIN_AUTH_START op={operacionId}");
                var resultado = await authConcreto.IniciarSesionConDetalleAsync(usuario, clave, ctsLocal.Token);
                AlmacenSeguroSincronizacion.TrazarAuthSegura($"[ACC-TRACE] LOGIN_AUTH_RESULT op={operacionId} ok={resultado.Usuario is not null} reason={resultado.MotivoFallo} offline={resultado.EsSesionOffline} gen={resultado.GeneracionSesion} ms={swAcceso.ElapsedMilliseconds}");

                if (!EsOperacionVigente(operacionId))
                {
                    Debug.WriteLine($"[ACC-TRACE] LOGIN_STALE_RESULT op={operacionId}");
                    if (resultado.Usuario is not null &&
                        authConcreto.EsSesionVigente(resultado.GeneracionSesion, resultado.Usuario.Uid))
                    {
                        authConcreto.RevocarAutorizacionEnMemoriaSiActiva();
                        await authConcreto.InvalidarSesionActivaSinRevocarOfflineAsync();
                    }
                    return;
                }

                if (resultado.Usuario is null)
                {
                    MostrarError(resultado.MensajeUsuario ?? "No se pudo iniciar sesión. Inténtalo nuevamente.");
                    return;
                }

                if (!authConcreto.EsSesionVigente(resultado.GeneracionSesion, resultado.Usuario.Uid))
                {
                    Debug.WriteLine($"[OFF-AUTH] op={operacionId} OFF_AUTH_NAVIGATION_REJECTED reason=session_not_current");
                    MostrarError("La sesión no pudo validarse. Inténtalo nuevamente.");
                    return;
                }

                uidAutenticado = resultado.Usuario.Uid;
                generacionAutenticada = resultado.GeneracionSesion;
                esSesionOffline = resultado.EsSesionOffline;
                avisoInformativo = resultado.AvisoInformativo;
            }
            else
            {
                // Compatibilidad con implementaciones alternativas de IAutenticacionServicio
                var sesion = await _autenticacionServicio.IniciarSesionAsync(usuario, clave);

                if (!EsOperacionVigente(operacionId))
                    return;

                if (sesion is null)
                {
                    MostrarError(ObtenerMensajeFalloGenerico());
                    return;
                }

                var uidActual = _autenticacionServicio.ObtenerUidActual();
                if (string.IsNullOrWhiteSpace(uidActual) ||
                    !string.Equals(uidActual, sesion.Uid, StringComparison.Ordinal))
                {
                    MostrarError("La sesión no pudo validarse. Inténtalo nuevamente.");
                    return;
                }

                uidAutenticado = sesion.Uid;
            }

            // DA-02 / DO-06: Recordarme conserva exclusivamente el correo electrónico (nunca contraseñas ni auto-login).
            if (ChkRecordarme.IsChecked)
                Preferences.Set(ClaveUsuarioRecordado, usuario);
            else
                Preferences.Remove(ClaveUsuarioRecordado);

            // DT-03: informar si la sesión online se habilitó en modo degradado sin acceso sin conexión.
            if (!string.IsNullOrWhiteSpace(avisoInformativo) && EsOperacionVigente(operacionId))
            {
                try
                {
                    await DisplayAlertAsync("Acceso sin conexión", avisoInformativo, "Aceptar");
                }
                catch
                {
                    // Continuar con la verificación de vigencia previa a navegar
                }
            }

            if (!EsOperacionVigente(operacionId) ||
                !SesionSigueVigenteParaNavegar(generacionAutenticada, uidAutenticado) ||
                Shell.Current is null)
            {
                Debug.WriteLine($"[OFF-AUTH] op={operacionId} OFF_AUTH_NAVIGATION_REJECTED active={_paginaActiva} shellNull={Shell.Current is null}");
                await RevocarSesionTrasFalloNavegacionAsync();
                MostrarError("No se pudo abrir la pantalla de inicio. Inténtalo nuevamente.");
                return;
            }

            try
            {
                _navegandoAInicioAutorizado = true;
                Debug.WriteLine($"[ACC-TRACE] LOGIN_NAV_REQUESTED op={operacionId} gen={generacionAutenticada} offline={esSesionOffline} ms={swAcceso.ElapsedMilliseconds}");

                // Navegación inmediata en hilo principal: nada de FadeTo(0) que deja la pantalla en blanco
                if (MainThread.IsMainThread)
                {
                    await Shell.Current.GoToAsync(Rutas.RutaInicio, animate: false);
                }
                else
                {
                    await MainThread.InvokeOnMainThreadAsync(() => Shell.Current.GoToAsync(Rutas.RutaInicio, animate: false));
                }

                Debug.WriteLine($"[ACC-TRACE] LOGIN_NAV_COMPLETED op={operacionId} ms={swAcceso.ElapsedMilliseconds}");
            }
            catch (Exception exNav)
            {
                _navegandoAInicioAutorizado = false;
                Debug.WriteLine($"[ACC-TRACE] LOGIN_NAV_FAILED op={operacionId} ex={exNav.GetType().Name}");
                Debug.WriteLine($"[LOGIN] Error al navegar a Inicio ({exNav.GetType().Name}).");
                await RevocarSesionTrasFalloNavegacionAsync();
                if (_paginaActiva)
                {
                    MostrarError("No se pudo abrir la pantalla de inicio. Inténtalo nuevamente.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            Debug.WriteLine($"[ACC-TRACE] LOGIN_CANCELLED op={operacionId} ms={swAcceso.ElapsedMilliseconds}");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[LOGIN] Error inesperado al iniciar sesión ({ex.GetType().Name}).");
            if (_paginaActiva)
            {
                MostrarError("No se pudo iniciar sesión. Inténtalo nuevamente.");
            }
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _accesoCts, null, ctsLocal), ctsLocal))
            {
                ctsLocal.Dispose();
            }
            _autenticandoEnCurso = false;
            _navegando = false;
            _navegandoAInicioAutorizado = false;
            EstablecerEstadoOcupadoBoton(botonIngresar, ocupado: false);
        }
    }

    private bool EsOperacionVigente(long operacionId)
    {
        return _paginaActiva && operacionId == Volatile.Read(ref _operacionAccesoId);
    }

    private bool SesionSigueVigenteParaNavegar(long generacionAutenticada, string? uidAutenticado)
    {
        if (string.IsNullOrWhiteSpace(uidAutenticado) ||
            string.Equals(uidAutenticado, "usuario_local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (_autenticacionServicio is AutenticacionServicio authConcreto)
        {
            return authConcreto.EsSesionVigente(generacionAutenticada, uidAutenticado);
        }

        return string.Equals(_autenticacionServicio.ObtenerUidActual(), uidAutenticado, StringComparison.Ordinal);
    }

    private async Task RevocarSesionTrasFalloNavegacionAsync()
    {
        try
        {
            if (_autenticacionServicio is AutenticacionServicio authConcreto)
            {
                authConcreto.RevocarAutorizacionEnMemoriaSiActiva();
                await authConcreto.InvalidarSesionActivaSinRevocarOfflineAsync();
                return;
            }

            await _autenticacionServicio.CerrarSesionAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LOGIN] Error revocando sesión tras fallo de navegación ({ex.GetType().Name}).");
        }
    }

    private static string ObtenerMensajeFalloGenerico()
    {
        try
        {
            var acceso = Connectivity.Current?.NetworkAccess;
            if (acceso is NetworkAccess.None or NetworkAccess.Local)
                return "No hay conexión a internet. Conéctate para iniciar sesión.";
        }
        catch
        {
            // Continuar con mensaje neutro
        }

        return "No se pudo iniciar sesión. Inténtalo nuevamente.";
    }

    private void MostrarError(string mensaje)
    {
        LblError.Text = mensaje;
        ErrorBorder.IsVisible = true;
    }

    private async void OnIrARecuperarClicked(object? sender, EventArgs e)
    {
        await NavegarRutaPublicaAsync(Rutas.RecuperarPassword);
    }

    private async void OnIrARegistroClicked(object? sender, EventArgs e)
    {
        await NavegarRutaPublicaAsync(Rutas.Registro);
    }

    private async Task NavegarRutaPublicaAsync(string ruta)
    {
        if (_navegando || _autenticandoEnCurso || _splashEnCurso || !_paginaActiva || Shell.Current is null)
            return;

        long operacionId = Interlocked.Increment(ref _operacionAccesoId);
        _navegando = true;
        try
        {
            await OcultarTecladoAsync();
            if (!EsOperacionVigente(operacionId) || Shell.Current is null)
                return;

            await Shell.Current.GoToAsync(ruta, animate: false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LOGIN] Error navegando a {ruta} ({ex.GetType().Name}).");
            if (_paginaActiva)
            {
                MostrarError("No se pudo abrir la pantalla solicitada. Inténtalo nuevamente.");
            }
        }
        finally
        {
            _navegando = false;
        }
    }
}
