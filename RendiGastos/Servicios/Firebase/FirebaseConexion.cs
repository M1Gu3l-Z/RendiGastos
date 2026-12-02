using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;

namespace RendiGastos.Servicios.Firebase;

public enum TipoErrorFirebase
{
    Ninguno = 0,
    SinInternet,
    FalloDns,
    Timeout,
    ServicioTemporalmenteInaccesible,
    CredencialesInvalidas,
    CuentaDeshabilitada,
    UsuarioNoEncontrado,
    DemasiadosIntentos,
    ErrorTls,
    RespuestaRemotaInvalida,
    CanceladaPorSesion,
    ErrorDesconocido
}

public sealed record ResultadoSignInFirebase(
    bool Exito,
    TipoErrorFirebase TipoError,
    int? CodigoHttp,
    string? CodigoFirebase,
    string? LocalId,
    string? IdToken,
    string? RefreshToken,
    int ExpiresIn,
    string? NombreActual,
    DateTime? FechaServidorUtc,
    string Mensaje)
{
    public bool EsElegibleParaFallbackOffline =>
        TipoError is TipoErrorFirebase.SinInternet
            or TipoErrorFirebase.FalloDns
            or TipoErrorFirebase.Timeout
            or TipoErrorFirebase.ServicioTemporalmenteInaccesible;
}

public class FirebaseConexion : IDisposable
{
    public static readonly TimeSpan TimeoutSignInPorDefecto = TimeSpan.FromSeconds(5);

    private readonly HttpClient _httpClient;
    private readonly string _claveApi;
    private string? _idToken;
    private string? _refreshToken;
    private string? _localId;

    public FirebaseConexion(HttpClient? httpClient = null)
    {
        _claveApi = Configuracion.FirebaseConfig.ClaveApi;
        _httpClient = httpClient ?? CrearHttpClientPorDefecto();
    }

    private static HttpClient CrearHttpClientPorDefecto()
    {
#if ANDROID
        var handler = new Xamarin.Android.Net.AndroidMessageHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(8),
            ReadTimeout = TimeSpan.FromSeconds(15)
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
#else
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeoutSignInPorDefecto
        };
        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
#endif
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
        var detalle = await SignInDetalladoAsync(correo, contrasena).ConfigureAwait(false);
        return (detalle.Exito, detalle.LocalId, detalle.IdToken, detalle.RefreshToken, detalle.ExpiresIn, detalle.Mensaje);
    }

    public async Task<ResultadoSignInFirebase> SignInDetalladoAsync(
        string correo,
        string contrasena,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var timeoutEfectivo = timeout is { TotalMilliseconds: > 0 } ? timeout.Value : TimeoutSignInPorDefecto;
        using var timeoutCts = new CancellationTokenSource(timeoutEfectivo);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        var payload = new { email = correo, password = contrasena, returnSecureToken = true };
        var json = JsonSerializer.Serialize(payload);
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var request = new HttpRequestMessage(
            HttpMethod.Post,
            $"https://identitytoolkit.googleapis.com/v1/accounts:signInWithPassword?key={_claveApi}")
        {
            Content = content
        };
        bool delegarLimpiezaRequest = false;

        try
        {
            var sendTask = _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linkedCts.Token);
            HttpResponseMessage response;
            try
            {
                response = await sendTask.WaitAsync(linkedCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!sendTask.IsCompleted)
            {
                delegarLimpiezaRequest = true;
                _ = sendTask.ContinueWith(
                    t =>
                    {
                        try
                        {
                            if (t.IsCompletedSuccessfully)
                                t.Result.Dispose();
                            else
                                _ = t.Exception;
                        }
                        catch
                        {
                            // Ignorar errores de limpieza tardía
                        }
                        finally
                        {
                            request.Dispose();
                            content.Dispose();
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
                throw;
            }

            using (response)
            {
                var statusCode = (int)response.StatusCode;
                var fechaServidorUtc = response.Headers.Date?.UtcDateTime;

                var readTask = response.Content.ReadAsStringAsync(linkedCts.Token);
                string responseBody;
                try
                {
                    responseBody = await readTask.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!readTask.IsCompleted)
                {
                    _ = readTask.ContinueWith(
                        t => { _ = t.Exception; },
                        CancellationToken.None,
                        TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    throw;
                }

                if (!response.IsSuccessStatusCode)
                {
                    return ClasificarErrorHttpSignIn(statusCode, responseBody, fechaServidorUtc);
                }

                string? displayName;
                string localId;
                string idToken;
                string refreshToken;
                int expiresIn;

                try
                {
                    using var doc = JsonDocument.Parse(responseBody);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    {
                        return new ResultadoSignInFirebase(
                            false, TipoErrorFirebase.RespuestaRemotaInvalida, statusCode, null,
                            null, null, null, 0, null, fechaServidorUtc, "Respuesta invalida de Firebase.");
                    }

                    displayName = LeerCadena(doc.RootElement, "displayName");
                    localId = LeerCadena(doc.RootElement, "localId");
                    idToken = LeerCadena(doc.RootElement, "idToken");
                    refreshToken = LeerCadena(doc.RootElement, "refreshToken");
                    expiresIn = LeerEntero(doc.RootElement, "expiresIn", 3600);
                }
                catch (JsonException)
                {
                    System.Diagnostics.Debug.WriteLine("[FIREBASE] SignIn HTTP 200 con JSON malformado o respuesta no esperada.");
                    return new ResultadoSignInFirebase(
                        false, TipoErrorFirebase.RespuestaRemotaInvalida, statusCode, null,
                        null, null, null, 0, null, fechaServidorUtc, "Respuesta incompleta de Firebase");
                }

                if (string.IsNullOrWhiteSpace(localId) || string.IsNullOrWhiteSpace(idToken))
                {
                    System.Diagnostics.Debug.WriteLine("[FIREBASE] SignIn OK HTTP, pero la respuesta no contiene localId/idToken");
                    return new ResultadoSignInFirebase(
                        false, TipoErrorFirebase.RespuestaRemotaInvalida, statusCode, null,
                        null, null, null, 0, null, fechaServidorUtc, "Respuesta incompleta de Firebase");
                }

                NombreActual = displayName;
                _localId = localId;
                _idToken = idToken;
                _refreshToken = refreshToken;

                System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignIn OK - expira en: {expiresIn}s, hasServerDate={fechaServidorUtc.HasValue}");
                return new ResultadoSignInFirebase(
                    true, TipoErrorFirebase.Ninguno, statusCode, null,
                    localId, idToken, refreshToken, expiresIn, displayName, fechaServidorUtc, "OK");
            }
        }
        catch (OperationCanceledException ex)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                System.Diagnostics.Debug.WriteLine("[FIREBASE] SignIn cancelado por invalidacion o cambio de sesion.");
                return new ResultadoSignInFirebase(
                    false, TipoErrorFirebase.CanceladaPorSesion, null, null,
                    null, null, null, 0, null, null, "Operacion cancelada.");
            }

            if (timeoutCts.IsCancellationRequested)
            {
                System.Diagnostics.Debug.WriteLine("[FIREBASE] SignIn excedio el tiempo de espera configurado.");
                return new ResultadoSignInFirebase(
                    false, TipoErrorFirebase.Timeout, null, null,
                    null, null, null, 0, null, null, "Error de conexion");
            }

            if (ex.InnerException is not null)
            {
                var tipoInterno = ClasificarExcepcionTransporte(ex.InnerException);
                if (tipoInterno == TipoErrorFirebase.ErrorTls)
                {
                    System.Diagnostics.Debug.WriteLine("[FIREBASE] SignIn cancelado con causa TLS (sin fallback offline).");
                    return new ResultadoSignInFirebase(
                        false, TipoErrorFirebase.ErrorTls, null, null,
                        null, null, null, 0, null, null, "Error de conexion segura.");
                }

                if (tipoInterno is TipoErrorFirebase.Timeout
                    or TipoErrorFirebase.FalloDns
                    or TipoErrorFirebase.SinInternet
                    or TipoErrorFirebase.ServicioTemporalmenteInaccesible)
                {
                    System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignIn OperationCanceledException con causa transporte ({tipoInterno}).");
                    return new ResultadoSignInFirebase(
                        false, tipoInterno, null, null,
                        null, null, null, 0, null, null, ObtenerMensajePorTipoErrorTransporte(tipoInterno));
                }
            }

            System.Diagnostics.Debug.WriteLine("[FIREBASE] SignIn cancelado de forma inesperada.");
            return new ResultadoSignInFirebase(
                false, TipoErrorFirebase.ErrorDesconocido, null, null,
                null, null, null, 0, null, null, "Error desconocido de Firebase.");
        }
        catch (TimeoutException)
        {
            System.Diagnostics.Debug.WriteLine("[FIREBASE] SignIn TimeoutException.");
            return new ResultadoSignInFirebase(
                false, TipoErrorFirebase.Timeout, null, null,
                null, null, null, 0, null, null, "Error de conexion");
        }
        catch (AuthenticationException)
        {
            System.Diagnostics.Debug.WriteLine("[FIREBASE] SignIn fallo TLS/AuthenticationException (sin fallback offline).");
            return new ResultadoSignInFirebase(
                false, TipoErrorFirebase.ErrorTls, null, null,
                null, null, null, 0, null, null, "Error de conexion segura.");
        }
        catch (HttpRequestException ex)
        {
            var tipo = ClasificarExcepcionTransporte(ex);
            var mensaje = ObtenerMensajePorTipoErrorTransporte(tipo);
            System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignIn HttpRequestException ({tipo}): {ex.GetType().Name}");
            return new ResultadoSignInFirebase(
                false, tipo, null, null,
                null, null, null, 0, null, null, mensaje);
        }
        catch (Exception ex)
        {
            var tipo = ClasificarExcepcionTransporte(ex);
            var mensaje = ObtenerMensajePorTipoErrorTransporte(tipo);
            System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignIn excepcion transporte/no clasificada ({tipo}): {ex.GetType().Name}");
            return new ResultadoSignInFirebase(
                false, tipo, null, null,
                null, null, null, 0, null, null, mensaje);
        }
        finally
        {
            if (!delegarLimpiezaRequest)
            {
                request.Dispose();
                content.Dispose();
            }
        }
    }

    private static ResultadoSignInFirebase ClasificarErrorHttpSignIn(int statusCode, string responseBody, DateTime? fechaServidorUtc)
    {
        var codigoCrudo = ExtraerMensajeError(responseBody);
        bool tieneCodigoFirebaseConocido = !string.Equals(codigoCrudo, "Error desconocido", StringComparison.Ordinal);

        if ((statusCode == 502 || statusCode == 503 || statusCode == 504) && !tieneCodigoFirebaseConocido)
        {
            System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignIn HTTP {statusCode}: servicio temporalmente inaccesible.");
            return new ResultadoSignInFirebase(
                false, TipoErrorFirebase.ServicioTemporalmenteInaccesible, statusCode, null,
                null, null, null, 0, null, fechaServidorUtc, "Error de conexion");
        }

        if (statusCode == 429 || string.Equals(codigoCrudo, "TOO_MANY_ATTEMPTS_TRY_LATER", StringComparison.OrdinalIgnoreCase))
        {
            var msg = MapearErrorFirebase("TOO_MANY_ATTEMPTS_TRY_LATER");
            System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignIn HTTP {statusCode}: {msg}");
            return new ResultadoSignInFirebase(
                false, TipoErrorFirebase.DemasiadosIntentos, statusCode, codigoCrudo,
                null, null, null, 0, null, fechaServidorUtc, msg);
        }

        if (string.Equals(codigoCrudo, "USER_DISABLED", StringComparison.OrdinalIgnoreCase))
        {
            var msg = MapearErrorFirebase(codigoCrudo);
            System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignIn HTTP {statusCode}: {msg}");
            return new ResultadoSignInFirebase(
                false, TipoErrorFirebase.CuentaDeshabilitada, statusCode, codigoCrudo,
                null, null, null, 0, null, fechaServidorUtc, msg);
        }

        if (string.Equals(codigoCrudo, "USER_NOT_FOUND", StringComparison.OrdinalIgnoreCase))
        {
            var msg = MapearErrorFirebase(codigoCrudo);
            System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignIn HTTP {statusCode}: {msg}");
            return new ResultadoSignInFirebase(
                false, TipoErrorFirebase.UsuarioNoEncontrado, statusCode, codigoCrudo,
                null, null, null, 0, null, fechaServidorUtc, msg);
        }

        if (string.Equals(codigoCrudo, "INVALID_LOGIN_CREDENTIALS", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(codigoCrudo, "INVALID_PASSWORD", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(codigoCrudo, "EMAIL_NOT_FOUND", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(codigoCrudo, "INVALID_EMAIL", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(codigoCrudo, "MISSING_PASSWORD", StringComparison.OrdinalIgnoreCase))
        {
            var msg = MapearErrorFirebase(codigoCrudo);
            System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignIn HTTP {statusCode}: {msg}");
            return new ResultadoSignInFirebase(
                false, TipoErrorFirebase.CredencialesInvalidas, statusCode, codigoCrudo,
                null, null, null, 0, null, fechaServidorUtc, msg);
        }

        if (!tieneCodigoFirebaseConocido)
        {
            System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignIn HTTP {statusCode} sin estructura de error Firebase reconocible.");
            return new ResultadoSignInFirebase(
                false, TipoErrorFirebase.RespuestaRemotaInvalida, statusCode, null,
                null, null, null, 0, null, fechaServidorUtc, "Error desconocido de Firebase.");
        }

        var mensajeMapeado = MapearErrorFirebase(codigoCrudo);
        System.Diagnostics.Debug.WriteLine($"[FIREBASE] SignIn HTTP {statusCode}: {mensajeMapeado}");
        return new ResultadoSignInFirebase(
            false, TipoErrorFirebase.ErrorDesconocido, statusCode, codigoCrudo,
            null, null, null, 0, null, fechaServidorUtc, mensajeMapeado);
    }

    private static string ObtenerMensajePorTipoErrorTransporte(TipoErrorFirebase tipo)
    {
        return tipo switch
        {
            TipoErrorFirebase.ErrorTls => "Error de conexion segura.",
            TipoErrorFirebase.SinInternet or
            TipoErrorFirebase.FalloDns or
            TipoErrorFirebase.Timeout or
            TipoErrorFirebase.ServicioTemporalmenteInaccesible => "Error de conexion",
            _ => "Error desconocido de Firebase."
        };
    }

    private static IEnumerable<Exception> RecorrerCadenaExcepciones(Exception raiz)
    {
        var visitadas = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var cola = new Queue<Exception>();
        if (visitadas.Add(raiz))
            cola.Enqueue(raiz);

        while (cola.Count > 0)
        {
            var actual = cola.Dequeue();
            yield return actual;

            if (actual.InnerException is not null && visitadas.Add(actual.InnerException))
                cola.Enqueue(actual.InnerException);

            if (actual is AggregateException agg)
            {
                foreach (var hija in agg.InnerExceptions)
                {
                    if (hija is not null && visitadas.Add(hija))
                        cola.Enqueue(hija);
                }
            }

#if ANDROID
            if (actual is Java.Lang.Throwable javaThrowable &&
                javaThrowable.Cause is Exception causaJava &&
                visitadas.Add(causaJava))
            {
                cola.Enqueue(causaJava);
            }
#else
            var propCause = actual.GetType().GetProperty("Cause");
            if (propCause is not null && propCause.GetIndexParameters().Length == 0)
            {
                try
                {
                    if (propCause.GetValue(actual) is Exception causa && visitadas.Add(causa))
                        cola.Enqueue(causa);
                }
                catch
                {
                    // Ignorar si la propiedad Cause no es legible
                }
            }
#endif
        }
    }

    private static TipoErrorFirebase ClasificarExcepcionTransporte(Exception ex)
    {
        if (ContieneExcepcionTls(ex))
        {
            return TipoErrorFirebase.ErrorTls;
        }

        foreach (var actual in RecorrerCadenaExcepciones(ex))
        {
            if (actual is HttpRequestException hre)
            {
                if (hre.HttpRequestError == HttpRequestError.SecureConnectionError)
                    return TipoErrorFirebase.ErrorTls;

                if (hre.HttpRequestError == HttpRequestError.NameResolutionError)
                    return TipoErrorFirebase.FalloDns;
            }

            if (actual is SocketException sockEx)
            {
                var tipoSock = sockEx.SocketErrorCode switch
                {
                    SocketError.HostNotFound or
                    SocketError.NoData or
                    SocketError.TryAgain or
                    SocketError.NoRecovery => TipoErrorFirebase.FalloDns,
                    SocketError.NetworkUnreachable or
                    SocketError.HostUnreachable or
                    SocketError.NetworkDown or
                    SocketError.NetworkReset or
                    SocketError.HostDown or
                    SocketError.AddressNotAvailable or
                    SocketError.NotConnected or
                    SocketError.Shutdown or
                    SocketError.SystemNotReady or
                    SocketError.ConnectionAborted or
                    SocketError.ConnectionReset => TipoErrorFirebase.SinInternet,
                    SocketError.TimedOut => TipoErrorFirebase.Timeout,
                    SocketError.ConnectionRefused => TipoErrorFirebase.ServicioTemporalmenteInaccesible,
                    _ => TipoErrorFirebase.ErrorDesconocido
                };

                if (tipoSock != TipoErrorFirebase.ErrorDesconocido)
                {
                    return tipoSock;
                }
            }

            if (actual is TimeoutException)
            {
                return TipoErrorFirebase.Timeout;
            }

            if (actual is WebException webEx)
            {
                var tipoWeb = webEx.Status switch
                {
                    WebExceptionStatus.TrustFailure or WebExceptionStatus.SecureChannelFailure => TipoErrorFirebase.ErrorTls,
                    WebExceptionStatus.NameResolutionFailure or WebExceptionStatus.ProxyNameResolutionFailure => TipoErrorFirebase.FalloDns,
                    WebExceptionStatus.Timeout => TipoErrorFirebase.Timeout,
                    WebExceptionStatus.ConnectFailure or WebExceptionStatus.SendFailure or WebExceptionStatus.ReceiveFailure or WebExceptionStatus.ConnectionClosed or WebExceptionStatus.KeepAliveFailure => TipoErrorFirebase.SinInternet,
                    _ => TipoErrorFirebase.ErrorDesconocido
                };

                if (tipoWeb != TipoErrorFirebase.ErrorDesconocido)
                {
                    return tipoWeb;
                }
            }

            // En .NET for Android (AndroidMessageHandler con BoundExceptionType=Java por defecto),
            // Java.Net.*, Java.IO.InterruptedIOException y Android.Systems.* pueden lanzarse directamente
            // o venir en Throwable.Cause sin envolver en HttpRequestException.
            var nombreTipo = actual.GetType().FullName ?? string.Empty;
            if (nombreTipo.Contains("UnknownHostException", StringComparison.OrdinalIgnoreCase) ||
                nombreTipo.Contains("GaiException", StringComparison.OrdinalIgnoreCase))
            {
                return TipoErrorFirebase.FalloDns;
            }

            if (nombreTipo.Contains("SocketTimeoutException", StringComparison.OrdinalIgnoreCase) ||
                nombreTipo.EndsWith("Java.IO.InterruptedIOException", StringComparison.OrdinalIgnoreCase))
            {
                return TipoErrorFirebase.Timeout;
            }

            if (nombreTipo.Contains("ConnectException", StringComparison.OrdinalIgnoreCase) ||
                nombreTipo.Contains("NoRouteToHostException", StringComparison.OrdinalIgnoreCase) ||
                nombreTipo.Contains("PortUnreachableException", StringComparison.OrdinalIgnoreCase) ||
                nombreTipo.Contains("BindException", StringComparison.OrdinalIgnoreCase) ||
                nombreTipo.EndsWith("Java.Net.SocketException", StringComparison.OrdinalIgnoreCase) ||
                nombreTipo.EndsWith("Android.Systems.ErrnoException", StringComparison.OrdinalIgnoreCase))
            {
                return TipoErrorFirebase.SinInternet;
            }
        }

        foreach (var actual in RecorrerCadenaExcepciones(ex))
        {
            if (actual is HttpRequestException hre)
            {
                if (hre.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.ProxyTunnelError)
                {
                    return TipoErrorFirebase.SinInternet;
                }

                if (hre.HttpRequestError == HttpRequestError.InvalidResponse ||
                    hre.HttpRequestError == HttpRequestError.ResponseEnded ||
                    hre.HttpRequestError == HttpRequestError.HttpProtocolError)
                {
                    return TipoErrorFirebase.RespuestaRemotaInvalida;
                }
            }
        }

        return TipoErrorFirebase.ErrorDesconocido;
    }

    private static bool ContieneExcepcionTls(Exception ex)
    {
        foreach (var actual in RecorrerCadenaExcepciones(ex))
        {
            if (actual is AuthenticationException)
                return true;

            if (actual is HttpRequestException hreTls &&
                hreTls.HttpRequestError == HttpRequestError.SecureConnectionError)
                return true;

            if (actual is WebException webEx &&
                webEx.Status is WebExceptionStatus.TrustFailure or WebExceptionStatus.SecureChannelFailure)
                return true;

            var nombreTipo = actual.GetType().FullName ?? string.Empty;
            if (nombreTipo.Contains("SSL", StringComparison.OrdinalIgnoreCase) ||
                nombreTipo.Contains("Tls", StringComparison.OrdinalIgnoreCase) ||
                nombreTipo.Contains("CertPath", StringComparison.OrdinalIgnoreCase) ||
                nombreTipo.Contains("Certificate", StringComparison.OrdinalIgnoreCase) ||
                nombreTipo.Contains("TrustAnchor", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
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