using System.Globalization;
using System.Threading;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Modelos.Rendiciones;
using RendiGastos.Modelos.Usuario;
using RendiGastos.Scanit.Interfaces;
using RendiGastos.Servicios.BaseDatos;
using RendiGastos.Servicios.Firebase;
using RendiGastos.Servicios.Gastos;

namespace RendiGastos.Servicios.Autenticacion;

public class AutenticacionServicio : IAutenticacionServicio
{
    public const int MaxDiasOffline = 30;

    private readonly FirebaseConexion _firebase;
    private readonly SqliteServicio? _sqlite;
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
    private string? _uidActual;
    private bool _sesionValida;
    private DateTime _ultimaValidacionOnlineUtc;
    private bool _limpiezaTokensRealizada;
    private long _generacionSesion;
    private long _ultimaGeneracionNotificada;

    public static AutenticacionServicio? InstanciaActiva { get; private set; }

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

    public AutenticacionServicio(SqliteServicio? sqlite = null, FirebaseConexion? firebase = null)
    {
        _firebase = firebase ?? new FirebaseConexion();
        _sqlite = sqlite;
        InstanciaActiva = this;
    }

    private bool TieneSesionValidaBloqueado()
    {
        if (!_sesionValida ||
            string.IsNullOrWhiteSpace(_uidActual) ||
            string.Equals(_uidActual, "usuario_local", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (_ultimaValidacionOnlineUtc == default)
        {
            return false;
        }

        return (DateTime.UtcNow - _ultimaValidacionOnlineUtc) <= TimeSpan.FromDays(MaxDiasOffline);
    }

    public bool TieneSesionValida()
    {
        lock (_estadoSesionSync)
        {
            return TieneSesionValidaBloqueado();
        }
    }

    public string? ObtenerUidActual()
    {
        lock (_estadoSesionSync)
        {
            return TieneSesionValidaBloqueado() ? _uidActual : null;
        }
    }

    public (long Generacion, string? Uid) ObtenerInstantaneaSesion()
    {
        lock (_estadoSesionSync)
        {
            return (_generacionSesion, TieneSesionValidaBloqueado() ? _uidActual : null);
        }
    }

    public bool EsSesionVigente(long generacionEsperada, string? uidEsperado)
    {
        if (generacionEsperada <= 0 || string.IsNullOrWhiteSpace(uidEsperado))
        {
            return false;
        }

        lock (_estadoSesionSync)
        {
            return _generacionSesion == generacionEsperada &&
                   TieneSesionValidaBloqueado() &&
                   string.Equals(_uidActual, uidEsperado, StringComparison.Ordinal);
        }
    }

    public async Task<UsuarioLocal?> IniciarSesionAsync(string correo, string contrasena)
    {
        long generacionANotificar = 0;
        await _edicionCuenta.WaitAsync();
        try
        {
            var (exito, localId, idToken, refreshToken, expiresIn, mensaje) =
                await _firebase.SignInAsync(correo, contrasena);

            if (!exito || string.IsNullOrEmpty(idToken) || string.IsNullOrEmpty(localId))
            {
                System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Login fallido: {mensaje}");
                return null;
            }

            // 1. Invalidar inmediatamente cualquier sesión anterior y limpiar estado temporal
            // antes de persistir la nueva sesión.
            generacionANotificar = InvalidarEstadoEnMemoriaYLimpiarTemporal();

            // 2. Persistir completamente la nueva sesión y sus datos de perfil antes de publicarla.
            var ahoraUtc = DateTime.UtcNow;
            _firebase.EstablecerTokens(idToken, refreshToken);
            _firebase.EstablecerLocalId(localId);

            var expiracion = CalcularExpiracion(expiresIn);
            var sesionGuardada = await GuardarSesionAsync(correo, localId, idToken, refreshToken, expiresIn, ahoraUtc);
            await AsegurarLimpiezaTokensYDiagnosticoAsync();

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

            var sqliteGuardado = await GuardarUsuarioLocalEnSqliteAsync(usuarioLocal);
            if (sesionGuardada && sqliteGuardado)
            {
                MarcarSesionInvalidada(false);
            }

            // 3. Publicar la nueva sesión como disponible una vez completada la persistencia.
            generacionANotificar = PublicarSesionActivaYLimpiarTemporal(localId, ahoraUtc, forzarNuevaGeneracion: true);
            return usuarioLocal;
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

    public async Task<bool> RegistrarUsuarioAsync(Usuario usuario, string contrasena)
    {
        var (exito, localId, _, _, expiresIn, mensaje) =
            await _firebase.SignUpAsync(usuario.Correo, contrasena);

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

        System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Registro correcto en Firebase Auth y SQLite - UID: {localId}");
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

        return true;
    }

    private readonly SemaphoreSlim _edicionCuenta = new(1, 1);

    public async Task<UsuarioLocal?> ObtenerPerfilAsync()
    {
        var uid = ObtenerUidActual();
        if (uid is null) return null;
        var correo = await SecureStorage.GetAsync(KeyEmail);
        if (string.IsNullOrWhiteSpace(correo)) return null;
        return new UsuarioLocal { Uid = uid, Correo = correo,
            NombreCompleto = Preferences.Get($"nombre_usuario_{correo.ToLowerInvariant()}", correo), SesionIniciada = true };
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
            var perfil = await ObtenerPerfilAsync();
            if (perfil is null) return (false, "Inicia sesión nuevamente.");
            var renovacion = await _firebase.RenovarTokenAsync();
            if (!renovacion.exito || string.IsNullOrEmpty(renovacion.nuevoIdToken))
                return (false, "No se pudo validar la sesión. Revisa tu conexión o inicia sesión nuevamente.");
            var resultado = await _firebase.ActualizarCuentaAsync(renovacion.nuevoIdToken, nombre: nombre);
            if (!resultado.exito)
            {
                try
                {
                    await GuardarTokensCuentaAsync();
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
                await GuardarTokensCuentaAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Nombre actualizado remotamente, pero fallo la persistencia local de tokens ({ex.GetType().Name}).");
                var (limpiezaOk, genInvalidada) = await CerrarSesionInternoAsync();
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
            var perfil = await ObtenerPerfilAsync();
            if (perfil is null) return (false, "La sesión ha expirado. Inicia sesión nuevamente.");
            // Reautenticar sin reemplazar la sesión actual si la contraseña es incorrecta.
            using var verificacion = new FirebaseConexion();
            var login = await verificacion.SignInAsync(perfil.Correo, actual);
            if (!login.exito)
                return (false, TraducirErrorReautenticacion(login.mensaje));
            if (!string.Equals(login.localId, perfil.Uid, StringComparison.Ordinal) || string.IsNullOrEmpty(login.idToken))
                return (false, "La sesión actual no es válida. Inicia sesión nuevamente.");

            var resultado = await verificacion.ActualizarCuentaAsync(login.idToken, contrasena: nueva);
            if (!resultado.exito)
            {
                if (verificacion.UltimaActualizacionResultadoIncierto)
                {
                    var (limpiezaOk, genInvalidada) = await CerrarSesionInternoAsync();
                    generacionANotificar = genInvalidada;
                    return (false, limpiezaOk
                        ? "No se pudo confirmar si la contraseña se actualizó por un problema de conexión. Por seguridad se cerró la sesión local; inicia sesión nuevamente para verificar."
                        : "No se pudo confirmar si la contraseña se actualizó y no se pudo confirmar la limpieza completa de la sesión local. Reinicia la aplicación e inicia sesión nuevamente.");
                }
                return resultado;
            }

            if (string.IsNullOrEmpty(verificacion.IdToken) || string.IsNullOrEmpty(verificacion.RefreshToken))
            {
                var (limpiezaOk, genInvalidada) = await CerrarSesionInternoAsync();
                generacionANotificar = genInvalidada;
                return (true, limpiezaOk
                    ? "Contraseña actualizada. No se pudo obtener una nueva sesión; inicia sesión nuevamente."
                    : "Contraseña actualizada, pero no se pudo obtener una nueva sesión ni confirmar la limpieza completa de la sesión local. Reinicia la aplicación e inicia sesión nuevamente.");
            }

            _firebase.EstablecerTokens(verificacion.IdToken, verificacion.RefreshToken);
            try
            {
                await GuardarTokensCuentaAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Contrasena actualizada remotamente, pero fallo la persistencia local de tokens ({ex.GetType().Name}).");
                var (limpiezaOk, genInvalidada) = await CerrarSesionInternoAsync();
                generacionANotificar = genInvalidada;
                return (true, limpiezaOk
                    ? "Contraseña actualizada. No se pudo guardar la sesión local; inicia sesión nuevamente."
                    : "Contraseña actualizada, pero no se pudo guardar ni confirmar la limpieza completa de la sesión local. Reinicia la aplicación e inicia sesión nuevamente.");
            }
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

    private async Task GuardarTokensCuentaAsync()
    {
        if (string.IsNullOrEmpty(_firebase.IdToken) || string.IsNullOrEmpty(_firebase.RefreshToken))
            throw new InvalidOperationException("Tokens de sesión incompletos.");
        await SecureStorage.SetAsync(KeyIdToken, _firebase.IdToken);
        await SecureStorage.SetAsync(KeyRefreshToken, _firebase.RefreshToken);
        await SecureStorage.SetAsync(KeyExpiration, DateTime.UtcNow.AddHours(1).ToString("O"));
        var ahoraUtc = DateTime.UtcNow;
        lock (_estadoSesionSync)
        {
            _ultimaValidacionOnlineUtc = ahoraUtc;
        }
        await SecureStorage.SetAsync(KeyUltimaValidacionOnline, ahoraUtc.ToString("O"));
    }

    public async Task<bool> CerrarSesionAsync()
    {
        long generacionANotificar = 0;
        await _edicionCuenta.WaitAsync();
        try
        {
            var (exito, genInvalidada) = await CerrarSesionInternoAsync();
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

    private async Task<(bool exito, long generacionInvalidada)> CerrarSesionInternoAsync()
    {
        var generacionInvalidada = InvalidarEstadoEnMemoriaYLimpiarTemporal();

        bool marcaOk = MarcarSesionInvalidada(true);

        bool resultadoFirebase;
        try
        {
            resultadoFirebase = await _firebase.SignOutAsync();
        }
        catch (Exception ex)
        {
            resultadoFirebase = false;
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error cerrando sesion en FirebaseConexion ({ex.GetType().Name}).");
        }

        bool limpiezaSeguraOk;
        try
        {
            limpiezaSeguraOk = await LimpiarSesionAsync();
        }
        catch (Exception ex)
        {
            limpiezaSeguraOk = false;
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error inesperado limpiando SecureStorage ({ex.GetType().Name}).");
        }

        bool cierreSqliteOk;
        try
        {
            cierreSqliteOk = await CerrarSesionEnSqliteAsync();
        }
        catch (Exception ex)
        {
            cierreSqliteOk = false;
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error inesperado cerrando sesion en SQLite ({ex.GetType().Name}).");
        }

        return (marcaOk && resultadoFirebase && limpiezaSeguraOk && cierreSqliteOk, generacionInvalidada);
    }

    private long InvalidarEstadoEnMemoriaYLimpiarTemporal(DateTime? ultimaValidacionPreservada = null)
    {
        long nuevaGeneracion;
        lock (_estadoSesionSync)
        {
            _uidActual = null;
            _sesionValida = false;
            _ultimaValidacionOnlineUtc = ultimaValidacionPreservada ?? default;
            _generacionSesion++;
            nuevaGeneracion = _generacionSesion;
        }

        LimpiarEstadosTemporalesEnMemoria();
        return nuevaGeneracion;
    }

    private long PublicarSesionActivaYLimpiarTemporal(string uid, DateTime ultimaValidacionUtc, bool forzarNuevaGeneracion)
    {
        long generacionPublicada = 0;
        bool cambio;
        lock (_estadoSesionSync)
        {
            cambio = forzarNuevaGeneracion ||
                     !_sesionValida ||
                     !string.Equals(_uidActual, uid, StringComparison.Ordinal);

            _uidActual = uid;
            _ultimaValidacionOnlineUtc = ultimaValidacionUtc;
            _sesionValida = true;

            if (cambio)
            {
                _generacionSesion++;
                generacionPublicada = _generacionSesion;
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

        while (true)
        {
            long previa = Volatile.Read(ref _ultimaGeneracionNotificada);
            if (generacionEvento <= previa)
                return;

            if (Interlocked.CompareExchange(ref _ultimaGeneracionNotificada, generacionEvento, previa) == previa)
                break;
        }

        var handlers = SesionCambiada;
        if (handlers is null)
            return;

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
            var estadoMarca = EvaluarMarcaInvalidacion();
            if (estadoMarca != EstadoMarcaInvalidacion.NoInvalidada)
            {
                generacionANotificar = InvalidarEstadoEnMemoriaYLimpiarTemporal();
                if (estadoMarca == EstadoMarcaInvalidacion.Invalidada)
                {
                    await LimpiarSesionAsync();
                    await CerrarSesionEnSqliteAsync();
                }
                return null;
            }

            await AsegurarLimpiezaTokensYDiagnosticoAsync();

            var idToken = await SecureStorage.GetAsync(KeyIdToken);
            var refreshToken = await SecureStorage.GetAsync(KeyRefreshToken);
            var email = await SecureStorage.GetAsync(KeyEmail);
            var localId = await SecureStorage.GetAsync(KeyLocalId);
            var expirationStr = await SecureStorage.GetAsync(KeyExpiration);
            var ultimaValidacionStr = await SecureStorage.GetAsync(KeyUltimaValidacionOnline);

            if (string.IsNullOrEmpty(idToken) ||
                string.IsNullOrEmpty(refreshToken) ||
                string.IsNullOrEmpty(email) ||
                string.IsNullOrEmpty(localId) ||
                string.Equals(localId, "usuario_local", StringComparison.OrdinalIgnoreCase))
            {
                generacionANotificar = InvalidarEstadoEnMemoriaYLimpiarTemporal();
                return null;
            }

            var estadoSqlite = await EvaluarEstadoSesionEnSqliteAsync(localId);
            if (estadoSqlite != EstadoSesionSqlite.ActivaONoRegistrada)
            {
                generacionANotificar = InvalidarEstadoEnMemoriaYLimpiarTemporal();
                if (estadoSqlite == EstadoSesionSqlite.Cerrada)
                {
                    MarcarSesionInvalidada(true);
                    await LimpiarSesionAsync();
                }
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

            DateTime ultimaValidacionUtc;
            if (DateTime.TryParse(
                ultimaValidacionStr,
                CultureInfo.InvariantCulture,
                DateTimeStyles.RoundtripKind,
                out var parsedUltimaValidacion))
            {
                ultimaValidacionUtc = parsedUltimaValidacion.ToUniversalTime();
            }
            else
            {
                // Si la sesión se guardó antes de existir KeyUltimaValidacionOnline, inferirla de la emisión del token (expiración - 1h)
                ultimaValidacionUtc = tieneExpiracion
                    ? fechaExpiracion.AddHours(-1)
                    : DateTime.UtcNow;
                await GuardarClaveSeguraAsync(KeyUltimaValidacionOnline, ultimaValidacionUtc.ToString("O"));
            }

            bool excedioVentanaOffline = (DateTime.UtcNow - ultimaValidacionUtc) > TimeSpan.FromDays(MaxDiasOffline);
            bool tokenExpiradoOProximo = !tieneExpiracion || fechaExpiracion <= DateTime.UtcNow.AddMinutes(5);

            if (excedioVentanaOffline || tokenExpiradoOProximo)
            {
                var (renovado, nuevoToken, nuevoRefresh, expiresIn, _, rechazadoPorServidor, _) =
                    await _firebase.RenovarTokenDetalladoAsync();

                if (renovado && !string.IsNullOrEmpty(nuevoToken))
                {
                    idToken = nuevoToken;
                    if (!string.IsNullOrEmpty(nuevoRefresh))
                        refreshToken = nuevoRefresh;

                    var ahoraUtc = DateTime.UtcNow;
                    int segundosValidez = expiresIn <= 0 ? 3600 : expiresIn;
                    await GuardarSesionAsync(email, localId, idToken, refreshToken, segundosValidez, ahoraUtc);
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
                    generacionANotificar = PublicarSesionActivaYLimpiarTemporal(localId, ahoraUtc, forzarNuevaGeneracion: false);
                    return renovadoLocal;
                }

                if (rechazadoPorServidor)
                {
                    // Solo un rechazo explícito y confirmado de Firebase cierra la sesión
                    var (_, genInvalidada) = await CerrarSesionInternoAsync();
                    generacionANotificar = genInvalidada;
                    return null;
                }

                if (excedioVentanaOffline)
                {
                    // Pasaron más de 30 días sin validación online: solicitar conexión para renovar o iniciar sesión,
                    // pero NO borrar datos de SQLite ni destruir el refresh token almacenado.
                    generacionANotificar = InvalidarEstadoEnMemoriaYLimpiarTemporal(ultimaValidacionUtc);
                    return null;
                }

                // Error de red/timeout dentro de la ventana permitida de 30 días: mantener la sesión local activa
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
                generacionANotificar = PublicarSesionActivaYLimpiarTemporal(localId, ultimaValidacionUtc, forzarNuevaGeneracion: false);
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
            generacionANotificar = PublicarSesionActivaYLimpiarTemporal(localId, ultimaValidacionUtc, forzarNuevaGeneracion: false);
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
            var activos = await db.Table<UsuarioLocal>().Where(u => u.SesionIniciada).ToListAsync();
            foreach (var u in activos)
            {
                u.SesionIniciada = false;
                u.Token = string.Empty;
                await db.UpdateAsync(u);
            }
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
            await SecureStorage.SetAsync(KeyIdToken, idToken);

            if (!string.IsNullOrEmpty(refreshToken))
                await SecureStorage.SetAsync(KeyRefreshToken, refreshToken);

            await SecureStorage.SetAsync(KeyEmail, email);

            if (!string.IsNullOrEmpty(localId))
                await SecureStorage.SetAsync(KeyLocalId, localId);

            await SecureStorage.SetAsync(KeyExpiration, CalcularExpiracion(expiresIn <= 0 ? 3600 : expiresIn).ToString("O"));
            await SecureStorage.SetAsync(KeyUltimaValidacionOnline, ultimaValidacionUtc.ToUniversalTime().ToString("O"));
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error guardando sesion: {ex.Message}");
            return false;
        }
    }

    private static async Task GuardarClaveSeguraAsync(string clave, string valor)
    {
        try
        {
            await SecureStorage.SetAsync(clave, valor);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error guardando clave en SecureStorage: {ex.Message}");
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

        foreach (var clave in claves)
        {
            try
            {
                SecureStorage.Remove(clave);
            }
            catch (Exception ex)
            {
                todoLimpio = false;
                System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error eliminando clave de sesion '{clave}' ({ex.GetType().Name}).");
            }

            try
            {
                var restante = await SecureStorage.GetAsync(clave);
                if (restante is not null)
                    todoLimpio = false;
            }
            catch (Exception ex)
            {
                todoLimpio = false;
                System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] No se pudo verificar ausencia de clave '{clave}' ({ex.GetType().Name}).");
            }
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
