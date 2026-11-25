using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace RendiGastos.Servicios.Firebase;

public class FirebaseConexion : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly string _claveApi;
    private string? _idToken;
    private string? _refreshToken;
    private string? _localId;

    public FirebaseConexion(HttpClient? httpClient = null)
    {
        _claveApi = Configuracion.FirebaseConfig.ClaveApi;
        _httpClient = httpClient ?? new HttpClient();
    }

    public string? NombreActual { get; private set; }
    public string? IdToken => _idToken;
    public string? RefreshToken => _refreshToken;
    public string? LocalId => _localId;

    public void EstablecerTokens(string? idToken, string? refreshToken)
    {
        _idToken = idToken;
        _refreshToken = refreshToken;
    }

    public void EstablecerLocalId(string? localId)
    {
        _localId = localId;
    }

    public async Task<(bool exito, string? localId, string? idToken, string? refreshToken, int expiresIn, string mensaje)> SignInAsync(string correo, string contrasena)
    {
        try
        {
            var payload = new { email = correo, password = contrasena, returnSecureToken = true };
            var json = JsonSerializer.Serialize(payload);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            var url = $"https://identitytoolkit.googleapis.com/v1/accounts:signInWithPassword?key={_claveApi}";
            var response = await _httpClient.PostAsync(url, content);
            var responseBody = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                var mensaje = MapearErrorFirebase(ExtraerMensajeError(responseBody));
                System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignIn HTTP {(int)response.StatusCode}: {mensaje}");
                return (false, null, null, null, 0, mensaje);
            }

            using var doc = JsonDocument.Parse(responseBody);
            NombreActual = LeerCadena(doc.RootElement, "displayName");
            var localId = LeerCadena(doc.RootElement, "localId");
            var idToken = LeerCadena(doc.RootElement, "idToken");
            var refreshToken = LeerCadena(doc.RootElement, "refreshToken");
            var expiresIn = LeerEntero(doc.RootElement, "expiresIn", 3600);

            if (string.IsNullOrWhiteSpace(localId) || string.IsNullOrWhiteSpace(idToken))
            {
                System.Diagnostics.Debug.WriteLine("[FIREBASE] SignIn OK HTTP, pero la respuesta no contiene localId/idToken");
                return (false, null, null, null, 0, "Respuesta incompleta de Firebase");
            }

            _localId = localId;
            _idToken = idToken;
            _refreshToken = refreshToken;

            System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignIn OK - UID: {localId}, expira en: {expiresIn}s");
            return (true, localId, idToken, refreshToken, expiresIn, "OK");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignIn excepcion: {ex.GetType().Name}: {ex.Message}");
            return (false, null, null, null, 0, "Error de conexion");
        }
    }

    public async Task<(bool exito, string? localId, string? idToken, string? refreshToken, int expiresIn, string mensaje)> SignUpAsync(string correo, string contrasena)
    {
        try
        {
            var payload = new { email = correo, password = contrasena, returnSecureToken = true };
            var json = JsonSerializer.Serialize(payload);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            var url = $"https://identitytoolkit.googleapis.com/v1/accounts:signUp?key={_claveApi}";
            var response = await _httpClient.PostAsync(url, content);
            var responseBody = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                var mensaje = MapearErrorFirebase(ExtraerMensajeError(responseBody));
                System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignUp HTTP {(int)response.StatusCode}: {mensaje}");
                return (false, null, null, null, 0, mensaje);
            }

            using var doc = JsonDocument.Parse(responseBody);
            var localId = LeerCadena(doc.RootElement, "localId");
            var idToken = LeerCadena(doc.RootElement, "idToken");
            var refreshToken = LeerCadena(doc.RootElement, "refreshToken");
            var expiresIn = LeerEntero(doc.RootElement, "expiresIn", 3600);

            if (string.IsNullOrWhiteSpace(localId) || string.IsNullOrWhiteSpace(idToken))
            {
                System.Diagnostics.Debug.WriteLine("[FIREBASE] SignUp OK HTTP, pero la respuesta no contiene localId/idToken");
                return (false, null, null, null, 0, "Respuesta incompleta de Firebase");
            }

            _localId = localId;
            _idToken = idToken;
            _refreshToken = refreshToken;

            System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignUp OK - UID: {localId}");
            return (true, localId, idToken, refreshToken, expiresIn, "OK");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignUp excepcion: {ex.GetType().Name}: {ex.Message}");
            return (false, null, null, null, 0, "Error de conexion");
        }
    }

    public async Task<(bool exito, string mensaje)> ResetPasswordAsync(string correo)
    {
        try
        {
            var payload = new { requestType = "PASSWORD_RESET", email = correo };
            var json = JsonSerializer.Serialize(payload);
            var content = new StringContent(json, Encoding.UTF8, "application/json");

            var url = $"https://identitytoolkit.googleapis.com/v1/accounts:sendOobCode?key={_claveApi}";
            var response = await _httpClient.PostAsync(url, content);
            var responseBody = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                var mensaje = MapearErrorFirebase(ExtraerMensajeError(responseBody));
                System.Diagnostics.Debug.WriteLine($"[FIREBASE] ResetPassword HTTP {(int)response.StatusCode}: {mensaje}");
                return (false, mensaje);
            }

            System.Diagnostics.Debug.WriteLine("[FIREBASE] ResetPassword OK - enlace enviado");
            return (true, "OK");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[FIREBASE] ResetPassword excepcion: {ex.GetType().Name}: {ex.Message}");
            return (false, "Error de conexion");
        }
    }

    internal bool UltimaActualizacionResultadoIncierto { get; private set; }

    public async Task<(bool exito, string mensaje)> ActualizarCuentaAsync(string token, string? nombre = null, string? contrasena = null)
    {
        UltimaActualizacionResultadoIncierto = false;
        HttpResponseMessage response;
        string body;
        try
        {
            var datos = new Dictionary<string, object> { ["idToken"] = token, ["returnSecureToken"] = true };
            if (nombre is not null) datos["displayName"] = nombre;
            if (contrasena is not null) datos["password"] = contrasena;
            using var content = new StringContent(JsonSerializer.Serialize(datos), Encoding.UTF8, "application/json");
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://identitytoolkit.googleapis.com/v1/accounts:update?key={_claveApi}")
            {
                Content = content
            };
            response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        }
        catch (HttpRequestException)
        {
            UltimaActualizacionResultadoIncierto = true;
            return (false, "No se pudo confirmar si el cambio se aplicó por un problema de conexión. Verifica tu conexión antes de intentar nuevamente.");
        }
        catch (TaskCanceledException)
        {
            UltimaActualizacionResultadoIncierto = true;
            return (false, "No se pudo confirmar si el cambio se aplicó porque se agotó el tiempo de espera. Verifica tu conexión antes de intentar nuevamente.");
        }
        catch (Exception)
        {
            UltimaActualizacionResultadoIncierto = true;
            return (false, "No se pudo confirmar si el cambio se aplicó debido a un error inesperado. Verifica tu sesión antes de intentar nuevamente.");
        }

        using (response)
        {
            try
            {
                body = await response.Content.ReadAsStringAsync();
            }
            catch (Exception)
            {
                if (response.IsSuccessStatusCode)
                    return ProcesarRespuestaExitosaSinTokens(token, contrasena);

                return (false, "No se pudo interpretar la respuesta del servidor. Intenta nuevamente.");
            }

            if (!response.IsSuccessStatusCode)
            {
                var codigo = ExtraerMensajeError(body);
                return (false, codigo.StartsWith("WEAK_PASSWORD", StringComparison.Ordinal) ? "La contraseña no cumple la política de seguridad de la cuenta." :
                    codigo is "CREDENTIAL_TOO_OLD_LOGIN_AGAIN" or "INVALID_ID_TOKEN" or "TOKEN_EXPIRED" or "USER_NOT_FOUND" ? "Inicia sesión nuevamente para continuar." :
                    codigo == "USER_DISABLED" ? "La cuenta está deshabilitada. Contacta al administrador." :
                    codigo == "TOO_MANY_ATTEMPTS_TRY_LATER" ? "Demasiados intentos. Intenta más tarde." :
                    "No se pudo actualizar la cuenta. Intenta nuevamente.");
            }

            try
            {
                using var doc = JsonDocument.Parse(body);
                var nuevoIdToken = LeerCadena(doc.RootElement, "idToken");
                var nuevoRefreshToken = LeerCadena(doc.RootElement, "refreshToken");
                if (contrasena is not null)
                {
                    _idToken = string.IsNullOrWhiteSpace(nuevoIdToken) ? null : nuevoIdToken;
                    _refreshToken = string.IsNullOrWhiteSpace(nuevoRefreshToken) ? null : nuevoRefreshToken;
                }
                else
                {
                    _idToken = string.IsNullOrWhiteSpace(nuevoIdToken) ? token : nuevoIdToken;
                    _refreshToken = string.IsNullOrWhiteSpace(nuevoRefreshToken) ? _refreshToken : nuevoRefreshToken;
                }
                return (true, "Cambios guardados.");
            }
            catch (Exception)
            {
                return ProcesarRespuestaExitosaSinTokens(token, contrasena);
            }
        }
    }

    private (bool exito, string mensaje) ProcesarRespuestaExitosaSinTokens(string tokenPrevio, string? contrasena)
    {
        if (contrasena is not null)
        {
            _idToken = null;
            _refreshToken = null;
        }
        else
        {
            _idToken = tokenPrevio;
        }
        return (true, "Cambios guardados.");
    }
    public async Task<bool> SignOutAsync()
    {
        _idToken = null;
        _refreshToken = null;
        _localId = null;
        NombreActual = null;
        System.Diagnostics.Debug.WriteLine("[FIREBASE] SignOut OK - tokens eliminados");
        return true;
    }

    public async Task<(bool exito, string? nuevoIdToken, string? nuevoRefreshToken, int expiresIn, string mensaje)> RenovarTokenAsync()
    {
        var resultado = await RenovarTokenDetalladoAsync();
        return (resultado.exito, resultado.nuevoIdToken, resultado.nuevoRefreshToken, resultado.expiresIn, resultado.mensaje);
    }

    public async Task<(bool exito, string? nuevoIdToken, string? nuevoRefreshToken, int expiresIn, string mensaje, bool tokenRechazadoPorServidor, bool esErrorRed)> RenovarTokenDetalladoAsync()
    {
        if (string.IsNullOrEmpty(_refreshToken))
            return (false, null, null, 0, "No hay refresh token", false, false);

        try
        {
            var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = _refreshToken
            });

            var url = $"https://securetoken.googleapis.com/v1/token?key={_claveApi}";
            var response = await _httpClient.PostAsync(url, form);
            var responseBody = await response.Content.ReadAsStringAsync();

            if (!response.IsSuccessStatusCode)
            {
                var codigoCrudo = ExtraerMensajeError(responseBody);
                var mensaje = MapearErrorFirebase(codigoCrudo);
                var statusCode = (int)response.StatusCode;
                bool rechazadoConfirmado = (statusCode == 400 || statusCode == 401 || statusCode == 403) &&
                    EsCodigoRechazoDefinitivoToken(codigoCrudo);
                bool errorTransitorioORed = statusCode >= 500 || statusCode == 408 || statusCode == 429;

                System.Diagnostics.Debug.WriteLine($"[FIREBASE] Refresh HTTP {statusCode}: {mensaje} (rechazado={rechazadoConfirmado})");
                return (false, null, null, 0, mensaje, rechazadoConfirmado, errorTransitorioORed);
            }

            using var doc = JsonDocument.Parse(responseBody);
            var nuevoIdToken = LeerCadena(doc.RootElement, "id_token");
            var nuevoRefreshToken = LeerCadena(doc.RootElement, "refresh_token");
            var expiresIn = LeerEntero(doc.RootElement, "expires_in", 3600);

            if (string.IsNullOrWhiteSpace(nuevoIdToken))
            {
                System.Diagnostics.Debug.WriteLine("[FIREBASE] Refresh OK HTTP, pero no contiene id_token");
                return (false, null, null, 0, "Respuesta incompleta de Firebase", false, false);
            }

            if (string.IsNullOrWhiteSpace(nuevoRefreshToken))
                nuevoRefreshToken = _refreshToken;

            _idToken = nuevoIdToken;
            _refreshToken = nuevoRefreshToken;

            System.Diagnostics.Debug.WriteLine("[FIREBASE] Refresh OK - token renovado");
            return (true, nuevoIdToken, nuevoRefreshToken, expiresIn, "OK", false, false);
        }
        catch (HttpRequestException ex)
        {
            System.Diagnostics.Debug.WriteLine($"[FIREBASE] Refresh error de red: {ex.GetType().Name}: {ex.Message}");
            return (false, null, null, 0, "Error de conexion", false, true);
        }
        catch (TaskCanceledException ex)
        {
            System.Diagnostics.Debug.WriteLine($"[FIREBASE] Refresh timeout: {ex.GetType().Name}: {ex.Message}");
            return (false, null, null, 0, "Tiempo de espera agotado", false, true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[FIREBASE] Refresh excepcion: {ex.GetType().Name}: {ex.Message}");
            return (false, null, null, 0, "Error de conexion", false, true);
        }
    }

    public static bool EsCodigoRechazoDefinitivoToken(string codigo)
    {
        if (string.IsNullOrWhiteSpace(codigo))
            return false;

        return codigo.Equals("INVALID_REFRESH_TOKEN", StringComparison.OrdinalIgnoreCase) ||
               codigo.Equals("TOKEN_EXPIRED", StringComparison.OrdinalIgnoreCase) ||
               codigo.Equals("USER_DISABLED", StringComparison.OrdinalIgnoreCase) ||
               codigo.Equals("USER_NOT_FOUND", StringComparison.OrdinalIgnoreCase) ||
               codigo.Equals("INVALID_GRANT", StringComparison.OrdinalIgnoreCase);
    }

    private static string LeerCadena(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String)
            return value.GetString() ?? string.Empty;
        return string.Empty;
    }

    private static int LeerEntero(JsonElement element, string propertyName, int valorPorDefecto)
    {
        if (!element.TryGetProperty(propertyName, out var value))
            return valorPorDefecto;

        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var numero))
            return numero;

        if (value.ValueKind == JsonValueKind.String && int.TryParse(value.GetString(), out var texto))
            return texto;

        return valorPorDefecto;
    }

    public static string ExtraerMensajeError(string responseBody)
    {
        try
        {
            using var doc = JsonDocument.Parse(responseBody);
            if (doc.RootElement.TryGetProperty("error", out var errorElement))
            {
                if (errorElement.ValueKind == JsonValueKind.Object &&
                    errorElement.TryGetProperty("message", out var messageElement) &&
                    messageElement.ValueKind == JsonValueKind.String)
                {
                    return messageElement.GetString() ?? "Error desconocido";
                }

                if (errorElement.ValueKind == JsonValueKind.String)
                    return errorElement.GetString() ?? "Error desconocido";
            }

            return "Error desconocido";
        }
        catch
        {
            return "Error desconocido";
        }
    }

    public static string MapearErrorFirebase(string codigo)
    {
        return codigo switch
        {
            "INVALID_LOGIN_CREDENTIALS" => "Correo o contrasena incorrectos.",
            "EMAIL_NOT_FOUND" => "No existe una cuenta con ese correo.",
            "INVALID_PASSWORD" => "Contrasena incorrecta.",
            "EMAIL_EXISTS" => "Ya existe una cuenta con ese correo.",
            "WEAK_PASSWORD" => "La contrasena es demasiado debil.",
            "INVALID_EMAIL" => "El correo no tiene un formato valido.",
            "USER_DISABLED" => "La cuenta esta deshabilitada.",
            "TOO_MANY_ATTEMPTS_TRY_LATER" => "Demasiados intentos. Intenta mas tarde.",
            "EMAIL_NOT_VERIFIED" => "El correo no esta verificado.",
            "TOKEN_EXPIRED" => "La sesion ha vencido. Inicia sesion nuevamente.",
            "INVALID_REFRESH_TOKEN" => "La sesion no es valida. Inicia sesion nuevamente.",
            "USER_NOT_FOUND" => "No existe una cuenta con ese correo.",
            "MISSING_PASSWORD" => "Debes ingresar una contrasena.",
            "Error desconocido" => "Error desconocido de Firebase.",
            _ => codigo
        };
    }

    public void Dispose()
    {
        _httpClient?.Dispose();
    }
}