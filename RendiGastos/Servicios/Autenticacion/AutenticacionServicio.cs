using System.Globalization;
using RendiGastos.Modelos.Gastos;
using RendiGastos.Modelos.Rendiciones;
using RendiGastos.Modelos.Usuario;
using RendiGastos.Servicios.BaseDatos;
using RendiGastos.Servicios.Firebase;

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

    private string? _uidActual;
    private bool _sesionValida;
    private DateTime _ultimaValidacionOnlineUtc;
    private bool _limpiezaTokensRealizada;

    public static AutenticacionServicio? InstanciaActiva { get; private set; }

    public AutenticacionServicio(SqliteServicio? sqlite = null, FirebaseConexion? firebase = null)
    {
        _firebase = firebase ?? new FirebaseConexion();
        _sqlite = sqlite;
        InstanciaActiva = this;
    }

    public bool TieneSesionValida()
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

    public string? ObtenerUidActual()
    {
        if (TieneSesionValida())
        {
            return _uidActual;
        }

        return null;
    }

    public async Task<UsuarioLocal?> IniciarSesionAsync(string correo, string contrasena)
    {
        var (exito, localId, idToken, refreshToken, expiresIn, mensaje) =
            await _firebase.SignInAsync(correo, contrasena);

        if (!exito || string.IsNullOrEmpty(idToken) || string.IsNullOrEmpty(localId))
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Login fallido: {mensaje}");
            return null;
        }

        var ahoraUtc = DateTime.UtcNow;
        _firebase.EstablecerTokens(idToken, refreshToken);
        _firebase.EstablecerLocalId(localId);
        _uidActual = localId;
        _ultimaValidacionOnlineUtc = ahoraUtc;
        _sesionValida = true;

        var expiracion = CalcularExpiracion(expiresIn);
        await GuardarSesionAsync(correo, localId, idToken, refreshToken, expiresIn, ahoraUtc);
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

        await GuardarUsuarioLocalEnSqliteAsync(usuarioLocal);
        return usuarioLocal;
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
        await _edicionCuenta.WaitAsync();
        try
        {
            var perfil = await ObtenerPerfilAsync();
            if (perfil is null) return (false, "Inicia sesión nuevamente.");
            var renovacion = await _firebase.RenovarTokenAsync();
            if (!renovacion.exito || string.IsNullOrEmpty(renovacion.nuevoIdToken))
                return (false, "No se pudo validar la sesión. Revisa tu conexión o inicia sesión nuevamente.");
            var resultado = await _firebase.ActualizarCuentaAsync(renovacion.nuevoIdToken, nombre: nombre);
            await GuardarTokensCuentaAsync();
            if (!resultado.exito) return resultado;
            Preferences.Set($"nombre_usuario_{perfil.Correo.ToLowerInvariant()}", nombre);
            perfil.NombreCompleto = nombre;
            perfil.FechaExpiracionToken = DateTime.UtcNow.AddHours(1);
            await GuardarUsuarioLocalEnSqliteAsync(perfil);
            return (true, "Nombre actualizado.");
        }
        finally { _edicionCuenta.Release(); }
    }

    public async Task<(bool exito, string mensaje)> CambiarContrasenaAsync(string actual, string nueva)
    {
        if (string.IsNullOrEmpty(actual)) return (false, "Ingresa tu contraseña actual.");
        if (nueva.Length < 6) return (false, "La nueva contraseña debe tener al menos 6 caracteres.");
        if (actual == nueva) return (false, "La nueva contraseña debe ser diferente de la actual.");
        await _edicionCuenta.WaitAsync();
        try
        {
            var perfil = await ObtenerPerfilAsync();
            if (perfil is null) return (false, "Inicia sesión nuevamente.");
            // Reautenticar sin reemplazar la sesión actual si la contraseña es incorrecta.
            using var verificacion = new FirebaseConexion();
            var login = await verificacion.SignInAsync(perfil.Correo, actual);
            if (!login.exito || login.localId != perfil.Uid || string.IsNullOrEmpty(login.idToken))
                return (false, "No se pudo validar la contraseña actual. Verifica tus datos y la conexión.");
            var resultado = await verificacion.ActualizarCuentaAsync(login.idToken, contrasena: nueva);
            if (!resultado.exito) return resultado;
            _firebase.EstablecerTokens(verificacion.IdToken, verificacion.RefreshToken);
            try { await GuardarTokensCuentaAsync(); }
            catch { return (true, "Contraseña actualizada. No se pudo conservar la sesión: vuelve a iniciar sesión antes de cerrar la aplicación."); }
            return (true, "Contraseña actualizada.");
        }
        finally { _edicionCuenta.Release(); }
    }

    private async Task GuardarTokensCuentaAsync()
    {
        if (string.IsNullOrEmpty(_firebase.IdToken) || string.IsNullOrEmpty(_firebase.RefreshToken)) return;
        await SecureStorage.SetAsync(KeyIdToken, _firebase.IdToken);
        await SecureStorage.SetAsync(KeyRefreshToken, _firebase.RefreshToken);
        await SecureStorage.SetAsync(KeyExpiration, DateTime.UtcNow.AddHours(1).ToString("O"));
        _ultimaValidacionOnlineUtc = DateTime.UtcNow;
        await SecureStorage.SetAsync(KeyUltimaValidacionOnline, _ultimaValidacionOnlineUtc.ToString("O"));
    }
    public async Task<bool> CerrarSesionAsync()
    {
        var resultado = await _firebase.SignOutAsync();
        _uidActual = null;
        _sesionValida = false;
        _ultimaValidacionOnlineUtc = default;
        await LimpiarSesionAsync();
        await CerrarSesionEnSqliteAsync();
        return resultado;
    }

    public async Task<UsuarioLocal?> RestaurarSesionAsync()
    {
        try
        {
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
                _uidActual = null;
                _sesionValida = false;
                _ultimaValidacionOnlineUtc = default;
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

                    _uidActual = localId;
                    _ultimaValidacionOnlineUtc = ahoraUtc;
                    _sesionValida = true;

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
                    return renovadoLocal;
                }

                if (rechazadoPorServidor)
                {
                    // Solo un rechazo explícito y confirmado de Firebase cierra la sesión
                    _uidActual = null;
                    _sesionValida = false;
                    _ultimaValidacionOnlineUtc = default;
                    await LimpiarSesionAsync();
                    await CerrarSesionEnSqliteAsync();
                    return null;
                }

                if (excedioVentanaOffline)
                {
                    // Pasaron más de 30 días sin validación online: solicitar conexión para renovar o iniciar sesión,
                    // pero NO borrar datos de SQLite ni destruir el refresh token almacenado.
                    _uidActual = null;
                    _sesionValida = false;
                    _ultimaValidacionOnlineUtc = ultimaValidacionUtc;
                    return null;
                }

                // Error de red/timeout dentro de la ventana permitida de 30 días: mantener la sesión local activa
                _uidActual = localId;
                _ultimaValidacionOnlineUtc = ultimaValidacionUtc;
                _sesionValida = true;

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
                return offlineLocal;
            }

            _uidActual = localId;
            _ultimaValidacionOnlineUtc = ultimaValidacionUtc;
            _sesionValida = true;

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
            return restaurado;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error restaurando sesion: {ex.Message}");
            return null;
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

    private async Task GuardarUsuarioLocalEnSqliteAsync(UsuarioLocal usuarioLocal)
    {
        if (_sqlite is null || string.IsNullOrWhiteSpace(usuarioLocal.Uid))
            return;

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
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error guardando UsuarioLocal en SQLite: {ex.Message}");
        }
    }

    private async Task CerrarSesionEnSqliteAsync()
    {
        if (_sqlite is null)
            return;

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
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error cerrando sesion en SQLite: {ex.Message}");
        }
    }

    private async Task GuardarSesionAsync(string email, string? localId, string idToken, string? refreshToken, int expiresIn, DateTime ultimaValidacionUtc)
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
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error guardando sesion: {ex.Message}");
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

    private Task LimpiarSesionAsync()
    {
        try
        {
            SecureStorage.Remove(KeyIdToken);
            SecureStorage.Remove(KeyRefreshToken);
            SecureStorage.Remove(KeyEmail);
            SecureStorage.Remove(KeyLocalId);
            SecureStorage.Remove(KeyExpiration);
            SecureStorage.Remove(KeyUltimaValidacionOnline);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AUTENTICACION] Error limpiando sesion: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    private static DateTime CalcularExpiracion(int segundos)
    {
        if (segundos <= 0)
            segundos = 3600;

        return DateTime.UtcNow.AddSeconds(segundos);
    }
}
