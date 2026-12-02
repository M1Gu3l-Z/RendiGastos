using System.Diagnostics;
using System.Globalization;
using System.Threading;
using Microsoft.Maui.Networking;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Modelos.Rendiciones;
using RendiGastos.Modelos.Usuario;
using RendiGastos.Scanit.Interfaces;
using RendiGastos.Servicios.BaseDatos;
using RendiGastos.Servicios.Firebase;
using RendiGastos.Servicios.Gastos;

namespace RendiGastos.Servicios.Autenticacion;

public enum MotivoFalloInicioSesion
{
    Ninguno = 0,
    SinConexion,
    ErrorComunicacion,
    CredencialesInvalidas,
    CuentaDeshabilitada,
    DemasiadosIntentos,
    ErrorInesperado,
    PrimeraVezSinConexion,
    AutorizacionOfflineExpirada,
    AccesoOfflineRevocado,
    BloqueoTemporalOffline,
    BloqueoDefinitivoOffline,
    ErrorAlmacenamientoSeguro,
    ErrorTls,
    CanceladaPorSesion
}

public sealed record ResultadoInicioSesion(
    UsuarioLocal? Usuario,
    MotivoFalloInicioSesion MotivoFallo,
    string? MensajeUsuario,
    long GeneracionSesion,
    bool EsSesionOffline = false,
    string? AvisoInformativo = null);

public class AutenticacionServicio : IAutenticacionServicio
{
    public const int MaxDiasOffline = 30;
    public static readonly TimeSpan TimeoutSignInRedLimitada = TimeSpan.FromSeconds(3);

    private readonly FirebaseConexion _firebase;
    private readonly bool _usaFirebaseInyectado;
    private readonly SqliteServicio? _sqlite;
    private readonly IAutenticacionOfflineServicio _autenticacionOffline;
    private const string KeyIdToken = "firebase_id_token";
    private const string KeyRefreshToken = "firebase_refresh_token";
    private const string KeyEmail = "firebase_email";
    private const string KeyExpiration = "firebase_token_expiration";
    private const string KeyLocalId = "firebase_local_id";
    private const string KeyUltimaValidacionOnline = "firebase_last_online_validation";
    private const string KeySesionInvalidada = "auth_sesion_invalidada";

    private enum EstadoMarcaInvalidacion
    {
        NoInvalidada,
        Invalidada,
        NoVerificable
    }

    private enum EstadoSesionSqlite
    {
        ActivaONoRegistrada,
        Cerrada,
        NoVerificable
    }

    private readonly object _estadoSesionSync = new();
    private EstadoSesionLocal _estadoSesion = EstadoSesionLocal.SinSesion;
    private string? _uidActual;
    private bool _autenticadoEnEjecucionActual;
    private string? _uidAutorizadoEjecucionActual;
    private long _generacionAutorizadaEjecucionActual;
    private DateTime _ultimaValidacionOnlineUtc;
    private DateTime _ultimaObservacionUtcEnMemoria;
    private long _ultimaObservacionElapsedMsEnMemoria;
    private bool _limpiezaTokensRealizada;
    private int _precalentamientoIniciado;
    private long _generacionSesion;
    private long _ultimaGeneracionNotificada;
    private long _secuenciaTrazaAcceso;

    public static AutenticacionServicio? InstanciaActiva { get; private set; }

    /// <summary>
    /// Precalienta de forma asíncrona, segura e idempotente el almacén cifrado y SQLite durante
    /// la pantalla de bienvenida para eliminar el costo de inicialización en frío del primer acceso.
    /// No autentica, no restaura sesiones y no altera el estado de sesión (DA-01).
    /// </summary>
    internal void PrecalentarRecursosAccesoEnSegundoPlano()
    {
        if (Interlocked.CompareExchange(ref _precalentamientoIniciado, 1, 0) != 0)
            return;

        AlmacenSeguroSincronizacion.PrecalentarEnSegundoPlano();

        if (_sqlite is not null)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _sqlite.ObtenerConexionAsync().ConfigureAwait(false);
                    await AsegurarLimpiezaTokensYDiagnosticoAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"[AUTENTICACION] Aviso en precalentamiento SQLite ({ex.GetType().Name}).");
                }
            });
        }
    }

    public EstadoSesionLocal EstadoSesion
    {
        get
        {
            lock (_estadoSesionSync)
            {
                return _estadoSesion;
            }
        }
    }

    public long GeneracionSesion
    {
        get
        {
            lock (_estadoSesionSync)
            {
                return _generacionSesion;
            }
        }
    }

    public event Action? SesionCambiada;

    public AutenticacionServicio(
        SqliteServicio? sqlite = null,
        FirebaseConexion? firebase = null,
        IAutenticacionOfflineServicio? autenticacionOffline = null)
    {
        _usaFirebaseInyectado = firebase is not null;
        _firebase = firebase ?? new FirebaseConexion();
        _sqlite = sqlite;
        _autenticacionOffline = autenticacionOffline ?? new AutenticacionOfflineServicio();
        InstanciaActiva = this;
    }

    private bool EsEstadoSesionActivoBloqueado()
    {
        return _estadoSesion is EstadoSesionLocal.SesionOnlineValida or EstadoSesionLocal.SesionOfflineLocalValida;
    }

    private bool TieneSesionValidaBloqueado(out long generacionExpiradaANotificar)
    {
        generacionExpiradaANotificar = 0;

        if (!EsEstadoSesionActivoBloqueado() ||
            !_autenticadoEnEjecucionActual ||
            string.IsNullOrWhiteSpace(_uidActual) ||
            string.Equals(_uidActual, "usuario_local", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(_uidAutorizadoEjecucionActual, _uidActual, StringComparison.Ordinal) ||
            _generacionAutorizadaEjecucionActual <= 0 ||
            _generacionAutorizadaEjecucionActual != _generacionSesion)
        {
            return false;
        }

        if (_ultimaValidacionOnlineUtc == default)
        {
            return false;
        }

        var ahoraUtc = DateTime.UtcNow;
        var estadoReloj = _autenticacionOffline.EvaluarVigenciaYRelojEnMemoria(
            _ultimaValidacionOnlineUtc,
            _ultimaObservacionUtcEnMemoria != default ? _ultimaObservacionUtcEnMemoria : _ultimaValidacionOnlineUtc,
            _ultimaObservacionElapsedMsEnMemoria);

        if (!estadoReloj.EsValido || (ahoraUtc - _ultimaValidacionOnlineUtc) > TimeSpan.FromDays(MaxDiasOffline))
        {
            // Invalidación inmediata en memoria ante expiración (>30 días) o manipulación de reloj durante sesión activa.
            _uidActual = null;
            _estadoSesion = EstadoSesionLocal.SesionExpirada;
            _autenticadoEnEjecucionActual = false;
            _uidAutorizadoEjecucionActual = null;
            _generacionAutorizadaEjecucionActual = 0;
            _ultimaObservacionUtcEnMemoria = default;
            _ultimaObservacionElapsedMsEnMemoria = 0;
            _generacionSesion++;
            generacionExpiradaANotificar = _generacionSesion;
            return false;
        }

        // Actualizar marca de observación en memoria sin E/S (evita escrituras excesivas en SecureStorage).
        if (ahoraUtc > _ultimaObservacionUtcEnMemoria)
        {
            _ultimaObservacionUtcEnMemoria = ahoraUtc;
        }
        _ultimaObservacionElapsedMsEnMemoria = Environment.TickCount64;

        return true;
    }

    private void ProcesarExpiracionFueraDeBloqueo(long generacionExpirada)
    {
        if (generacionExpirada <= 0)
            return;

        LimpiarEstadosTemporalesEnMemoria();
        NotificarCambioSesion(generacionExpirada);
    }

    public bool TieneSesionValida()
    {
        bool valida;
        long genExpirada;
        lock (_estadoSesionSync)
        {
            valida = TieneSesionValidaBloqueado(out genExpirada);
        }

        ProcesarExpiracionFueraDeBloqueo(genExpirada);
        return valida;
    }

    public bool TieneAutorizacionRemotaValida()
    {
        bool valida;
        long genExpirada;
        lock (_estadoSesionSync)
        {
            valida = TieneSesionValidaBloqueado(out genExpirada) &&
                     _estadoSesion == EstadoSesionLocal.SesionOnlineValida;
        }

        ProcesarExpiracionFueraDeBloqueo(genExpirada);
        return valida;
    }

    public string? ObtenerUidActual()
    {
        string? uid;
        long genExpirada;
        lock (_estadoSesionSync)
        {
            uid = TieneSesionValidaBloqueado(out genExpirada) ? _uidActual : null;
        }

        ProcesarExpiracionFueraDeBloqueo(genExpirada);
        return uid;
    }

    public (long Generacion, string? Uid) ObtenerInstantaneaSesion()
    {
        (long Generacion, string? Uid) instantanea;
        long genExpirada;
        lock (_estadoSesionSync)
        {
            bool valida = TieneSesionValidaBloqueado(out genExpirada);
            instantanea = (_generacionSesion, valida ? _uidActual : null);
        }

        ProcesarExpiracionFueraDeBloqueo(genExpirada);
        return instantanea;
    }

    public bool EsSesionVigente(long generacionEsperada, string? uidEsperado)
    {
        if (generacionEsperada <= 0 || string.IsNullOrWhiteSpace(uidEsperado))
        {
            return false;
        }

        bool vigente;
        long genExpirada;
        lock (_estadoSesionSync)
        {
            bool valida = TieneSesionValidaBloqueado(out genExpirada);
            vigente = valida &&
                      _generacionSesion == generacionEsperada &&
                      string.Equals(_uidActual, uidEsperado, StringComparison.Ordinal);
        }

        ProcesarExpiracionFueraDeBloqueo(genExpirada);
        return vigente;
    }

    public async Task<UsuarioLocal?> IniciarSesionAsync(string correo, string contrasena)
    {
        var resultado = await IniciarSesionConDetalleAsync(correo, contrasena);
        return resultado.Usuario;
    }

    public async Task<ResultadoInicioSesion> IniciarSesionConDetalleAsync(
        string correo,
        string contrasena,
        CancellationToken cancellationToken = default)
    {
        long opId = Interlocked.Increment(ref _secuenciaTrazaAcceso);
        var swOp = Stopwatch.StartNew();
        long generacionANotificar = 0;
        EstadoSesionLocal estadoPrevio;
        var accesoRedInicial = ObtenerEstadoConectividadSeguro();
        AlmacenSeguroSincronizacion.TrazarAuthSegura($"[ACC-TRACE] op={opId} AUTH_START net={accesoRedInicial} state={EstadoSesion} gen={GeneracionSesion}");

        await _edicionCuenta.WaitAsync(cancellationToken);
        try
        {
            lock (_estadoSesionSync)
            {
                estadoPrevio = _estadoSesion;
                if (!EsEstadoSesionActivoBloqueado())
                {
                    _estadoSesion = EstadoSesionLocal.Autenticando;
                }
            }

            // Si el SO confirma ausencia total de conectividad (ej. modo avión), evaluar directamente
            // el flujo offline local sin depender de una llamada HTTP remota fallida, conservando
            // íntegramente todas las restricciones de seguridad (auth_sesion_invalidada, HMAC, 30d, bloqueo, PBKDF2).
            if (EsSinConectividadConfirmada())
            {
                AlmacenSeguroSincronizacion.TrazarAuthSegura($"[OFF-AUTH] op={opId} OFF_AUTH_NO_NETWORK net=None");
                AlmacenSeguroSincronizacion.TrazarAuthSegura($"[OFF-AUTH] op={opId} OFF_AUTH_FALLBACK_SELECTED");
                var (resultadoSinRed, genSinRed) = await IntentarInicioSesionOfflineInternoAsync(
                    correo,
                    contrasena,
                    estadoPrevio,
                    cancellationToken);
                generacionANotificar = genSinRed;
                AlmacenSeguroSincronizacion.TrazarAuthSegura($"[ACC-TRACE] op={opId} AUTH_DONE mode=offline ok={resultadoSinRed.Usuario is not null} reason={resultadoSinRed.MotivoFallo} gen={resultadoSinRed.GeneracionSesion} ms={swOp.ElapsedMilliseconds}");
                return resultadoSinRed;
            }

            bool sinRedAntes = EsRedSinAccesoInternet();
            bool redAparentementeLimitada = accesoRedInicial is NetworkAccess.Local or NetworkAccess.ConstrainedInternet;
            TimeSpan timeoutOnline = redAparentementeLimitada
                ? TimeoutSignInRedLimitada
                : FirebaseConexion.TimeoutSignInPorDefecto;

            // Solapar la derivación PBKDF2-HMAC-SHA256 (600,000 iteraciones, obligatoria por DO-04)
            // con la latencia de red de Firebase únicamente cuando la red reporta Internet:
            // si la red es Local o ConstrainedInternet evitamos competir por CPU con la verificación offline inminente.
            Task<AutenticacionOfflineServicio.ClaveOfflinePrederivada?>? tareaPreDerivacion = null;
            AutenticacionOfflineServicio.ClaveOfflinePrederivada? clavePrederivada = null;
            if (!redAparentementeLimitada &&
                accesoRedInicial == NetworkAccess.Internet &&
                _autenticacionOffline is AutenticacionOfflineServicio &&
                !string.IsNullOrEmpty(contrasena))
            {
                string contrasenaLocal = contrasena;
                tareaPreDerivacion = Task.Run<AutenticacionOfflineServicio.ClaveOfflinePrederivada?>(() =>
                {
                    try
                    {
                        return AutenticacionOfflineServicio.PreDerivarClaveOffline(contrasenaLocal);
                    }
                    catch
                    {
                        return null;
                    }
                });
            }

            try
            {
                var detalleFirebase = await _firebase.SignInDetalladoAsync(
                    correo,
                    contrasena,
                    timeout: timeoutOnline,
                    cancellationToken: cancellationToken);

                AlmacenSeguroSincronizacion.TrazarAuthSegura($"[ACC-TRACE] op={opId} REMOTE_RESULT ok={detalleFirebase.Exito} err={detalleFirebase.TipoError} http={detalleFirebase.CodigoHttp?.ToString() ?? "none"} hasDate={detalleFirebase.FechaServidorUtc.HasValue} fallbackEligible={detalleFirebase.EsElegibleParaFallbackOffline} ms={swOp.ElapsedMilliseconds}");

                if (!detalleFirebase.Exito ||
                    string.IsNullOrEmpty(detalleFirebase.IdToken) ||
                    string.IsNullOrEmpty(detalleFirebase.LocalId) ||
                    string.Equals(detalleFirebase.LocalId, "usuario_local", StringComparison.OrdinalIgnoreCase))
                {
                    // Checkpoint B: evaluar fallback offline ÚNICAMENTE ante fallos de transporte estrictamente elegibles.
                    if (detalleFirebase.EsElegibleParaFallbackOffline)
                    {
                        AlmacenSeguroSincronizacion.TrazarAuthSegura($"[OFF-AUTH] op={opId} OFF_AUTH_NO_NETWORK err={detalleFirebase.TipoError}");
                        AlmacenSeguroSincronizacion.TrazarAuthSegura($"[OFF-AUTH] op={opId} OFF_AUTH_FALLBACK_SELECTED");
                        var (resultadoOfflineLogin, genOffline) = await IntentarInicioSesionOfflineInternoAsync(
                            correo,
                            contrasena,
                            estadoPrevio,
                            cancellationToken);
                        generacionANotificar = genOffline;
                        AlmacenSeguroSincronizacion.TrazarAuthSegura($"[ACC-TRACE] op={opId} AUTH_DONE mode=offline_fallback ok={resultadoOfflineLogin.Usuario is not null} reason={resultadoOfflineLogin.MotivoFallo} gen={resultadoOfflineLogin.GeneracionSesion} ms={swOp.ElapsedMilliseconds}");
                        return resultadoOfflineLogin;
                    }

                    // Ante rechazo definitivo de identidad (cuenta deshabilitada o eliminada),
                    // revocar la autorización offline SOLO si corresponde a ese correo (no afectar a otra cuenta).
                    if (detalleFirebase.TipoError is TipoErrorFirebase.CuentaDeshabilitada or TipoErrorFirebase.UsuarioNoEncontrado)
                    {
                        await _autenticacionOffline.RevocarAutorizacionSiCorreoCoincideAsync(correo);
                    }

                    RestaurarEstadoSiEstabaAutenticando(estadoPrevio);
                    Debug.WriteLine($"[AUTENTICACION] Login online fallido ({detalleFirebase.TipoError})");
                    var (motivo, mensajeUsuario) = ClasificarFalloSignInFirebase(detalleFirebase, sinRedAntes || EsRedSinAccesoInternet());
                    Debug.WriteLine($"[ACC-TRACE] op={opId} AUTH_DONE mode=online ok=False reason={motivo} ms={swOp.ElapsedMilliseconds}");
                    return new ResultadoInicioSesion(null, motivo, mensajeUsuario, 0);
                }

                string localId = detalleFirebase.LocalId;
                string idToken = detalleFirebase.IdToken;
                string? refreshToken = detalleFirebase.RefreshToken;
                int expiresIn = detalleFirebase.ExpiresIn;

                // 1. Invalidar inmediatamente cualquier sesión anterior y limpiar estado temporal
                // antes de persistir la nueva sesión (H-008).
                generacionANotificar = InvalidarEstadoEnMemoriaYLimpiarTemporal(EstadoSesionLocal.Autenticando);

                // 2. Persistir completamente la nueva sesión y sus datos de perfil antes de publicarla (H-007).
                var ahoraUtc = DateTime.UtcNow;
                var fechaValidacionOnlineUtc = ResolverFechaValidacionOnlineUtc(detalleFirebase.FechaServidorUtc, ahoraUtc);
                _firebase.EstablecerTokens(idToken, refreshToken);
                _firebase.EstablecerLocalId(localId);

                var expiracion = CalcularExpiracion(expiresIn);

                if (!string.IsNullOrWhiteSpace(_firebase.NombreActual))
                    Preferences.Set($"nombre_usuario_{correo.ToLowerInvariant()}", _firebase.NombreActual);
                var nombreGuardado = Preferences.Get($"nombre_usuario_{correo.ToLowerInvariant()}", string.Empty);
                var usuarioLocal = new UsuarioLocal
                {
                    Uid = localId,
                    Correo = correo,
                    NombreCompleto = !string.IsNullOrWhiteSpace(nombreGuardado) ? nombreGuardado : correo,
                    Token = string.Empty,
                    FechaExpiracionToken = expiracion,
                    SesionIniciada = true
                };

                // Ejecutar persistencia segura (almacén cifrado) y persistencia SQLite en paralelo.
                var tareaGuardarSesion = GuardarSesionAsync(correo, localId, idToken, refreshToken, expiresIn, fechaValidacionOnlineUtc);
                var tareaGuardarSqlite = Task.Run(async () =>
                {
                    await AsegurarLimpiezaTokensYDiagnosticoAsync().ConfigureAwait(false);
                    return await GuardarUsuarioLocalEnSqliteAsync(usuarioLocal).ConfigureAwait(false);
                });

                await Task.WhenAll(tareaGuardarSesion, tareaGuardarSqlite);
                var sesionGuardada = tareaGuardarSesion.Result;
                var sqliteGuardado = tareaGuardarSqlite.Result;
                if (!sesionGuardada || !sqliteGuardado)
                {
                    Debug.WriteLine($"[AUTENTICACION] op={opId} Login autenticado remotamente pero fallo la persistencia local obligatoria (storage={sesionGuardada}, sqlite={sqliteGuardado}).");
                    var (_, genInvalidada) = await CerrarSesionInternoAsync(MotivoCierreSesion.InvalidacionSeguridad);
                    generacionANotificar = genInvalidada;
                    return new ResultadoInicioSesion(
                        null,
                        MotivoFalloInicioSesion.ErrorInesperado,
                        "No se pudo iniciar sesión. Inténtalo nuevamente.",
                        0);
                }

                // 3. Crear o reemplazar la autorización offline única del dispositivo (DT-01, DT-03).
                var swOffline = Stopwatch.StartNew();
                ResultadoHabilitacionOffline resultadoOffline;
                if (_autenticacionOffline is AutenticacionOfflineServicio offlineConcreto)
                {
                    if (tareaPreDerivacion is not null)
                    {
                        try
                        {
                            clavePrederivada = await tareaPreDerivacion.WaitAsync(cancellationToken);
                        }
                        catch (OperationCanceledException)
                        {
                            clavePrederivada = null;
                        }
                    }

                    resultadoOffline = await offlineConcreto.CrearOActualizarAutorizacionConPrederivadaAsync(
                        localId,
                        correo,
                        contrasena,
                        detalleFirebase.FechaServidorUtc,
                        clavePrederivada,
                        cancellationToken);
                }
                else
                {
                    resultadoOffline = await _autenticacionOffline.CrearOActualizarAutorizacionAsync(
                        localId,
                        correo,
                        contrasena,
                        detalleFirebase.FechaServidorUtc,
                        cancellationToken);
                }
                swOffline.Stop();

                // Si la operación fue cancelada durante PBKDF2/persistencia offline, jamás publicar sesión degradada.
                if (cancellationToken.IsCancellationRequested)
                {
                    Debug.WriteLine($"[OFF-AUTH] op={opId} OFF_AUTH_CREATE_CANCELLED_ABORT ms={swOffline.ElapsedMilliseconds}");
                    var motivoCancel = resultadoOffline.RevocacionAnteriorConfirmada
                        ? MotivoCierreSesion.RecreacionActividadOFalloNavegacion
                        : MotivoCierreSesion.InvalidacionSeguridad;
                    var (_, genCancelada) = await CerrarSesionInternoAsync(motivoCancel);
                    generacionANotificar = genCancelada;
                    return new ResultadoInicioSesion(
                        null,
                        MotivoFalloInicioSesion.CanceladaPorSesion,
                        "La solicitud fue cancelada. Inténtalo nuevamente.",
                        0);
                }

                string? avisoInformativo = null;
                if (resultadoOffline.Habilitado)
                {
                    AlmacenSeguroSincronizacion.TrazarAuthSegura($"[OFF-AUTH] op={opId} OFF_AUTH_RECORD_CREATED ms={swOffline.ElapsedMilliseconds}");
                }
                else
                {
                    AlmacenSeguroSincronizacion.TrazarAuthSegura($"[OFF-AUTH] op={opId} OFF_AUTH_RECORD_NOT_CREATED revPrevOk={resultadoOffline.RevocacionAnteriorConfirmada} ms={swOffline.ElapsedMilliseconds}");
                    if (!resultadoOffline.RevocacionAnteriorConfirmada)
                    {
                        Debug.WriteLine("[AUTENTICACION] Fallo la habilitacion offline y no pudo confirmarse revocacion previa: aplicando fail-closed (DT-03).");
                        var (_, genInvalidada) = await CerrarSesionInternoAsync(MotivoCierreSesion.InvalidacionSeguridad);
                        generacionANotificar = genInvalidada;
                        return new ResultadoInicioSesion(
                            null,
                            MotivoFalloInicioSesion.ErrorAlmacenamientoSeguro,
                            "No se pudo validar el acceso seguro. Intenta nuevamente con conexión a internet.",
                            0);
                    }

                    // DT-03: revocación anterior confirmada -> permitir sesión exclusivamente online e informar.
                    avisoInformativo = "Iniciaste sesión en línea, pero no se pudo habilitar el acceso sin conexión en este dispositivo.";
                    Debug.WriteLine("[AUTENTICACION] Sesion online habilitada en modo degradado sin acceso offline (revocacion previa confirmada).");
                }

                bool marcaDesactivada = MarcarSesionInvalidada(false);
                if (!marcaDesactivada)
                {
                    Debug.WriteLine("[AUTENTICACION] No se pudo limpiar la marca de invalidacion tras autenticar.");
                    var (_, genInvalidada) = await CerrarSesionInternoAsync(MotivoCierreSesion.InvalidacionSeguridad);
                    generacionANotificar = genInvalidada;
                    return new ResultadoInicioSesion(
                        null,
                        MotivoFalloInicioSesion.ErrorInesperado,
                        "No se pudo iniciar sesión. Inténtalo nuevamente.",
                        0);
                }

                // 4. Publicar la nueva sesión online autorizada para la ejecución actual únicamente
                // después de completar todas las garantías de H-007, H-008 y DT-03.
                generacionANotificar = PublicarSesionActivaYLimpiarTemporal(
                    localId,
                    fechaValidacionOnlineUtc,
                    EstadoSesionLocal.SesionOnlineValida,
                    forzarNuevaGeneracion: true,
                    autorizarEjecucionActual: true);

                Debug.WriteLine($"[ACC-TRACE] op={opId} AUTH_DONE mode=online ok=True offlineEnabled={resultadoOffline.Habilitado} gen={generacionANotificar} ms={swOp.ElapsedMilliseconds}");

                return new ResultadoInicioSesion(
                    usuarioLocal,
                    MotivoFalloInicioSesion.Ninguno,
                    null,
                    generacionANotificar,
                    EsSesionOffline: false,
                    AvisoInformativo: avisoInformativo);
            }
            finally
            {
                if (clavePrederivada is not null)
                {
                    clavePrederivada.Dispose();
                }
                else if (tareaPreDerivacion is not null)
                {
                    _ = tareaPreDerivacion.ContinueWith(
                        t =>
                        {
                            if (t.IsCompletedSuccessfully)
                            {
                                t.Result?.Dispose();
                            }
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }
            }
        }
        catch (OperationCanceledException)
        {
            RestaurarEstadoSiEstabaAutenticando(EstadoSesionLocal.SinSesion);
            Debug.WriteLine($"[ACC-TRACE] op={opId} AUTH_CANCELLED ms={swOp.ElapsedMilliseconds}");
            return new ResultadoInicioSesion(
                null,
                MotivoFalloInicioSesion.CanceladaPorSesion,
                "La solicitud fue cancelada. Inténtalo nuevamente.",
                0);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AUTENTICACION] op={opId} Error inesperado en login ({ex.GetType().Name}).");
            RestaurarEstadoSiEstabaAutenticando(EstadoSesionLocal.SinSesion);
            return new ResultadoInicioSesion(
                null,
                MotivoFalloInicioSesion.ErrorInesperado,
                "No se pudo iniciar sesión. Inténtalo nuevamente.",
                0);
        }
        finally
        {
            _edicionCuenta.Release();
            if (generacionANotificar > 0)
            {
                NotificarCambioSesion(generacionANotificar);
            }
        }
    }

    private async Task<(ResultadoInicioSesion Resultado, long GeneracionANotificar)> IntentarInicioSesionOfflineInternoAsync(
        string correo,
        string contrasena,
        EstadoSesionLocal estadoPrevio,
        CancellationToken cancellationToken)
    {
        // OBS-OFF-02 / H-007: jamás eludir auth_sesion_invalidada ni estado pendiente de limpieza.
        if (estadoPrevio == EstadoSesionLocal.RevocacionPendienteLimpieza)
        {
            AlmacenSeguroSincronizacion.TrazarAuthSegura("[OFF-AUTH] OFF_AUTH_MARKER_BLOCKED cause=RevocacionPendienteLimpieza");
            return (new ResultadoInicioSesion(
                null,
                MotivoFalloInicioSesion.AccesoOfflineRevocado,
                "Conéctate a internet para volver a habilitar tu acceso.",
                0), 0);
        }

        var estadoMarca = EvaluarMarcaInvalidacion();
        AlmacenSeguroSincronizacion.TrazarAuthSegura($"[OFF-AUTH] OFF_AUTH_PRECHECK estadoPrevio={estadoPrevio} marcaInvalidada={estadoMarca}");
        if (estadoMarca == EstadoMarcaInvalidacion.Invalidada)
        {
            AlmacenSeguroSincronizacion.TrazarAuthSegura("[OFF-AUTH] OFF_AUTH_MARKER_BLOCKED cause=auth_sesion_invalidada");
            RestaurarEstadoSiEstabaAutenticando(estadoPrevio);
            return (new ResultadoInicioSesion(
                null,
                MotivoFalloInicioSesion.AccesoOfflineRevocado,
                "Conéctate a internet para volver a habilitar tu acceso.",
                0), 0);
        }

        if (estadoMarca == EstadoMarcaInvalidacion.NoVerificable)
        {
            AlmacenSeguroSincronizacion.TrazarAuthSegura("[OFF-AUTH] OFF_AUTH_RECORD_INVALID cause=marca_no_verificable");
            RestaurarEstadoSiEstabaAutenticando(estadoPrevio);
            return (new ResultadoInicioSesion(
                null,
                MotivoFalloInicioSesion.ErrorAlmacenamientoSeguro,
                "No se pudo validar el acceso seguro. Intenta nuevamente con conexión a internet.",
                0), 0);
        }

        var verificacion = await _autenticacionOffline.VerificarAccesoOfflineAsync(correo, contrasena, cancellationToken);
        if (!verificacion.Autorizado)
        {
            RegistrarEtapaRechazoOffline(verificacion.MotivoRechazo);
            if (verificacion.RequiereRevocacionSeguridad)
            {
                MarcarSesionInvalidada(true);
                if (!verificacion.RevocacionConfirmada)
                {
                    lock (_estadoSesionSync)
                    {
                        _estadoSesion = EstadoSesionLocal.RevocacionPendienteLimpieza;
                    }
                }
                else
                {
                    RestaurarEstadoSiEstabaAutenticando(EstadoSesionLocal.SesionInvalidada);
                }
            }
            else
            {
                RestaurarEstadoSiEstabaAutenticando(estadoPrevio);
            }

            var (motivoOffline, mensajeOffline) = MapearRechazoOffline(verificacion);
            return (new ResultadoInicioSesion(null, motivoOffline, mensajeOffline, 0), 0);
        }

        if (string.IsNullOrWhiteSpace(verificacion.Uid) ||
            string.Equals(verificacion.Uid, "usuario_local", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(verificacion.CorreoNormalizado))
        {
            System.Diagnostics.Debug.WriteLine("[OFF-AUTH] OFF_AUTH_RECORD_INVALID");
            RestaurarEstadoSiEstabaAutenticando(estadoPrevio);
            return (new ResultadoInicioSesion(
                null,
                MotivoFalloInicioSesion.ErrorAlmacenamientoSeguro,
                "No se pudo validar el acceso seguro. Intenta nuevamente con conexión a internet.",
                0), 0);
        }

        AlmacenSeguroSincronizacion.TrazarAuthSegura("[OFF-AUTH] OFF_AUTH_LOCAL_VALIDATED");

        // 1. Invalidar cualquier estado previo en memoria y limpiar cachés H-008.
        long generacionANotificar = InvalidarEstadoEnMemoriaYLimpiarTemporal(EstadoSesionLocal.Autenticando);

        // 2. Nunca fabricar tokens Firebase; limpiar tokens activos en memoria de _firebase.
        try
        {
            await _firebase.SignOutAsync();
        }
        catch
        {
            // Continuar manteniendo aislamiento sin tokens en memoria
        }

        // 3. Asegurar metadatos de identidad en SecureStorage para compatibilidad con vistas protegidas
        // (Inicio.xaml.cs y MenuLateral.xaml.cs leen "firebase_email") sin fabricar tokens Firebase.
        bool identidadSeguraOk = await AsegurarIdentidadOfflineEnSecureStorageAsync(
            verificacion.Uid,
            verificacion.CorreoNormalizado,
            verificacion.LastOnlineValidationUtc);

        if (!identidadSeguraOk)
        {
            AlmacenSeguroSincronizacion.TrazarAuthSegura("[OFF-AUTH] OFF_AUTH_IDENTITY_STORAGE_FAIL");
            generacionANotificar = InvalidarEstadoEnMemoriaYLimpiarTemporal(EstadoSesionLocal.SinSesion);
            return (new ResultadoInicioSesion(
                null,
                MotivoFalloInicioSesion.ErrorAlmacenamientoSeguro,
                "No se pudo validar el acceso seguro. Intenta nuevamente con conexión a internet.",
                0), generacionANotificar);
        }

        await AsegurarLimpiezaTokensYDiagnosticoAsync();

        var nombreGuardado = Preferences.Get($"nombre_usuario_{verificacion.CorreoNormalizado}", string.Empty);
        var usuarioLocal = new UsuarioLocal
        {
            Uid = verificacion.Uid,
            Correo = verificacion.CorreoNormalizado,
            NombreCompleto = !string.IsNullOrWhiteSpace(nombreGuardado) ? nombreGuardado : verificacion.CorreoNormalizado,
            Token = string.Empty,
            FechaExpiracionToken = DateTime.MinValue,
            SesionIniciada = true
        };

        var sqliteGuardado = await GuardarUsuarioLocalEnSqliteAsync(usuarioLocal);
        if (!sqliteGuardado)
        {
            generacionANotificar = InvalidarEstadoEnMemoriaYLimpiarTemporal(EstadoSesionLocal.SinSesion);
            return (new ResultadoInicioSesion(
                null,
                MotivoFalloInicioSesion.ErrorInesperado,
                "No se pudo iniciar sesión. Inténtalo nuevamente.",
                0), generacionANotificar);
        }

        // 4. Publicar sesión estrictamente LOCAL (SesionOfflineLocalValida) conservando LastOnlineValidationUtc original (DT-02).
        generacionANotificar = PublicarSesionActivaYLimpiarTemporal(
            verificacion.Uid,
            verificacion.LastOnlineValidationUtc,
            EstadoSesionLocal.SesionOfflineLocalValida,
            forzarNuevaGeneracion: true,
            autorizarEjecucionActual: true);

        AlmacenSeguroSincronizacion.TrazarAuthSegura("[OFF-AUTH] OFF_AUTH_SESSION_PUBLISHED");

        return (new ResultadoInicioSesion(
            usuarioLocal,
            MotivoFalloInicioSesion.Ninguno,
            null,
            generacionANotificar,
            EsSesionOffline: true), generacionANotificar);
    }

    private async Task<bool> AsegurarIdentidadOfflineEnSecureStorageAsync(
        string uid,
        string correoNormalizado,
        DateTime ultimaValidacionOnlineUtc)
    {
        try
        {
            var localIdPrevio = await AlmacenSeguroSincronizacion.GetAsync(KeyLocalId);
            string[]? clavesAEliminar = null;
            if (!string.IsNullOrWhiteSpace(localIdPrevio) &&
                !string.Equals(localIdPrevio, uid, StringComparison.Ordinal))
            {
                // Nunca conservar tokens Firebase residuales de otro UID distinto.
                clavesAEliminar = new[] { KeyIdToken, KeyRefreshToken, KeyExpiration };
            }

            await AlmacenSeguroSincronizacion.ApplyBatchAsync(
                keysToRemove: clavesAEliminar,
                entriesToSet: new[]
                {
                    new KeyValuePair<string, string>(KeyEmail, correoNormalizado),
                    new KeyValuePair<string, string>(KeyLocalId, uid),
                    new KeyValuePair<string, string>(KeyUltimaValidacionOnline, ultimaValidacionOnlineUtc.ToUniversalTime().ToString("O"))
                });
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AUTENTICACION] Error asegurando identidad offline en SecureStorage ({ex.GetType().Name}).");
            return false;
        }
    }

    private static (MotivoFalloInicioSesion Motivo, string MensajeUsuario) MapearRechazoOffline(
        ResultadoVerificacionOffline verificacion)
    {
        return verificacion.MotivoRechazo switch
        {
            MotivoRechazoOffline.NoHabilitadoEnDispositivo =>
                (MotivoFalloInicioSesion.PrimeraVezSinConexion,
                 "Para iniciar sesión por primera vez en este dispositivo, necesitas conexión a internet."),

            MotivoRechazoOffline.AutorizacionRevocada =>
                (MotivoFalloInicioSesion.AccesoOfflineRevocado,
                 "Conéctate a internet para volver a habilitar tu acceso."),

            MotivoRechazoOffline.AutorizacionExpirada =>
                (MotivoFalloInicioSesion.AutorizacionOfflineExpirada,
                 "Tu acceso sin conexión ha vencido. Conéctate a internet para validar tu cuenta."),

            MotivoRechazoOffline.BloqueoTemporal =>
                (MotivoFalloInicioSesion.BloqueoTemporalOffline,
                 $"Demasiados intentos fallidos. Espera {FormatearEsperaBloqueo(verificacion.EsperaRestanteBloqueo)} antes de intentar nuevamente."),

            MotivoRechazoOffline.BloqueoDefinitivoRevocado =>
                (MotivoFalloInicioSesion.BloqueoDefinitivoOffline,
                 "El acceso sin conexión fue bloqueado por seguridad. Conéctate a internet para iniciar sesión."),

            MotivoRechazoOffline.CredencialesInvalidas =>
                verificacion.EsperaRestanteBloqueo is { TotalSeconds: > 0 } espera
                    ? (MotivoFalloInicioSesion.CredencialesInvalidas,
                       $"Usuario o contraseña incorrectos. Espera {FormatearEsperaBloqueo(espera)} antes de intentar nuevamente.")
                    : (MotivoFalloInicioSesion.CredencialesInvalidas,
                       "Usuario o contraseña incorrectos."),

            MotivoRechazoOffline.AnomaliaReloj or
            MotivoRechazoOffline.AlmacenamientoCorruptoOInaccesible or
            MotivoRechazoOffline.ErrorPersistenciaBloqueo =>
                (MotivoFalloInicioSesion.ErrorAlmacenamientoSeguro,
                 "No se pudo validar el acceso seguro. Intenta nuevamente con conexión a internet."),

            _ =>
                (MotivoFalloInicioSesion.ErrorInesperado,
                 "No se pudo iniciar sesión. Inténtalo nuevamente.")
        };
    }

    private static string FormatearEsperaBloqueo(TimeSpan? espera)
    {
        if (espera is null || espera.Value.TotalSeconds <= 1)
            return "unos segundos";

        var segundosTotales = (int)Math.Ceiling(espera.Value.TotalSeconds);
        if (segundosTotales < 60)
            return segundosTotales == 1 ? "1 segundo" : $"{segundosTotales} segundos";

        var minutos = (int)Math.Ceiling(segundosTotales / 60.0);
        return minutos == 1 ? "1 minuto" : $"{minutos} minutos";
    }

    private void RestaurarEstadoSiEstabaAutenticando(EstadoSesionLocal estadoPrevio)
    {
        lock (_estadoSesionSync)
        {
            if (_estadoSesion == EstadoSesionLocal.Autenticando)
            {
                _estadoSesion = estadoPrevio == EstadoSesionLocal.Autenticando
                    ? EstadoSesionLocal.SinSesion
                    : estadoPrevio;
            }
        }
    }

    private static DateTime ResolverFechaValidacionOnlineUtc(DateTime? fechaServidorUtc, DateTime ahoraLocalUtc)
    {
        if (fechaServidorUtc.HasValue)
        {
            var serverUtc = fechaServidorUtc.Value.ToUniversalTime();
            if (serverUtc.Year >= 2024 && serverUtc.Year <= 2100 &&
                (ahoraLocalUtc - serverUtc).Duration() <= TimeSpan.FromMinutes(15))
            {
                return serverUtc;
            }
        }

        return ahoraLocalUtc;
    }

    private static (MotivoFalloInicioSesion Motivo, string MensajeUsuario) ClasificarFalloSignInFirebase(
        ResultadoSignInFirebase detalle,
        bool redSinInternet)
    {
        return detalle.TipoError switch
        {
            TipoErrorFirebase.SinInternet or TipoErrorFirebase.FalloDns =>
                redSinInternet
                    ? (MotivoFalloInicioSesion.SinConexion, "No hay conexión a internet. Conéctate para iniciar sesión.")
                    : (MotivoFalloInicioSesion.ErrorComunicacion, "No se pudo conectar con el servicio de autenticación. Inténtalo nuevamente."),
            TipoErrorFirebase.Timeout or TipoErrorFirebase.ServicioTemporalmenteInaccesible =>
                (MotivoFalloInicioSesion.ErrorComunicacion, "No se pudo conectar con el servicio de autenticación. Inténtalo nuevamente."),
            TipoErrorFirebase.ErrorTls =>
                (MotivoFalloInicioSesion.ErrorTls, "No se pudo establecer una conexión segura con el servicio de autenticación."),
            TipoErrorFirebase.CredencialesInvalidas or TipoErrorFirebase.UsuarioNoEncontrado =>
                (MotivoFalloInicioSesion.CredencialesInvalidas, "Usuario o contraseña incorrectos."),
            TipoErrorFirebase.CuentaDeshabilitada =>
                (MotivoFalloInicioSesion.CuentaDeshabilitada, "La cuenta está deshabilitada. Contacta al administrador."),
            TipoErrorFirebase.DemasiadosIntentos =>
                (MotivoFalloInicioSesion.DemasiadosIntentos, "Demasiados intentos. Intenta más tarde."),
            TipoErrorFirebase.CanceladaPorSesion =>
                (MotivoFalloInicioSesion.CanceladaPorSesion, "La solicitud fue cancelada. Inténtalo nuevamente."),
            _ =>
                (MotivoFalloInicioSesion.ErrorInesperado, "No se pudo iniciar sesión. Inténtalo nuevamente.")
        };
    }

    public bool RevocarAutorizacionEnMemoriaSiActiva()
    {
        bool teniaSesionOEstado;
        lock (_estadoSesionSync)
        {
            teniaSesionOEstado = EsEstadoSesionActivoBloqueado() ||
                                 _autenticadoEnEjecucionActual ||
                                 !string.IsNullOrWhiteSpace(_uidActual) ||
                                 !string.IsNullOrWhiteSpace(_uidAutorizadoEjecucionActual);
        }

        if (!teniaSesionOEstado)
            return false;

        var generacionInvalidada = InvalidarEstadoEnMemoriaYLimpiarTemporal(EstadoSesionLocal.SinSesion);
        NotificarCambioSesion(generacionInvalidada);
        return true;
    }

    private static NetworkAccess ObtenerEstadoConectividadSeguro()
    {
        try
        {
            return Connectivity.Current?.NetworkAccess ?? NetworkAccess.Unknown;
        }
        catch
        {
            return NetworkAccess.Unknown;
        }
    }

    private static bool EsSinConectividadConfirmada()
    {
        try
        {
            return Connectivity.Current?.NetworkAccess == NetworkAccess.None;
        }
        catch
        {
            return false;
        }
    }

    private static void RegistrarEtapaRechazoOffline(MotivoRechazoOffline motivo)
    {
        var codigo = motivo switch
        {
            MotivoRechazoOffline.NoHabilitadoEnDispositivo => "OFF_AUTH_RECORD_MISSING",
            MotivoRechazoOffline.AutorizacionRevocada => "OFF_AUTH_MARKER_BLOCKED",
            MotivoRechazoOffline.AutorizacionExpirada => "OFF_AUTH_EXPIRED",
            MotivoRechazoOffline.BloqueoTemporal or MotivoRechazoOffline.BloqueoDefinitivoRevocado => "OFF_AUTH_LOCKED",
            MotivoRechazoOffline.AnomaliaReloj or MotivoRechazoOffline.AlmacenamientoCorruptoOInaccesible or MotivoRechazoOffline.ErrorPersistenciaBloqueo or MotivoRechazoOffline.ParametrosInvalidos => "OFF_AUTH_RECORD_INVALID",
            _ => null
        };

        if (codigo is not null)
        {
            System.Diagnostics.Debug.WriteLine($"[OFF-AUTH] {codigo}");
        }
    }

    private static bool EsRedSinAccesoInternet()
    {
        try
        {
            var acceso = Connectivity.Current?.NetworkAccess;
            return acceso is NetworkAccess.None or NetworkAccess.Local or NetworkAccess.ConstrainedInternet;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> RegistrarUsuarioAsync(Usuario usuario, string contrasena)
    {
        (bool exito, string? localId, string? idToken, string? refreshToken, int expiresIn, string mensaje) resultadoRegistro;
        if (_usaFirebaseInyectado)
        {
            resultadoRegistro = await _firebase.SignUpAsync(usuario.Correo, contrasena);
            if (!TieneSesionValida())
            {
                await _firebase.SignOutAsync();
            }
        }
        else
        {
            // Aislar el alta en una instancia temporal para no retener tokens de registro
            // en la instancia compartida de autenticación ni habilitar acceso privado.
            using var firebaseRegistro = new FirebaseConexion();
            resultadoRegistro = await firebaseRegistro.SignUpAsync(usuario.Correo, contrasena);
        }

        var (exito, localId, _, _, expiresIn, mensaje) = resultadoRegistro;

        if (!exito || string.IsNullOrEmpty(localId))
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Registro fallido: {mensaje}");
            return false;
        }

        var nombreCompleto = $"{usuario.Nombre} {usuario.Apellidos}".Trim();
        if (!string.IsNullOrWhiteSpace(nombreCompleto))
        {
            Preferences.Set($"nombre_usuario_{usuario.Correo.ToLowerInvariant()}", nombreCompleto);
        }

        await AsegurarLimpiezaTokensYDiagnosticoAsync();

        await GuardarUsuarioLocalEnSqliteAsync(new UsuarioLocal
        {
            Uid = localId,
            Correo = usuario.Correo,
            NombreCompleto = !string.IsNullOrWhiteSpace(nombreCompleto) ? nombreCompleto : usuario.Correo,
            Token = string.Empty,
            FechaExpiracionToken = CalcularExpiracion(expiresIn),
            SesionIniciada = false
        });

        Debug.WriteLine("[AUTENTICACION] Registro correcto en Firebase Auth y SQLite.");
        return true;
    }

    public async Task<bool> RecuperarContrasenaAsync(string correo)
    {
        var (exito, mensaje) = await _firebase.ResetPasswordAsync(correo);

        if (!exito)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Recuperacion fallida: {mensaje}");
            return false;
        }

        // Revocación preventiva únicamente si la autorización offline local pertenece a ese mismo correo
        // (una solicitud arbitraria para otra cuenta B no revoca la autorización legítima de A).
        await _autenticacionOffline.RevocarAutorizacionSiCorreoCoincideAsync(correo);
        return true;
    }

    private readonly SemaphoreSlim _edicionCuenta = new(1, 1);

    public async Task<UsuarioLocal?> ObtenerPerfilAsync()
    {
        var uid = ObtenerUidActual();
        if (uid is null) return null;
        var correo = await AlmacenSeguroSincronizacion.GetAsync(KeyEmail);
        if (string.IsNullOrWhiteSpace(correo)) return null;
        return new UsuarioLocal { Uid = uid, Correo = correo,
            NombreCompleto = Preferences.Get($"nombre_usuario_{correo.ToLowerInvariant()}", correo), SesionIniciada = true };
    }

    public async Task<ResultadoRevalidacionRemota> RevalidarSesionSiConectadoAsync()
    {
        var (genInicial, uidInicial) = ObtenerInstantaneaSesion();
        if (!EsSesionVigente(genInicial, uidInicial) || string.IsNullOrWhiteSpace(uidInicial))
        {
            return new ResultadoRevalidacionRemota(EstadoRevalidacionRemota.SinSesionActiva, "No existe una sesión activa.");
        }

        if (TieneAutorizacionRemotaValida())
        {
            return new ResultadoRevalidacionRemota(EstadoRevalidacionRemota.YaOnlineValida);
        }

        long generacionANotificar = 0;
        await _edicionCuenta.WaitAsync();
        try
        {
            if (!EsSesionVigente(genInicial, uidInicial))
            {
                return new ResultadoRevalidacionRemota(EstadoRevalidacionRemota.DescartadaPorCambioSesion);
            }

            var (resultado, genEvento) = await RevalidarSesionRemotaInternoAsync(genInicial, uidInicial);
            generacionANotificar = genEvento;
            return resultado;
        }
        finally
        {
            _edicionCuenta.Release();
            if (generacionANotificar > 0)
            {
                NotificarCambioSesion(generacionANotificar);
            }
        }
    }

    private async Task<(ResultadoRevalidacionRemota Resultado, long GeneracionANotificar)> RevalidarSesionRemotaInternoAsync(
        long genEsperada,
        string uidEsperado)
    {
        if (EvaluarMarcaInvalidacion() != EstadoMarcaInvalidacion.NoInvalidada)
        {
            var (_, genInv) = await CerrarSesionInternoAsync(MotivoCierreSesion.InvalidacionSeguridad);
            return (new ResultadoRevalidacionRemota(EstadoRevalidacionRemota.RevocadaPorServidor, "La sesión fue invalidada."), genInv);
        }

        string? localIdGuardado;
        string? refreshTokenGuardado;
        string? emailGuardado;
        try
        {
            localIdGuardado = await AlmacenSeguroSincronizacion.GetAsync(KeyLocalId);
            refreshTokenGuardado = await AlmacenSeguroSincronizacion.GetAsync(KeyRefreshToken);
            emailGuardado = await AlmacenSeguroSincronizacion.GetAsync(KeyEmail);
        }
        catch
        {
            return (new ResultadoRevalidacionRemota(
                EstadoRevalidacionRemota.RequiereReautenticacionInteractiva,
                "Inicia sesión en línea para validar tu cuenta."), 0);
        }

        if (!string.Equals(localIdGuardado, uidEsperado, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(refreshTokenGuardado) ||
            string.IsNullOrWhiteSpace(emailGuardado))
        {
            return (new ResultadoRevalidacionRemota(
                EstadoRevalidacionRemota.RequiereReautenticacionInteractiva,
                "Inicia sesión en línea para realizar operaciones remotas."), 0);
        }

        // Ejecutar renovación en instancia aislada para evitar contaminación si la sesión cambia durante el await.
        using var firebaseReval = new FirebaseConexion();
        firebaseReval.EstablecerTokens(null, refreshTokenGuardado);
        firebaseReval.EstablecerLocalId(uidEsperado);

        var (renovado, nuevoIdToken, nuevoRefreshToken, expiresIn, _, rechazadoPorServidor, esErrorRed) =
            await firebaseReval.RenovarTokenDetalladoAsync();

        // Descartar resultados tardíos si la sesión cambió o expiró durante la llamada de red (H-008).
        if (!EsSesionVigente(genEsperada, uidEsperado))
        {
            return (new ResultadoRevalidacionRemota(EstadoRevalidacionRemota.DescartadaPorCambioSesion), 0);
        }

        if (rechazadoPorServidor)
        {
            var (_, genInv) = await CerrarSesionInternoAsync(MotivoCierreSesion.InvalidacionSeguridad);
            return (new ResultadoRevalidacionRemota(
                EstadoRevalidacionRemota.RevocadaPorServidor,
                "Tu cuenta o sesión fue revocada. Inicia sesión nuevamente con conexión a internet."), genInv);
        }

        if (!renovado || string.IsNullOrEmpty(nuevoIdToken))
        {
            return (new ResultadoRevalidacionRemota(
                esErrorRed
                    ? EstadoRevalidacionRemota.ErrorTransitorioRed
                    : EstadoRevalidacionRemota.RequiereReautenticacionInteractiva,
                "No se pudo validar la sesión en línea. Revisa tu conexión e intenta nuevamente."), 0);
        }

        var refreshEfectivo = string.IsNullOrWhiteSpace(nuevoRefreshToken) ? refreshTokenGuardado : nuevoRefreshToken;
        _firebase.EstablecerTokens(nuevoIdToken, refreshEfectivo);
        _firebase.EstablecerLocalId(uidEsperado);

        DateTime ultimaValidacionPreservada;
        lock (_estadoSesionSync)
        {
            ultimaValidacionPreservada = _ultimaValidacionOnlineUtc;
        }

        try
        {
            await AlmacenSeguroSincronizacion.SetAsync(KeyIdToken, nuevoIdToken);
            await AlmacenSeguroSincronizacion.SetAsync(KeyRefreshToken, refreshEfectivo);
            await AlmacenSeguroSincronizacion.SetAsync(KeyExpiration, CalcularExpiracion(expiresIn).ToString("O"));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error guardando tokens tras revalidacion ({ex.GetType().Name}).");
            return (new ResultadoRevalidacionRemota(
                EstadoRevalidacionRemota.RequiereReautenticacionInteractiva,
                "No se pudo actualizar la sesión local. Inicia sesión nuevamente."), 0);
        }

        // DT-02: Habilitar capacidad remota (SesionOnlineValida) SIN ampliar la vigencia del verificador offline.
        var genPublicada = PublicarSesionActivaYLimpiarTemporal(
            uidEsperado,
            ultimaValidacionPreservada,
            EstadoSesionLocal.SesionOnlineValida,
            forzarNuevaGeneracion: false,
            autorizarEjecucionActual: false);

        return (new ResultadoRevalidacionRemota(EstadoRevalidacionRemota.RevalidadaOnline), genPublicada);
    }

    public async Task<(bool exito, string mensaje)> ActualizarNombreAsync(string nombre)
    {
        nombre = nombre.Trim();
        if (nombre.Length < 2 || nombre.Length > 100 || nombre.Any(char.IsControl))
            return (false, "Ingresa un nombre entre 2 y 100 caracteres.");
        long generacionANotificar = 0;
        await _edicionCuenta.WaitAsync();
        try
        {
            var (genInicial, uidInicial) = ObtenerInstantaneaSesion();
            var perfil = await ObtenerPerfilAsync();
            if (perfil is null || string.IsNullOrWhiteSpace(uidInicial)) return (false, "Inicia sesión nuevamente.");

            // Si la sesión estaba en modo offline local, intentar revalidación remota bajo demanda antes de operar en Firebase.
            if (!TieneAutorizacionRemotaValida())
            {
                var (reval, genReval) = await RevalidarSesionRemotaInternoAsync(genInicial, uidInicial);
                if (genReval > 0) generacionANotificar = genReval;

                if (reval.Estado == EstadoRevalidacionRemota.RevocadaPorServidor)
                    return (false, reval.Mensaje ?? "La sesión fue revocada. Inicia sesión nuevamente.");

                if (reval.Estado is not (EstadoRevalidacionRemota.YaOnlineValida or EstadoRevalidacionRemota.RevalidadaOnline))
                    return (false, "No se pudo validar la sesión. Revisa tu conexión o inicia sesión nuevamente.");
            }

            var renovacion = await _firebase.RenovarTokenDetalladoAsync();
            if (renovacion.tokenRechazadoPorServidor)
            {
                var (_, genInv) = await CerrarSesionInternoAsync(MotivoCierreSesion.InvalidacionSeguridad);
                generacionANotificar = genInv;
                return (false, "Tu sesión ya no es válida. Inicia sesión nuevamente.");
            }

            if (!renovacion.exito || string.IsNullOrEmpty(renovacion.nuevoIdToken))
                return (false, "No se pudo validar la sesión. Revisa tu conexión o inicia sesión nuevamente.");
            var resultado = await _firebase.ActualizarCuentaAsync(renovacion.nuevoIdToken, nombre: nombre);
            if (!resultado.exito)
            {
                try
                {
                    await GuardarTokensCuentaAsync(actualizarVigenciaInteractiva: false);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] No se pudo persistir token renovado durante intento fallido de edicion de perfil ({ex.GetType().Name}).");
                }
                return resultado;
            }

            Preferences.Set($"nombre_usuario_{perfil.Correo.ToLowerInvariant()}", nombre);
            perfil.NombreCompleto = nombre;
            perfil.FechaExpiracionToken = DateTime.UtcNow.AddHours(1);
            await GuardarUsuarioLocalEnSqliteAsync(perfil);

            try
            {
                // DT-02: Actualizar perfil vía refresh_token no amplía la vigencia interactiva offline.
                await GuardarTokensCuentaAsync(actualizarVigenciaInteractiva: false);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Nombre actualizado remotamente, pero fallo la persistencia local de tokens ({ex.GetType().Name}).");
                var (limpiezaOk, genInvalidada) = await CerrarSesionInternoAsync(MotivoCierreSesion.InvalidacionSeguridad);
                generacionANotificar = genInvalidada;
                return (true, limpiezaOk
                    ? "Nombre actualizado, pero no se pudo conservar la sesión local. Inicia sesión nuevamente."
                    : "Nombre actualizado, pero no se pudo conservar ni confirmar la limpieza completa de la sesión local. Reinicia la aplicación e inicia sesión nuevamente.");
            }

            return (true, "Nombre actualizado.");
        }
        finally
        {
            _edicionCuenta.Release();
            if (generacionANotificar > 0)
            {
                NotificarCambioSesion(generacionANotificar);
            }
        }
    }

    public async Task<(bool exito, string mensaje)> CambiarContrasenaAsync(string actual, string nueva)
    {
        if (string.IsNullOrWhiteSpace(actual)) return (false, "Ingresa tu contraseña actual.");
        if (string.IsNullOrWhiteSpace(nueva) || nueva.Length < 6) return (false, "La nueva contraseña debe tener al menos 6 caracteres.");
        if (actual == nueva) return (false, "La nueva contraseña debe ser diferente de la actual.");
        long generacionANotificar = 0;
        await _edicionCuenta.WaitAsync();
        try
        {
            var (genInicial, uidInicial) = ObtenerInstantaneaSesion();
            var perfil = await ObtenerPerfilAsync();
            if (perfil is null || string.IsNullOrWhiteSpace(uidInicial))
                return (false, "La sesión ha expirado. Inicia sesión nuevamente.");

            // Reautenticar en instancia aislada sin reemplazar la sesión actual si la contraseña es incorrecta.
            using var verificacion = new FirebaseConexion();
            var login = await verificacion.SignInDetalladoAsync(perfil.Correo, actual);
            if (!login.Exito)
            {
                if (login.TipoError is TipoErrorFirebase.CuentaDeshabilitada or TipoErrorFirebase.UsuarioNoEncontrado)
                {
                    var (_, genInv) = await CerrarSesionInternoAsync(MotivoCierreSesion.InvalidacionSeguridad);
                    generacionANotificar = genInv;
                }
                return (false, TraducirErrorReautenticacion(login.Mensaje));
            }
            if (!string.Equals(login.LocalId, perfil.Uid, StringComparison.Ordinal) || string.IsNullOrEmpty(login.IdToken))
                return (false, "La sesión actual no es válida. Inicia sesión nuevamente.");

            var resultado = await verificacion.ActualizarCuentaAsync(login.IdToken, contrasena: nueva);
            if (!resultado.exito)
            {
                if (verificacion.UltimaActualizacionResultadoIncierto)
                {
                    var (limpiezaOk, genInvalidada) = await CerrarSesionInternoAsync(MotivoCierreSesion.InvalidacionSeguridad);
                    generacionANotificar = genInvalidada;
                    return (false, limpiezaOk
                        ? "No se pudo confirmar si la contraseña se actualizó por un problema de conexión. Por seguridad se cerró la sesión local; inicia sesión nuevamente para verificar."
                        : "No se pudo confirmar si la contraseña se actualizó y no se pudo confirmar la limpieza completa de la sesión local. Reinicia la aplicación e inicia sesión nuevamente.");
                }
                return resultado;
            }

            if (string.IsNullOrEmpty(verificacion.IdToken) || string.IsNullOrEmpty(verificacion.RefreshToken))
            {
                var (limpiezaOk, genInvalidada) = await CerrarSesionInternoAsync(MotivoCierreSesion.InvalidacionSeguridad);
                generacionANotificar = genInvalidada;
                return (true, limpiezaOk
                    ? "Contraseña actualizada. No se pudo obtener una nueva sesión; inicia sesión nuevamente."
                    : "Contraseña actualizada, pero no se pudo obtener una nueva sesión ni confirmar la limpieza completa de la sesión local. Reinicia la aplicación e inicia sesión nuevamente.");
            }

            // Confirmar que la generación y el UID siguen vigentes antes de actualizar tokens y verificador offline (H-008).
            if (!EsSesionVigente(genInicial, uidInicial))
            {
                var (_, genInv) = await CerrarSesionInternoAsync(MotivoCierreSesion.InvalidacionSeguridad);
                generacionANotificar = genInv;
                return (true, "Contraseña actualizada. La sesión cambió durante la operación; inicia sesión nuevamente.");
            }

            _firebase.EstablecerTokens(verificacion.IdToken, verificacion.RefreshToken);
            _firebase.EstablecerLocalId(perfil.Uid);
            try
            {
                // DT-02: Contraseña nueva confirmada remotamente junto con nuevos tokens válidos -> renovar vigencia interactiva.
                await GuardarTokensCuentaAsync(actualizarVigenciaInteractiva: true);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Contrasena actualizada remotamente, pero fallo la persistencia local de tokens ({ex.GetType().Name}).");
                var (limpiezaOk, genInvalidada) = await CerrarSesionInternoAsync(MotivoCierreSesion.InvalidacionSeguridad);
                generacionANotificar = genInvalidada;
                return (true, limpiezaOk
                    ? "Contraseña actualizada. No se pudo guardar la sesión local; inicia sesión nuevamente."
                    : "Contraseña actualizada, pero no se pudo guardar ni confirmar la limpieza completa de la sesión local. Reinicia la aplicación e inicia sesión nuevamente.");
            }

            // Actualizar verificador offline con la nueva contraseña (revocando el anterior primero por diseño).
            var resOffline = await _autenticacionOffline.CrearOActualizarAutorizacionAsync(
                perfil.Uid,
                perfil.Correo,
                nueva,
                login.FechaServidorUtc);

            if (!resOffline.Habilitado)
            {
                if (!resOffline.RevocacionAnteriorConfirmada)
                {
                    // Jamás dejar activo el verificador de la contraseña antigua: fail-closed (DT-03 / Sección 18).
                    var (limpiezaOk, genInvalidada) = await CerrarSesionInternoAsync(MotivoCierreSesion.InvalidacionSeguridad);
                    generacionANotificar = genInvalidada;
                    return (true, limpiezaOk
                        ? "Contraseña actualizada, pero no se pudo proteger el acceso sin conexión. Inicia sesión nuevamente con internet."
                        : "Contraseña actualizada, pero no se pudo proteger el acceso sin conexión ni confirmar la limpieza completa. Reinicia la aplicación e inicia sesión nuevamente.");
                }

                // Promover a sesión online sin acceso offline habilitado (verificador antiguo confirmado revocado).
                DateTime ultimaVal;
                lock (_estadoSesionSync) { ultimaVal = _ultimaValidacionOnlineUtc; }
                PublicarSesionActivaYLimpiarTemporal(perfil.Uid, ultimaVal, EstadoSesionLocal.SesionOnlineValida, forzarNuevaGeneracion: false);
                return (true, "Contraseña actualizada. No se pudo actualizar el acceso sin conexión; conéctate a internet para volver a habilitarlo.");
            }

            DateTime ultimaValidacionConfirmada;
            lock (_estadoSesionSync) { ultimaValidacionConfirmada = _ultimaValidacionOnlineUtc; }
            PublicarSesionActivaYLimpiarTemporal(perfil.Uid, ultimaValidacionConfirmada, EstadoSesionLocal.SesionOnlineValida, forzarNuevaGeneracion: false);
            return (true, "Contraseña actualizada.");
        }
        finally
        {
            _edicionCuenta.Release();
            if (generacionANotificar > 0)
            {
                NotificarCambioSesion(generacionANotificar);
            }
        }
    }

    private static string TraducirErrorReautenticacion(string? mensaje)
    {
        if (string.Equals(mensaje, "Error de conexion", StringComparison.OrdinalIgnoreCase))
            return "No se pudo conectar. Revisa tu conexión e intenta nuevamente.";

        if (string.Equals(mensaje, "Correo o contrasena incorrectos.", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mensaje, "Contrasena incorrecta.", StringComparison.OrdinalIgnoreCase))
            return "La contraseña actual es incorrecta.";

        if (string.Equals(mensaje, "Demasiados intentos. Intenta mas tarde.", StringComparison.OrdinalIgnoreCase))
            return "Demasiados intentos. Intenta más tarde.";

        if (string.Equals(mensaje, "La cuenta esta deshabilitada.", StringComparison.OrdinalIgnoreCase))
            return "La cuenta está deshabilitada. Contacta al administrador.";

        if (string.Equals(mensaje, "No existe una cuenta con ese correo.", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mensaje, "La sesion ha vencido. Inicia sesion nuevamente.", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(mensaje, "La sesion no es valida. Inicia sesion nuevamente.", StringComparison.OrdinalIgnoreCase))
            return "La sesión ha expirado o ya no es válida. Inicia sesión nuevamente.";

        return "No se pudo validar la contraseña actual. Intenta nuevamente.";
    }

    private async Task GuardarTokensCuentaAsync(bool actualizarVigenciaInteractiva = false)
    {
        if (string.IsNullOrEmpty(_firebase.IdToken) || string.IsNullOrEmpty(_firebase.RefreshToken))
            throw new InvalidOperationException("Tokens de sesión incompletos.");

        var pares = new List<KeyValuePair<string, string>>(4)
        {
            new(KeyIdToken, _firebase.IdToken),
            new(KeyRefreshToken, _firebase.RefreshToken),
            new(KeyExpiration, DateTime.UtcNow.AddHours(1).ToString("O"))
        };

        if (actualizarVigenciaInteractiva)
        {
            var ahoraUtc = DateTime.UtcNow;
            lock (_estadoSesionSync)
            {
                _ultimaValidacionOnlineUtc = ahoraUtc;
                _ultimaObservacionUtcEnMemoria = ahoraUtc;
                _ultimaObservacionElapsedMsEnMemoria = Environment.TickCount64;
            }
            pares.Add(new(KeyUltimaValidacionOnline, ahoraUtc.ToString("O")));
        }

        await AlmacenSeguroSincronizacion.SetManyAsync(pares);
    }

    public async Task<bool> CerrarSesionAsync()
    {
        long opId = Interlocked.Increment(ref _secuenciaTrazaAcceso);
        var swLogout = Stopwatch.StartNew();
        long generacionANotificar = 0;
        Debug.WriteLine($"[ACC-TRACE] op={opId} LOGOUT_START state={EstadoSesion} gen={GeneracionSesion}");

        await _edicionCuenta.WaitAsync();
        try
        {
            var (exito, genInvalidada) = await CerrarSesionInternoAsync(MotivoCierreSesion.CierreExplicitoUsuario, opId);
            generacionANotificar = genInvalidada;
            Debug.WriteLine($"[ACC-TRACE] op={opId} LOGOUT_DONE ok={exito} gen={genInvalidada} state={EstadoSesion} ms={swLogout.ElapsedMilliseconds}");
            return exito;
        }
        finally
        {
            _edicionCuenta.Release();
            if (generacionANotificar > 0)
            {
                NotificarCambioSesion(generacionANotificar);
            }
        }
    }

    /// <summary>
    /// Revoca fail-closed la sesión activa en memoria y el estado runtime sin eliminar una autorización
    /// offline legítima. Uso exclusivo para recreación excepcional de Activity Android (DA-04) o fallo
    /// de navegación en Login; jamás sustituye a CerrarSesionAsync() ni elude auth_sesion_invalidada.
    /// </summary>
    public async Task<bool> InvalidarSesionActivaSinRevocarOfflineAsync()
    {
        long opId = Interlocked.Increment(ref _secuenciaTrazaAcceso);
        long generacionANotificar = 0;
        await _edicionCuenta.WaitAsync();
        try
        {
            var (exito, genInvalidada) = await CerrarSesionInternoAsync(MotivoCierreSesion.RecreacionActividadOFalloNavegacion, opId);
            generacionANotificar = genInvalidada;
            return exito;
        }
        finally
        {
            _edicionCuenta.Release();
            if (generacionANotificar > 0)
            {
                NotificarCambioSesion(generacionANotificar);
            }
        }
    }

    private async Task<(bool exito, long generacionInvalidada)> CerrarSesionInternoAsync(
        MotivoCierreSesion motivo = MotivoCierreSesion.CierreExplicitoUsuario,
        long opId = 0)
    {
        // Política autorizada (Opción A):
        // - CierreExplicitoUsuario invalida la sesión activa (memoria, tokens, SecureStorage de sesión,
        //   SQLite SesionIniciada=0, generación H-008 y pilas privadas), pero CONSERVA la autorización
        //   offline válida (clave, registro, vencimiento original de 30d y contadores de bloqueo).
        // - InvalidacionSeguridad además marca auth_sesion_invalidada=true y revoca las claves offline.
        // - RecreacionActividadOFalloNavegacion invalida únicamente el estado activo en memoria/runtime.
        bool revocarAutorizacionOffline = motivo == MotivoCierreSesion.InvalidacionSeguridad;
        bool limpiarSesionActivaPersistida = motivo != MotivoCierreSesion.RecreacionActividadOFalloNavegacion;

        var estadoObjetivo = revocarAutorizacionOffline
            ? EstadoSesionLocal.SesionInvalidada
            : EstadoSesionLocal.SinSesion;

        var generacionInvalidada = InvalidarEstadoEnMemoriaYLimpiarTemporal(estadoObjetivo);
        Debug.WriteLine($"[ACC-TRACE] op={opId} LOGOUT_MEMORY_INVALIDATED motivo={motivo} gen={generacionInvalidada}");

        bool marcaOk = true;
        bool revocacionOfflineOk = true;
        bool limpiezaSeguraOk = true;

        if (revocarAutorizacionOffline)
        {
            marcaOk = MarcarSesionInvalidada(true);

            try
            {
                var resRev = await _autenticacionOffline.RevocarAutorizacionAsync();
                revocacionOfflineOk = resRev.Exito;
            }
            catch (Exception ex)
            {
                revocacionOfflineOk = false;
                Debug.WriteLine($"[AUTENTICACION] op={opId} Error revocando autorizacion offline ({ex.GetType().Name}).");
            }
        }

        bool resultadoFirebase;
        try
        {
            resultadoFirebase = await _firebase.SignOutAsync();
        }
        catch (Exception ex)
        {
            resultadoFirebase = false;
            Debug.WriteLine($"[AUTENTICACION] op={opId} Error cerrando sesion en FirebaseConexion ({ex.GetType().Name}).");
        }

        if (limpiarSesionActivaPersistida)
        {
            try
            {
                limpiezaSeguraOk = await LimpiarSesionAsync();
            }
            catch (Exception ex)
            {
                limpiezaSeguraOk = false;
                Debug.WriteLine($"[AUTENTICACION] op={opId} Error inesperado limpiando SecureStorage ({ex.GetType().Name}).");
            }
        }

        bool cierreSqliteOk;
        try
        {
            cierreSqliteOk = await CerrarSesionEnSqliteAsync();
        }
        catch (Exception ex)
        {
            cierreSqliteOk = false;
            Debug.WriteLine($"[AUTENTICACION] op={opId} Error inesperado cerrando sesion en SQLite ({ex.GetType().Name}).");
        }

        bool exitoCompleto = marcaOk && revocacionOfflineOk && resultadoFirebase && limpiezaSeguraOk && cierreSqliteOk;
        if (!exitoCompleto && limpiarSesionActivaPersistida)
        {
            lock (_estadoSesionSync)
            {
                _estadoSesion = EstadoSesionLocal.RevocacionPendienteLimpieza;
            }
        }

        AlmacenSeguroSincronizacion.TrazarAuthSegura($"[ACC-TRACE] op={opId} LOGOUT_STEPS motivo={motivo} revOffline={revocarAutorizacionOffline} marker={marcaOk} offlineRev={revocacionOfflineOk} fb={resultadoFirebase} storage={limpiezaSeguraOk} sqlite={cierreSqliteOk} ok={exitoCompleto}");
        return (exitoCompleto, generacionInvalidada);
    }

    private long InvalidarEstadoEnMemoriaYLimpiarTemporal(
        EstadoSesionLocal estadoDestino = EstadoSesionLocal.SinSesion,
        DateTime? ultimaValidacionPreservada = null)
    {
        long nuevaGeneracion;
        lock (_estadoSesionSync)
        {
            _uidActual = null;
            _estadoSesion = estadoDestino;
            _autenticadoEnEjecucionActual = false;
            _uidAutorizadoEjecucionActual = null;
            _generacionAutorizadaEjecucionActual = 0;
            _ultimaValidacionOnlineUtc = ultimaValidacionPreservada ?? default;
            _ultimaObservacionUtcEnMemoria = default;
            _ultimaObservacionElapsedMsEnMemoria = 0;
            _generacionSesion++;
            nuevaGeneracion = _generacionSesion;
        }

        LimpiarEstadosTemporalesEnMemoria();
        return nuevaGeneracion;
    }

    private long PublicarSesionActivaYLimpiarTemporal(
        string uid,
        DateTime ultimaValidacionUtc,
        EstadoSesionLocal estadoSesionObjetivo,
        bool forzarNuevaGeneracion,
        bool autorizarEjecucionActual = false)
    {
        if (estadoSesionObjetivo is not (EstadoSesionLocal.SesionOnlineValida or EstadoSesionLocal.SesionOfflineLocalValida))
        {
            return 0;
        }

        long generacionPublicada = 0;
        bool cambio;
        lock (_estadoSesionSync)
        {
            if (!autorizarEjecucionActual &&
                (!_autenticadoEnEjecucionActual ||
                 !string.Equals(_uidAutorizadoEjecucionActual, uid, StringComparison.Ordinal) ||
                 _generacionAutorizadaEjecucionActual <= 0 ||
                 _generacionAutorizadaEjecucionActual != _generacionSesion))
            {
                return 0;
            }

            cambio = forzarNuevaGeneracion ||
                     !EsEstadoSesionActivoBloqueado() ||
                     _estadoSesion != estadoSesionObjetivo ||
                     !string.Equals(_uidActual, uid, StringComparison.Ordinal);

            _uidActual = uid;
            _ultimaValidacionOnlineUtc = ultimaValidacionUtc;
            _ultimaObservacionUtcEnMemoria = DateTime.UtcNow;
            _ultimaObservacionElapsedMsEnMemoria = Environment.TickCount64;
            _estadoSesion = estadoSesionObjetivo;

            if (cambio)
            {
                _generacionSesion++;
                generacionPublicada = _generacionSesion;
            }

            if (autorizarEjecucionActual)
            {
                _autenticadoEnEjecucionActual = true;
                _uidAutorizadoEjecucionActual = uid;
                _generacionAutorizadaEjecucionActual = _generacionSesion;
            }
            else if (cambio)
            {
                _generacionAutorizadaEjecucionActual = _generacionSesion;
            }
        }

        if (cambio)
        {
            LimpiarEstadosTemporalesEnMemoria();
        }

        return generacionPublicada;
    }

    private static void LimpiarEstadosTemporalesEnMemoria()
    {
        var services = IPlatformApplication.Current?.Services;
        if (services is null)
            return;

        try
        {
            var gastoServicio = services.GetService<IGastoServicio>();
            if (gastoServicio is not null)
            {
                gastoServicio.BorradorScanit = null;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error limpiando BorradorScanit ({ex.GetType().Name}).");
        }

        try
        {
            services.GetService<IOcrLayoutCache>()?.Clear();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error limpiando OcrLayoutCache ({ex.GetType().Name}).");
        }
    }

    private void NotificarCambioSesion(long generacionEvento)
    {
        if (generacionEvento <= 0)
            return;

        // Garantizar que si ocurren transiciones concurrentes, los suscriptores siempre reciban
        // al menos una notificación con la generación más reciente visible en _estadoSesionSync,
        // sin invocar callbacks jamás bajo bloqueos internos.
        while (true)
        {
            long objetivo = Math.Max(generacionEvento, GeneracionSesion);
            long previa = Volatile.Read(ref _ultimaGeneracionNotificada);
            if (objetivo <= previa)
                return;

            if (Interlocked.CompareExchange(ref _ultimaGeneracionNotificada, objetivo, previa) != previa)
                continue;

            var handlers = SesionCambiada;
            if (handlers is not null)
            {
                foreach (var d in handlers.GetInvocationList())
                {
                    try
                    {
                        ((Action)d)();
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error en suscriptor de SesionCambiada ({ex.GetType().Name}).");
                    }
                }
            }

            // Re-verificar si otra transición avanzó _generacionSesion durante la invocación de suscriptores.
            if (GeneracionSesion <= Volatile.Read(ref _ultimaGeneracionNotificada))
                return;
        }
    }

    private static bool MarcarSesionInvalidada(bool invalidada)
    {
        try
        {
            if (invalidada)
            {
                Preferences.Set(KeySesionInvalidada, true);
                return Preferences.Get(KeySesionInvalidada, false);
            }

            Preferences.Remove(KeySesionInvalidada);
            return !Preferences.Get(KeySesionInvalidada, false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error persistiendo marca de invalidacion ({ex.GetType().Name}).");
            return false;
        }
    }

    private static EstadoMarcaInvalidacion EvaluarMarcaInvalidacion()
    {
        try
        {
            return Preferences.Get(KeySesionInvalidada, false)
                ? EstadoMarcaInvalidacion.Invalidada
                : EstadoMarcaInvalidacion.NoInvalidada;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] No se pudo verificar la marca de invalidacion ({ex.GetType().Name}).");
            return EstadoMarcaInvalidacion.NoVerificable;
        }
    }

    public async Task<UsuarioLocal?> RestaurarSesionAsync()
    {
        long generacionANotificar = 0;
        await _edicionCuenta.WaitAsync();
        try
        {
            // DA-01: Bloquear toda restauración directa o indirecta (p. ej. GastoServicio / RendicionServicio)
            // antes de un inicio de sesión explícito y válido en la ejecución actual del proceso.
            string? uidAutorizadoEjecucion;
            EstadoSesionLocal estadoActualEjecucion;
            DateTime ultimaValidacionEnMemoria;
            lock (_estadoSesionSync)
            {
                bool autorizadoEnEjecucion = _autenticadoEnEjecucionActual &&
                                             EsEstadoSesionActivoBloqueado() &&
                                             !string.IsNullOrWhiteSpace(_uidAutorizadoEjecucionActual) &&
                                             !string.Equals(_uidAutorizadoEjecucionActual, "usuario_local", StringComparison.OrdinalIgnoreCase) &&
                                             _generacionAutorizadaEjecucionActual > 0 &&
                                             _generacionAutorizadaEjecucionActual == _generacionSesion;

                if (!autorizadoEnEjecucion)
                {
                    _uidActual = null;
                    if (_estadoSesion is EstadoSesionLocal.SesionOnlineValida or EstadoSesionLocal.SesionOfflineLocalValida)
                    {
                        _estadoSesion = EstadoSesionLocal.SinSesion;
                    }
                    _autenticadoEnEjecucionActual = false;
                    _uidAutorizadoEjecucionActual = null;
                    _generacionAutorizadaEjecucionActual = 0;
                    uidAutorizadoEjecucion = null;
                    estadoActualEjecucion = _estadoSesion;
                    ultimaValidacionEnMemoria = default;
                }
                else
                {
                    uidAutorizadoEjecucion = _uidAutorizadoEjecucionActual;
                    estadoActualEjecucion = _estadoSesion;
                    ultimaValidacionEnMemoria = _ultimaValidacionOnlineUtc;
                }
            }

            if (string.IsNullOrWhiteSpace(uidAutorizadoEjecucion))
            {
                LimpiarEstadosTemporalesEnMemoria();
                return null;
            }

            var estadoMarca = EvaluarMarcaInvalidacion();
            if (estadoMarca != EstadoMarcaInvalidacion.NoInvalidada)
            {
                generacionANotificar = InvalidarEstadoEnMemoriaYLimpiarTemporal(EstadoSesionLocal.SesionInvalidada);
                if (estadoMarca == EstadoMarcaInvalidacion.Invalidada)
                {
                    await _autenticacionOffline.RevocarAutorizacionAsync();
                    await LimpiarSesionAsync();
                    await CerrarSesionEnSqliteAsync();
                }
                return null;
            }

            await AsegurarLimpiezaTokensYDiagnosticoAsync();

            var email = await AlmacenSeguroSincronizacion.GetAsync(KeyEmail);
            var localId = await AlmacenSeguroSincronizacion.GetAsync(KeyLocalId);

            if (string.IsNullOrEmpty(email) ||
                string.IsNullOrEmpty(localId) ||
                string.Equals(localId, "usuario_local", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(localId, uidAutorizadoEjecucion, StringComparison.Ordinal))
            {
                generacionANotificar = InvalidarEstadoEnMemoriaYLimpiarTemporal(EstadoSesionLocal.SesionInvalidada);
                return null;
            }

            var estadoSqlite = await EvaluarEstadoSesionEnSqliteAsync(localId);
            if (estadoSqlite != EstadoSesionSqlite.ActivaONoRegistrada)
            {
                generacionANotificar = InvalidarEstadoEnMemoriaYLimpiarTemporal(EstadoSesionLocal.SesionInvalidada);
                if (estadoSqlite == EstadoSesionSqlite.Cerrada)
                {
                    MarcarSesionInvalidada(true);
                    await _autenticacionOffline.RevocarAutorizacionAsync();
                    await LimpiarSesionAsync();
                }
                return null;
            }

            var ultimaValidacionStr = await AlmacenSeguroSincronizacion.GetAsync(KeyUltimaValidacionOnline);
            DateTime ultimaValidacionUtc;
            if (DateTime.TryParse(
                ultimaValidacionStr,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsedUltimaValidacion))
            {
                ultimaValidacionUtc = parsedUltimaValidacion.ToUniversalTime();
            }
            else if (ultimaValidacionEnMemoria != default)
            {
                ultimaValidacionUtc = ultimaValidacionEnMemoria;
            }
            else
            {
                generacionANotificar = InvalidarEstadoEnMemoriaYLimpiarTemporal(EstadoSesionLocal.SesionExpirada);
                return null;
            }

            bool excedioVentanaOffline = (DateTime.UtcNow - ultimaValidacionUtc) > TimeSpan.FromDays(MaxDiasOffline);
            if (excedioVentanaOffline)
            {
                // DT-02: Superados los 30 días desde la última validación interactiva en línea,
                // exigir nueva autenticación online (un refresh_token no amplía la vigencia offline).
                generacionANotificar = InvalidarEstadoEnMemoriaYLimpiarTemporal(
                    EstadoSesionLocal.SesionExpirada,
                    ultimaValidacionUtc);
                return null;
            }

            // En sesión offline local válida no exigimos ni fabricamos tokens Firebase.
            if (estadoActualEjecucion == EstadoSesionLocal.SesionOfflineLocalValida)
            {
                var offlineActiva = new UsuarioLocal
                {
                    Uid = localId,
                    Correo = email,
                    NombreCompleto = Preferences.Get($"nombre_usuario_{email.ToLowerInvariant()}", email),
                    Token = string.Empty,
                    FechaExpiracionToken = DateTime.MinValue,
                    SesionIniciada = true
                };
                return offlineActiva;
            }

            var idToken = await AlmacenSeguroSincronizacion.GetAsync(KeyIdToken);
            var refreshToken = await AlmacenSeguroSincronizacion.GetAsync(KeyRefreshToken);
            var expirationStr = await AlmacenSeguroSincronizacion.GetAsync(KeyExpiration);

            if (string.IsNullOrEmpty(idToken) || string.IsNullOrEmpty(refreshToken))
            {
                generacionANotificar = InvalidarEstadoEnMemoriaYLimpiarTemporal(EstadoSesionLocal.SesionInvalidada);
                return null;
            }

            _firebase.EstablecerTokens(idToken, refreshToken);
            _firebase.EstablecerLocalId(localId);

            DateTime fechaExpiracion = DateTime.UtcNow.AddHours(1);
            bool tieneExpiracion = DateTime.TryParse(
                expirationStr,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsedExpiration);
            if (tieneExpiracion)
            {
                fechaExpiracion = parsedExpiration.ToUniversalTime();
            }

            bool tokenExpiradoOProximo = !tieneExpiracion || fechaExpiracion <= DateTime.UtcNow.AddMinutes(5);

            if (tokenExpiradoOProximo)
            {
                var (renovado, nuevoToken, nuevoRefresh, expiresIn, _, rechazadoPorServidor, _) =
                    await _firebase.RenovarTokenDetalladoAsync();

                if (renovado && !string.IsNullOrEmpty(nuevoToken))
                {
                    idToken = nuevoToken;
                    if (!string.IsNullOrEmpty(nuevoRefresh))
                        refreshToken = nuevoRefresh;

                    int segundosValidez = expiresIn <= 0 ? 3600 : expiresIn;
                    // DT-02: Preservar ultimaValidacionUtc (refresh_token no amplía la vigencia offline).
                    await GuardarSesionAsync(email, localId, idToken, refreshToken, segundosValidez, ultimaValidacionUtc);
                    _firebase.EstablecerTokens(idToken, refreshToken);

                    var renovadoLocal = new UsuarioLocal
                    {
                        Uid = localId,
                        Correo = email,
                        NombreCompleto = email,
                        Token = string.Empty,
                        FechaExpiracionToken = CalcularExpiracion(segundosValidez),
                        SesionIniciada = true
                    };

                    await GuardarUsuarioLocalEnSqliteAsync(renovadoLocal);
                    generacionANotificar = PublicarSesionActivaYLimpiarTemporal(
                        localId,
                        ultimaValidacionUtc,
                        EstadoSesionLocal.SesionOnlineValida,
                        forzarNuevaGeneracion: false);
                    return renovadoLocal;
                }

                if (rechazadoPorServidor)
                {
                    var (_, genInvalidada) = await CerrarSesionInternoAsync(MotivoCierreSesion.InvalidacionSeguridad);
                    generacionANotificar = genInvalidada;
                    return null;
                }

                // Error de red/timeout dentro de la ventana permitida de 30 días: degradar a sesión local offline
                var offlineLocal = new UsuarioLocal
                {
                    Uid = localId,
                    Correo = email,
                    NombreCompleto = email,
                    Token = string.Empty,
                    FechaExpiracionToken = fechaExpiracion,
                    SesionIniciada = true
                };

                await GuardarUsuarioLocalEnSqliteAsync(offlineLocal);
                generacionANotificar = PublicarSesionActivaYLimpiarTemporal(
                    localId,
                    ultimaValidacionUtc,
                    EstadoSesionLocal.SesionOfflineLocalValida,
                    forzarNuevaGeneracion: false);
                return offlineLocal;
            }

            var restaurado = new UsuarioLocal
            {
                Uid = localId,
                Correo = email,
                NombreCompleto = email,
                Token = string.Empty,
                FechaExpiracionToken = fechaExpiracion,
                SesionIniciada = true
            };

            await GuardarUsuarioLocalEnSqliteAsync(restaurado);
            generacionANotificar = PublicarSesionActivaYLimpiarTemporal(
                localId,
                ultimaValidacionUtc,
                EstadoSesionLocal.SesionOnlineValida,
                forzarNuevaGeneracion: false);
            return restaurado;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error restaurando sesion: {ex.Message}");
            if (!TieneSesionValida())
            {
                LimpiarEstadosTemporalesEnMemoria();
            }
            return null;
        }
        finally
        {
            _edicionCuenta.Release();
            if (generacionANotificar > 0)
            {
                NotificarCambioSesion(generacionANotificar);
            }
        }
    }

    public async Task AsegurarLimpiezaTokensYDiagnosticoAsync()
    {
        if (_limpiezaTokensRealizada || _sqlite is null)
            return;

        try
        {
            var db = await _sqlite.ObtenerConexionAsync();
            var usuariosConToken = await db.Table<UsuarioLocal>()
                .Where(u => u.Token != null && u.Token != "")
                .ToListAsync();

            if (usuariosConToken.Count > 0)
            {
                RespaldarArchivoSqliteAntesDeLimpiarTokens();
                await db.ExecuteAsync("UPDATE usuarios_locales SET Token = '' WHERE Token IS NOT NULL AND Token != ''");
                System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Se limpiaron {usuariosConToken.Count} tokens antiguos en usuarios_locales conservando usuarios y sesiones.");
            }

            await DiagnosticarRegistrosUsuarioLocalAsync();
            _limpiezaTokensRealizada = true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error en limpieza de tokens / diagnostico: {ex.Message}");
        }
    }

    public async Task<(int gastosCount, int rendicionesCount, int comprobantesCount)> DiagnosticarRegistrosUsuarioLocalAsync()
    {
        if (_sqlite is null)
            return (0, 0, 0);

        try
        {
            var db = await _sqlite.ObtenerConexionAsync();
            var gastosAntiguos = await db.Table<Gasto>()
                .Where(g => g.UsuarioId == "usuario_local")
                .ToListAsync();

            var rendicionesAntiguas = await db.Table<Rendicion>()
                .Where(r => r.UsuarioId == "usuario_local")
                .ToListAsync();

            var comprobantesIds = gastosAntiguos
                .Where(g => !string.IsNullOrWhiteSpace(g.ComprobanteId))
                .Select(g => g.ComprobanteId!)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            int comprobantesAfectados = 0;
            if (comprobantesIds.Count > 0)
            {
                var todosComprobantes = await db.Table<Comprobante>().ToListAsync();
                comprobantesAfectados = todosComprobantes.Count(c => comprobantesIds.Contains(c.Id));
            }

            if (gastosAntiguos.Count > 0 || rendicionesAntiguas.Count > 0)
            {
                System.Diagnostics.Debug.WriteLine(
                    $"[DIAGNOSTICO-UID] Registros conservados con UsuarioId='usuario_local': " +
                    $"Gastos={gastosAntiguos.Count}, Rendiciones={rendicionesAntiguas.Count}, Comprobantes={comprobantesAfectados}");
            }

            return (gastosAntiguos.Count, rendicionesAntiguas.Count, comprobantesAfectados);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DIAGNOSTICO-UID] Error consultando registros usuario_local: {ex.Message}");
            return (0, 0, 0);
        }
    }

    private void RespaldarArchivoSqliteAntesDeLimpiarTokens()
    {
        try
        {
            var rutaDb = _sqlite?.RutaBaseDatos;
            if (string.IsNullOrWhiteSpace(rutaDb) || !File.Exists(rutaDb))
                return;

            var dirDb = Path.GetDirectoryName(rutaDb);
            if (string.IsNullOrWhiteSpace(dirDb))
                return;

            var backupDir = Path.Combine(dirDb, "backups_fase1");
            Directory.CreateDirectory(backupDir);

            var destino = Path.Combine(backupDir, $"rendigastos_pre_token_cleanup_{DateTime.UtcNow:yyyyMMdd_HHmmss}.db3");
            if (!File.Exists(destino))
            {
                File.Copy(rutaDb, destino, overwrite: false);
                System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Copia de seguridad SQLite creada antes de limpiar tokens: {destino}");
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] No se pudo crear copia previa de SQLite: {ex.Message}");
        }
    }

    private async Task<bool> GuardarUsuarioLocalEnSqliteAsync(UsuarioLocal usuarioLocal)
    {
        if (_sqlite is null || string.IsNullOrWhiteSpace(usuarioLocal.Uid))
            return true;

        try
        {
            usuarioLocal.Token = string.Empty;
            var db = await _sqlite.ObtenerConexionAsync();
            if (usuarioLocal.SesionIniciada)
            {
                var activos = await db.Table<UsuarioLocal>().Where(u => u.SesionIniciada).ToListAsync();
                foreach (var u in activos.Where(a => !string.Equals(a.Uid, usuarioLocal.Uid, StringComparison.OrdinalIgnoreCase)))
                {
                    u.SesionIniciada = false;
                    u.Token = string.Empty;
                    await db.UpdateAsync(u);
                }
            }

            var existente = await db.Table<UsuarioLocal>()
                .Where(u => u.Uid == usuarioLocal.Uid)
                .FirstOrDefaultAsync();

            if (existente is not null)
            {
                usuarioLocal.Id = existente.Id;
                if (string.IsNullOrWhiteSpace(usuarioLocal.NombreCompleto) || usuarioLocal.NombreCompleto == usuarioLocal.Correo)
                {
                    usuarioLocal.NombreCompleto = !string.IsNullOrWhiteSpace(existente.NombreCompleto)
                        ? existente.NombreCompleto
                        : usuarioLocal.Correo;
                }
                await db.UpdateAsync(usuarioLocal);
            }
            else
            {
                await db.InsertAsync(usuarioLocal);
            }
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error guardando UsuarioLocal en SQLite: {ex.Message}");
            return false;
        }
    }

    private async Task<EstadoSesionSqlite> EvaluarEstadoSesionEnSqliteAsync(string uid)
    {
        if (_sqlite is null)
            return EstadoSesionSqlite.ActivaONoRegistrada;

        if (string.IsNullOrWhiteSpace(uid))
            return EstadoSesionSqlite.NoVerificable;

        try
        {
            var db = await _sqlite.ObtenerConexionAsync();
            var existente = await db.Table<UsuarioLocal>()
                .Where(u => u.Uid == uid)
                .FirstOrDefaultAsync();

            if (existente is not null && !existente.SesionIniciada)
                return EstadoSesionSqlite.Cerrada;

            return EstadoSesionSqlite.ActivaONoRegistrada;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] No se pudo verificar estado de sesion en SQLite ({ex.GetType().Name}).");
            return EstadoSesionSqlite.NoVerificable;
        }
    }

    private async Task<bool> CerrarSesionEnSqliteAsync()
    {
        if (_sqlite is null)
            return true;

        try
        {
            var db = await _sqlite.ObtenerConexionAsync();
            await db.ExecuteAsync("UPDATE usuarios_locales SET SesionIniciada = 0, Token = '' WHERE SesionIniciada != 0 OR (Token IS NOT NULL AND Token != '')");
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error cerrando sesion en SQLite: {ex.Message}");
            return false;
        }
    }

    private async Task<bool> GuardarSesionAsync(string email, string? localId, string idToken, string? refreshToken, int expiresIn, DateTime ultimaValidacionUtc)
    {
        try
        {
            var pares = new List<KeyValuePair<string, string>>(6)
            {
                new(KeyIdToken, idToken),
                new(KeyEmail, email),
                new(KeyExpiration, CalcularExpiracion(expiresIn <= 0 ? 3600 : expiresIn).ToString("O")),
                new(KeyUltimaValidacionOnline, ultimaValidacionUtc.ToUniversalTime().ToString("O"))
            };

            if (!string.IsNullOrEmpty(refreshToken))
                pares.Add(new(KeyRefreshToken, refreshToken));

            if (!string.IsNullOrEmpty(localId))
                pares.Add(new(KeyLocalId, localId));

            await AlmacenSeguroSincronizacion.SetManyAsync(pares);
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AUTENTICACION] Error guardando sesion ({ex.GetType().Name}).");
            return false;
        }
    }

    private static async Task GuardarClaveSeguraAsync(string clave, string valor)
    {
        try
        {
            await AlmacenSeguroSincronizacion.SetAsync(clave, valor);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[AUTENTICACION] Error guardando clave en SecureStorage ({ex.GetType().Name}).");
        }
    }

    private async Task<bool> LimpiarSesionAsync()
    {
        bool todoLimpio = true;
        string[] claves =
        {
            KeyIdToken,
            KeyRefreshToken,
            KeyEmail,
            KeyLocalId,
            KeyExpiration,
            KeyUltimaValidacionOnline
        };

        // Operación idempotente en lote fuera del hilo UI: una clave previamente ausente
        // no se interpreta como fallo; solo la lectura posterior de verificación determina el estado real.
        try
        {
            await AlmacenSeguroSincronizacion.RemoveManyAsync(claves);
        }
        catch (Exception ex)
        {
            todoLimpio = false;
            Debug.WriteLine($"[AUTENTICACION] Error eliminando lote de claves de sesion ({ex.GetType().Name}).");
        }

        try
        {
            var restantes = await AlmacenSeguroSincronizacion.GetManyAsync(claves);
            foreach (var clave in claves)
            {
                if (restantes.TryGetValue(clave, out var valor) && valor is not null)
                    todoLimpio = false;
            }
        }
        catch (Exception ex)
        {
            todoLimpio = false;
            Debug.WriteLine($"[AUTENTICACION] No se pudo verificar ausencia de claves de sesion ({ex.GetType().Name}).");
        }

        return todoLimpio;
    }

    private static DateTime CalcularExpiracion(int segundos)
    {
        if (segundos <= 0)
            segundos = 3600;

        return DateTime.UtcNow.AddSeconds(segundos);
    }
}
